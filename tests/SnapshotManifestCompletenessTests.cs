using System.Collections.Immutable;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using DocumentId = Lurp.Workspace.DocumentId;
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
                TestFiles.DeleteDirectory(_tempDir);
        }
        catch
        {
        }
    }

    [Fact]
    public void FromWorkspace_DiskInventoryHasGeneratedTreesIncludedFalse()
    {
        using var roslyn = new AdhocWorkspace();
        var solution = BuildSingleFileSolution(roslyn);
        var workspace = new WorkspaceInfo(solution, _tempDir);

        var manifest = SnapshotManifest.FromWorkspace(
            workspace, SnapshotIdentity.Create(workspace, new HashSet<string>()));

        Assert.NotNull(manifest.Completeness);
        Assert.False(manifest.Completeness.GeneratedTreesIncluded);
    }

    [Fact]
    public async Task CompletedGeneratorInventory_RoundTripsCompletenessAndOrigin()
    {
        const string generator = "Lurp.Tests/Lurp.Tests.SnapshotManifestCompletenessTests+CompletenessGenerator";
        const string generatedPath = "~generated/P/" + generator + "/nested/Generated.cs";
        using var roslyn = new AdhocWorkspace();
        var solution = BuildSingleFileSolution(roslyn);
        var diskInventory = new WorkspaceInfo(solution, _tempDir);
        var workspace = await diskInventory.WithGeneratedDocumentsAsync(solution.Projects);
        Assert.False(diskInventory.GeneratedTreesIncluded);
        Assert.Single(diskInventory.Documents);

        var project = Assert.Single(solution.Projects);
        var compilation = Assert.IsType<CSharpCompilation>(await project.GetCompilationAsync());
        var options = CompilationFactExtractor.CreateOptions(
            scopeDocuments: new HashSet<DocumentId> { new(generatedPath) });
        var extraction = CompilationFactExtractor.ExtractAll(
            compilation, workspace, "snapshot", project.Name, project, options);
        var declaration = Assert.Single(extraction.Declarations);
        Assert.Equal("T:P.Generated", declaration.SymbolId.DocCommentId);
        Assert.True(declaration.IsGenerated);
        Assert.Equal(generator, declaration.GeneratorIdentity);

        var manifest = SnapshotManifest.FromWorkspace(
            workspace, SnapshotIdentity.Create(workspace, new HashSet<string>()));
        Assert.True(manifest.Completeness!.GeneratedTreesIncluded);

        var dbPath = Path.Combine(_tempDir, "index.db");
        new MigrationRunner(dbPath).RunMigrations();
        using var store = new SqliteIndexStore(dbPath);
        store.Open();
        var row = manifest.ToStorageManifest(SnapshotBuildStrategies.Full, workspace.DocumentContents);
        store.SaveSnapshot(row);
        var warning = Assert.Single(extraction.Diagnostics, d => d.Id == "CS1030");
        Assert.Equal(generatedPath, warning.DocumentPath);
        store.SaveDiagnostics(row.SnapshotId, [warning]);
        store.MarkSnapshotComplete(row.SnapshotId);

        var diagnostics = store.GetDiagnosticsPage(
            row.SnapshotId, projectName: null, documentPath: generatedPath, severity: null,
            excludeHidden: true, id: "CS1030", limit: 10, cursor: null, includeGenerated: true);
        var item = Assert.Single(diagnostics.Items);
        Assert.Equal(generatedPath, item.NormalizedDocumentPath);
        Assert.True(item.InSnapshot);

        var stored = Assert.IsType<SnapshotRow>(store.LoadSnapshot(row.SnapshotId));
        var document = Assert.Single(stored.Documents, d => d.Origin == "generator");
        Assert.True(document.IsGenerated);
        Assert.Equal(generatedPath, document.DocumentId);
        Assert.Contains(stored.Documents, d => d.DocumentId == "Svc.cs" && d.Origin == "source");

        var restored = SnapshotManifest.FromStorageManifest(stored);
        Assert.True(restored.Completeness!.GeneratedTreesIncluded);
        Assert.Equal(generatedPath, Assert.Single(restored.GeneratorOriginDocuments).ToString());
        Assert.Contains(generatedPath, restored.ProjectDocuments["P"]);
        Assert.True(store.LoadLatestSnapshot(row.WorkspaceId)!.GeneratedTreesIncluded);
        Assert.True(store.LoadLatestSnapshot()!.GeneratedTreesIncluded);
        var metadata = store.LoadSnapshotMetadata(row.SnapshotId);
        Assert.True(metadata!.GeneratedTreesIncluded);
        Assert.Empty(metadata.Documents);
    }

    /// <summary>
    ///     Builds a Roslyn solution with one source file and one generator.
    /// </summary>
    private Solution BuildSingleFileSolution(AdhocWorkspace workspace)
    {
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
                filePath: Path.Combine(_tempDir, "P.csproj"),
                compilationOptions: new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable),
                metadataReferences: _platformReferences,
                analyzerReferences: [new GeneratorReference()]));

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

        return solution;
    }

    private sealed class GeneratorReference : AnalyzerReference
    {
        public override string? FullPath => null;
        public override object Id => nameof(CompletenessGenerator);
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) =>
            [new CompletenessGenerator().AsSourceGenerator()];
    }

    private sealed class CompletenessGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterPostInitializationOutput(static output =>
                output.AddSource("nested/Generated.cs", SourceText.From(
                    "#warning Test diagnostic in generator output\nnamespace P; public class Generated { }", Encoding.UTF8)));
    }
}
