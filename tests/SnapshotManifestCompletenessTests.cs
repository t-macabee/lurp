using System.Collections.Immutable;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests;

public sealed class SnapshotManifestCompletenessTests : IDisposable
{
    private static readonly MetadataReference[] _platformReferences =
        [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
        .Split(Path.PathSeparator)
        .Where(p => !string.IsNullOrEmpty(p))
        .Select(p => MetadataReference.CreateFromFile(p!))];

    private readonly string _tempDir;

    public SnapshotManifestCompletenessTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lurp-completeness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch
        {
        }
    }

    [Fact]
    public void FromWorkspace_DiskInventoryHasGeneratedTreesIncludedFalse()
    {
        var workspace = BuildSingleFileWorkspace();

        var manifest = SnapshotManifest.FromWorkspace(
            workspace, SnapshotIdentity.Create(workspace, new HashSet<string>()));

        Assert.NotNull(manifest.Completeness);
        Assert.False(manifest.Completeness.GeneratedTreesIncluded);
    }

    [Fact]
    public void CompletedGeneratorInventory_RoundTripsCompletenessAndOrigin()
    {
        var workspace = BuildSingleFileWorkspace(generatedTreesIncluded: true);
        var manifest = SnapshotManifest.FromWorkspace(
            workspace, SnapshotIdentity.Create(workspace, new HashSet<string>()));
        Assert.True(manifest.Completeness!.GeneratedTreesIncluded);

        var dbPath = Path.Combine(_tempDir, "index.db");
        new MigrationRunner(dbPath).RunMigrations();
        using var store = new SqliteIndexStore(dbPath);
        store.Open();
        var row = manifest.ToStorageManifest(SnapshotBuildStrategies.Full, workspace.DocumentContents);
        store.SaveSnapshot(row);
        store.MarkSnapshotComplete(row.SnapshotId);

        var stored = Assert.IsType<SnapshotRow>(store.LoadSnapshot(row.SnapshotId));
        var document = Assert.Single(stored.Documents);
        Assert.True(document.IsGenerated);
        Assert.Equal("generator", document.Origin);

        var restored = SnapshotManifest.FromStorageManifest(stored);
        Assert.True(restored.Completeness!.GeneratedTreesIncluded);
        Assert.Equal("Svc.cs", Assert.Single(restored.GeneratorOriginDocuments).ToString());
        Assert.True(store.LoadLatestSnapshot(row.WorkspaceId)!.GeneratedTreesIncluded);
        Assert.True(store.LoadLatestSnapshot()!.GeneratedTreesIncluded);
        var metadata = store.LoadSnapshotMetadata(row.SnapshotId);
        Assert.True(metadata!.GeneratedTreesIncluded);
        Assert.Empty(metadata.Documents);
    }

    /// <summary>
    ///     Builds a one-file adhoc workspace wrapped in a <see cref="WorkspaceInfo" />.
    ///     No MSBuild and no external dependency — pure Roslyn, CI-runnable on any
    ///     platform.
    /// </summary>
    private WorkspaceInfo BuildSingleFileWorkspace(bool generatedTreesIncluded = false)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solutionId = SolutionId.CreateNewId();

        workspace.AddSolution(SolutionInfo.Create(
            solutionId, VersionStamp.Create(), Path.Combine(_tempDir, "P.slnx")));

        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                "P",
                "P",
                LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable),
                metadataReferences: _platformReferences));

        const string source = """
                              namespace P;

                              public class Svc
                              {
                                  public int Value() => 42;
                              }
                              """;
        var docPath = Path.Combine(_tempDir, "Svc.cs");
        File.WriteAllText(docPath, source);
        solution = solution.AddDocument(
            RoslynDocumentId.CreateNewId(projectId),
            "Svc.cs",
            SourceText.From(source, Encoding.UTF8),
            filePath: docPath);

        workspace.TryApplyChanges(solution);

        return new WorkspaceInfo(workspace.CurrentSolution, _tempDir)
        {
            GeneratedTreesIncluded = generatedTreesIncluded,
            GeneratorOriginDocuments = generatedTreesIncluded
                ? ImmutableHashSet.Create(new Lurp.Workspace.DocumentId("Svc.cs"))
                : ImmutableHashSet<Lurp.Workspace.DocumentId>.Empty
        };
    }
}
