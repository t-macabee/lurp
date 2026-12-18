using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using System.Reflection;
using System.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests;

/// <summary>
///     R2 regression: snapshot identity and freshness must distinguish two metadata
///     references that share an <see cref="AssemblyName.FullName" /> but differ in
///     content — the NuGet "patched contents, same version" scenario.
///     <c>WorkspaceInfo.TryGetAssemblyIdentity</c> folds a content hash into the
///     identity string, so <see cref="SnapshotIdentity" /> yields a different
///     <c>SnapshotId</c> and <see cref="WorkspaceFreshness" /> reports a
///     metadata-reference mismatch.
///     Before R2 these asserted the opposite (same id / no mismatch): identity was
///     derived from the full name alone, so a same-version patch was invisible and
///     Lurp could silently serve a graph built against different bytes.
/// </summary>
public sealed class AssemblyIdentityGranularityTests : IDisposable
{
    private static readonly MetadataReference[] _platformReferences =
        [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
        .Split(Path.PathSeparator)
        .Where(p => !string.IsNullOrEmpty(p))
        .Select(p => MetadataReference.CreateFromFile(p!))];

    private readonly string _tempDir;

    public AssemblyIdentityGranularityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lurp-r2-{Guid.NewGuid():N}");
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
    public void SameAssemblyVersion_DifferentBytes_ProducesDifferentSnapshotId()
    {
        // Two builds of dependency "Dep" with identical assembly identity
        // (name + version) but different IL — the NuGet "patched contents, same
        // version" scenario.
        var depV1 = EmitDependency("v1", 1);
        var depV2 = EmitDependency("v2", 2);

        // Sanity: the assembly full names are identical, but the bytes are not.
        Assert.Equal(
            AssemblyName.GetAssemblyName(depV1).FullName,
            AssemblyName.GetAssemblyName(depV2).FullName);
        Assert.NotEqual(File.ReadAllBytes(depV1), File.ReadAllBytes(depV2));

        var workspaceV1 = BuildConsumerWorkspace(depV1);
        var workspaceV2 = BuildConsumerWorkspace(depV2);

        var idV1 = SnapshotIdentity.Create(workspaceV1, new HashSet<string>());
        var idV2 = SnapshotIdentity.Create(workspaceV2, new HashSet<string>());

        // Identity now folds a content hash, so the same-version patch is
        // distinguished. (Before R2 this was Assert.Equal.)
        Assert.NotEqual(idV1, idV2);
    }

    [Fact]
    public void SameAssemblyVersion_DifferentBytes_FreshnessReportsMismatch()
    {
        var depV1 = EmitDependency("v1", 1);
        var depV2 = EmitDependency("v2", 2);

        var workspaceV1 = BuildConsumerWorkspace(depV1);
        var workspaceV2 = BuildConsumerWorkspace(depV2);

        var storedV1 = SnapshotManifest.FromWorkspace(
            workspaceV1, SnapshotIdentity.Create(workspaceV1, new HashSet<string>()));

        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(workspaceV2, storedV1);

        // The freshness gate now detects the metadata-reference content change.
        // (Before R2 this was Assert.DoesNotContain.)
        Assert.Contains(mismatches, m => m.Kind == MismatchKind.MetadataReferencesChanged);
    }

    /// <summary>
    ///     Two projects in one solution that reference the same dependency DLL (plus the
    ///     same platform references) must get the same identity token for the shared
    ///     path. <c>BuildMetadataReferenceIdentities</c> now memoizes the per-path token
    ///     for the duration of one call; a memo that keyed or returned the wrong entry
    ///     would give one project a different identity than the other.
    /// </summary>
    [Fact]
    public void TwoProjects_SharingMetadataReference_GetIdenticalIdentityToken()
    {
        var dependencyPath = EmitDependency("shared", 7);
        var dependencyFullName = AssemblyName.GetAssemblyName(dependencyPath).FullName;

        using var workspace = new AdhocWorkspace();
        var solutionId = SolutionId.CreateNewId();
        workspace.AddSolution(SolutionInfo.Create(
            solutionId, VersionStamp.Create(), Path.Combine(_tempDir, "Shared.slnx")));

        var references = _platformReferences
            .Append(MetadataReference.CreateFromFile(dependencyPath))
            .ToArray();

        var solution = workspace.CurrentSolution;
        foreach (var projectName in new[] { "A", "B" })
        {
            var projectId = ProjectId.CreateNewId();
            var docPath = Path.Combine(_tempDir, $"{projectName}.cs");
            File.WriteAllText(docPath, $"namespace {projectName}; public class Svc {{ }}");
            solution = solution
                .AddProject(ProjectInfo.Create(
                    projectId,
                    VersionStamp.Create(),
                    projectName,
                    projectName,
                    LanguageNames.CSharp,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    metadataReferences: references))
                .AddDocument(
                    RoslynDocumentId.CreateNewId(projectId),
                    $"{projectName}.cs",
                    SourceText.From(File.ReadAllText(docPath), Encoding.UTF8),
                    filePath: docPath);
        }

        workspace.TryApplyChanges(solution);

        var info = new WorkspaceInfo(workspace.CurrentSolution, _tempDir);
        var projectA = info.MetadataReferenceIdentities["A"];
        var projectB = info.MetadataReferenceIdentities["B"];

        var onlyA = projectA.Except(projectB, StringComparer.Ordinal).ToList();
        var onlyB = projectB.Except(projectA, StringComparer.Ordinal).ToList();
        Assert.True(onlyA.Count == 0 && onlyB.Count == 0,
            $"OnlyA ({onlyA.Count}): {string.Join("; ", onlyA)}\nOnlyB ({onlyB.Count}): {string.Join("; ", onlyB)}");
        Assert.Contains(projectA, id =>
            id.StartsWith($"{dependencyFullName}|sha256=", StringComparison.Ordinal));
    }

    /// <summary>
    ///     Emits a "Dep" assembly (name + version fixed) whose single method returns
    ///     <paramref name="returnValue" />, guaranteeing different IL between builds
    ///     while keeping the assembly identity constant. Written to a per-build
    ///     subdirectory under a fixed file name, mirroring a package cache whose
    ///     same-named DLL was overwritten by a patch.
    /// </summary>
    private string EmitDependency(string buildTag, int returnValue)
    {
        var source = $$"""
                       [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

                       namespace Dep
                       {
                           public static class Api
                           {
                               public static int Value() => {{returnValue}};
                           }
                       }
                       """;

        var compilation = CSharpCompilation.Create(
            "Dep",
            [CSharpSyntaxTree.ParseText(source)],
            _platformReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var buildDir = Path.Combine(_tempDir, buildTag);
        Directory.CreateDirectory(buildDir);
        var outputPath = Path.Combine(buildDir, "Dep.dll");

        var emit = compilation.Emit(outputPath);
        if (!emit.Success)
            throw new InvalidOperationException(
                "Failed to emit Dep.dll: " +
                string.Join("; ", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        return outputPath;
    }

    /// <summary>
    ///     Builds a single-project workspace referencing the given dependency DLL on
    ///     top of the platform references, then wraps it in a <see cref="WorkspaceInfo" />.
    /// </summary>
    private WorkspaceInfo BuildConsumerWorkspace(string dependencyPath)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solutionId = SolutionId.CreateNewId();

        workspace.AddSolution(SolutionInfo.Create(
            solutionId, VersionStamp.Create(), Path.Combine(_tempDir, "Consumer.slnx")));

        var references = _platformReferences
            .Append(MetadataReference.CreateFromFile(dependencyPath))
            .ToArray();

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
                metadataReferences: references));

        const string consumerSource = """
                                      namespace P;

                                      public class Svc
                                      {
                                          public int Value() => Dep.Api.Value();
                                      }
                                      """;
        var docPath = Path.Combine(_tempDir, "Svc.cs");
        File.WriteAllText(docPath, consumerSource);
        solution = solution.AddDocument(
            RoslynDocumentId.CreateNewId(projectId),
            "Svc.cs",
            SourceText.From(consumerSource, Encoding.UTF8),
            filePath: docPath);

        workspace.TryApplyChanges(solution);

        // As an index run does: a manifest without the generated inventory forces a
        // rebuild before the gate compares anything else.
        var current = workspace.CurrentSolution;
        return new WorkspaceInfo(current, _tempDir)
            .WithGeneratedDocumentsAsync(current.Projects).GetAwaiter().GetResult();
    }
}