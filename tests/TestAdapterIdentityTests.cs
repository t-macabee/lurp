using Lurp.Adapters;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests;

public sealed class TestAdapterIdentityTests : IDisposable
{
    private static readonly string[] PlatformPaths =
        [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
        .Split(Path.PathSeparator)
        .Where(static path => !string.IsNullOrEmpty(path))];

    private static readonly MetadataReference[] TestReferences =
        [.. PlatformPaths.Select(static path => MetadataReference.CreateFromFile(path))];

    private static readonly MetadataReference[] ProductionReferences =
        [.. PlatformPaths
            .Where(static path => !TestFrameworks.IsTestProjectReferenceSet([Path.GetFileNameWithoutExtension(path)]))
            .Select(static path => MetadataReference.CreateFromFile(path))];

    private const string CoreSource = """
        namespace Core;
        public static class Spans
        {
        #if NETSTANDARD2_0
            public static void Boom() { throw new System.InvalidOperationException("a"); }
            public static int Clamp(int value) => value < 0 ? 0 : value;
        #endif
        #if NET9_0_OR_GREATER
            public static void Boom() { throw new System.InvalidOperationException("b"); }
            public static int Clamp(int value) => value > 9 ? 9 : value;
        #endif
        }
        public class Widget { }
        """;

    private const string HelpersSource = """
        namespace Helpers;
        public static class TestDataFactory
        {
            public static int Create() => 1;
        }
        """;

    private const string TestsSource = """
        using Xunit;
        namespace Core.Tests;
        public class SpansTests
        {
            [Fact]
            public void Boom_Throws() { Core.Spans.Boom(); }

            [Fact]
            public void Clamp_Limits() { Core.Spans.Clamp(12); }

            [Fact]
            public void Factory_Works() { Helpers.TestDataFactory.Create(); }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lurp-diamond-{Guid.NewGuid():N}");

    public TestAdapterIdentityTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TestDatabase.DeleteDirectory(_root);
    }

    [Fact]
    public async Task MultiTargetDiamond_KeepsTestedByEdges()
    {
        using var workspace = new AdhocWorkspace();
        var (solution, testsId) = await BuildDiamondAsync(workspace, helpersFirst: true);
        var project = solution.GetProject(testsId)!;
        var compilation = (await project.GetCompilationAsync())!;
        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        var options = CompilationFactExtractor.CreateOptions() with { AdapterProvider = static _ => [new TestAdapter()] };
        var result = CompilationFactExtractor.ExtractAll(
            compilation, new WorkspaceInfo(solution, _root), "diamond", project.Name, project, options);

        Assert.Empty(result.StageFailures);
        var testedBy = result.Edges
            .Where(static edge => edge.Kind == nameof(EdgeKind.TestedBy))
            .Select(static edge => (DocId(edge.SourceSymbolId), DocId(edge.TargetSymbolId)))
            .Distinct()
            .Order()
            .ToList();
        Assert.Equal(
            [
                ("T:Core.Spans", "M:Core.Tests.SpansTests.Boom_Throws"),
                ("T:Core.Spans", "M:Core.Tests.SpansTests.Clamp_Limits"),
                ("T:Helpers.TestDataFactory", "M:Core.Tests.SpansTests.Factory_Works")
            ],
            testedBy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameIdentity_FirstReachedInReferenceOrderWins(bool helpersFirst)
    {
        using var workspace = new AdhocWorkspace();
        var (solution, testsId) = await BuildDiamondAsync(workspace, helpersFirst);
        var compilation = (await solution.GetProject(testsId)!.GetCompilationAsync())!;
        var coreB = compilation.References.OfType<CompilationReference>()
            .Single(static reference => reference.Compilation.AssemblyName == "Core").Compilation;
        var implicitConstructor = compilation.GetTypeByMetadataName("Core.Widget")!.InstanceConstructors.Single();
        Assert.Empty(implicitConstructor.DeclaringSyntaxReferences);

        for (var run = 0; run < 3; run++)
        {
            var discovered = TestAdapter.DiscoverReachable(compilation);
            Assert.Equal(4, discovered.Count);
            var first = TestAdapter.FirstByIdentity(discovered);
            Assert.Same(coreB, first[implicitConstructor.ContainingAssembly.Identity]);
        }
    }

    private async Task<(Solution Solution, ProjectId TestsId)> BuildDiamondAsync(AdhocWorkspace workspace, bool helpersFirst)
    {
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            Path.Combine(_root, "Diamond.slnx")));
        var coreA = await AddProjectAsync(workspace, "Core.A", "Core", CoreSource, ["NETSTANDARD2_0"], []);
        var coreB = await AddProjectAsync(workspace, "Core.B", "Core", CoreSource, ["NET9_0_OR_GREATER"], []);
        var helpers = await AddProjectAsync(workspace, "Helpers", "Helpers", HelpersSource, [], [new ProjectReference(coreA)]);
        ProjectReference[] testReferences = helpersFirst
            ? [new ProjectReference(helpers), new ProjectReference(coreB)]
            : [new ProjectReference(coreB), new ProjectReference(helpers)];
        var tests = await AddProjectAsync(workspace, "Core.Tests", "Core.Tests", TestsSource, [], testReferences);
        return (workspace.CurrentSolution, tests);
    }

    private async Task<ProjectId> AddProjectAsync(
        AdhocWorkspace workspace, string name, string assemblyName, string source, string[] symbols, ProjectReference[] references)
    {
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
            name, assemblyName, LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: symbols),
            projectReferences: references, metadataReferences: name == "Core.Tests" ? TestReferences : ProductionReferences));
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".cs");
        await File.WriteAllTextAsync(path, source);
        workspace.AddDocument(DocumentInfo.Create(RoslynDocumentId.CreateNewId(project.Id), name + ".cs", filePath: path,
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create()))));
        return project.Id;
    }

    private static string DocId(string symbolId) => symbolId[..symbolId.IndexOf('|', StringComparison.Ordinal)];
}
