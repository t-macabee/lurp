using System.Security.Cryptography;
using System.Text;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests;

public sealed class DocumentationModeTests
{
    private const string Corpus = "SourceGeneratorDocumentation";
    private const string GeneratorPath = "Microsoft.AspNetCore.OpenApi.SourceGenerators/"
        + "Microsoft.AspNetCore.OpenApi.SourceGenerators.XmlCommentGenerator/OpenApiXmlCommentSupport.generated.cs";
    private static readonly string[] ExpectedDocumentIds =
    [
        $"DocsOff/~generated/DocsOff/{GeneratorPath}",
        $"DocsOn/~generated/DocsOn/{GeneratorPath}"
    ];

    [Fact]
    public Task A1_DocsOffStoredSourceMatchesCompilerOutput() =>
        AssertStoredSourceAsync(ExpectedDocumentIds[0], expectedEntry: null);

    [Fact]
    public Task A2_DocsOnStoredSourceMatchesCompilerOutput() =>
        AssertStoredSourceAsync(ExpectedDocumentIds[1], "M:DocsOn.Api.Answer(System.Int32)");

    private static async Task AssertStoredSourceAsync(string documentId, string? expectedEntry)
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var index = tree.RunIndex("full");
        var oracle = await SourceGeneratorFixture.RunOracleAsync(tree.SolutionPath, ExpectedDocumentIds);
        using var store = index.OpenStore();
        var source = store.GetSource(documentId, index.Snapshot);
        Assert.NotNull(source);

        var entries = source.Split('\n').Where(line => line.Contains("cache.Add(", StringComparison.Ordinal));
        if (expectedEntry is null)
            Assert.Empty(entries);
        else
            Assert.Contains(expectedEntry, Assert.Single(entries), StringComparison.Ordinal);

        var storedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        Assert.Equal(oracle.Single(document => document.Id == documentId).Hash, storedHash);
    }

    [Theory]
    [InlineData("DocsOff", DocumentationMode.None)]
    [InlineData("DocsOn", DocumentationMode.Diagnose)]
    public async Task A3_LoadUsesCompilerDocumentationMode(string projectName, DocumentationMode expected)
    {
        using var fixture = new SourceGeneratorTree(Corpus);
        IntegrationHarness.EnsureMSBuildRegistered();
        using var loader = new WorkspaceLoader();
        var loaded = await loader.LoadAsync(fixture.SolutionPath, fixture.Root, CancellationToken.None);
        var project = Assert.Single(loaded.Solution.Projects, project => project.Name == projectName);
        var compilation = await project.GetCompilationAsync();
        Assert.NotNull(compilation);
        Assert.NotEmpty(compilation.SyntaxTrees);
        var treeModes = compilation.SyntaxTrees.Select(tree => tree.Options.DocumentationMode).Distinct().ToArray();

        var treeMode = Assert.Single(treeModes);
        Assert.Equal((Project: expected, Trees: expected), (Project: project.ParseOptions!.DocumentationMode, Trees: treeMode));
    }

    [Theory]
    [InlineData(DocumentationMode.Parse, DocumentationMode.None)]
    [InlineData(DocumentationMode.None, DocumentationMode.None)]
    [InlineData(DocumentationMode.Diagnose, DocumentationMode.Diagnose)]
    public void A4_CompilerModePreservesOtherParseOptions(DocumentationMode input, DocumentationMode expected)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("P", LanguageNames.CSharp);
        var options = new CSharpParseOptions(LanguageVersion.CSharp12, input, preprocessorSymbols: ["TEST_SYMBOL"]);
        var solution = project.WithParseOptions(options).Solution;

        var result = CompilerDocumentationMode.Apply(solution);

        Assert.Equal(options.WithDocumentationMode(expected), result.GetProject(project.Id)!.ParseOptions);
    }

    [Fact]
    public void A5_DocumentationModeChangesFingerprintAndConfigurationIdentity()
    {
        using var workspace = new AdhocWorkspace();
        var root = Path.GetTempPath();
        AddInMemorySolution(workspace, root);
        var project = workspace.AddProject("P", LanguageNames.CSharp);
        var options = Assert.IsType<CSharpParseOptions>(project.ParseOptions);
        var none = new WorkspaceInfo(project.WithParseOptions(options.WithDocumentationMode(DocumentationMode.None)).Solution, root);
        var diagnose = new WorkspaceInfo(project.WithParseOptions(options.WithDocumentationMode(DocumentationMode.Diagnose)).Solution, root);

        var sameFingerprint = none.CompilationOptionsFingerprints["P"] == diagnose.CompilationOptionsFingerprints["P"];
        var sameConfiguration = SnapshotIdentity.CreateConfigurationHash(none, null)
            == SnapshotIdentity.CreateConfigurationHash(diagnose, null);
        Assert.Equal((SameFingerprint: false, SameConfiguration: false), (SameFingerprint: sameFingerprint, SameConfiguration: sameConfiguration));
    }

    [Fact]
    public async Task A9_DocumentationModeControlsGeneratedHeaderInTreeAndInventory()
    {
        const string source = "/// <auto-generated/>\npublic class Api {}";
        var root = Directory.CreateTempSubdirectory("lurp-doc-header-").FullName;
        try
        {
            using var workspace = new AdhocWorkspace();
            AddInMemorySolution(workspace, root);
            var noneId = ProjectId.CreateNewId();
            var diagnoseId = ProjectId.CreateNewId();
            var solution = workspace.CurrentSolution
                .AddProject(noneId, "Off", "Off", LanguageNames.CSharp)
                .AddProject(diagnoseId, "On", "On", LanguageNames.CSharp);
            var none = AddHeader(noneId, "Off.cs", DocumentationMode.None);
            var diagnose = AddHeader(diagnoseId, "On.cs", DocumentationMode.Diagnose);
            var inventory = new WorkspaceInfo(solution, root);

            Assert.Equal((Tree: false, Inventory: false), await ReadFlagsAsync(diagnose));
            Assert.Equal((Tree: true, Inventory: true), await ReadFlagsAsync(none));

            RoslynDocumentId AddHeader(ProjectId project, string fileName, DocumentationMode mode)
            {
                var path = Path.Combine(root, fileName);
                File.WriteAllText(path, source);
                var id = RoslynDocumentId.CreateNewId(project);
                solution = solution.WithProjectParseOptions(project, CSharpParseOptions.Default.WithDocumentationMode(mode))
                    .AddDocument(id, fileName, SourceText.From(source), filePath: path);
                return id;
            }

            async Task<(bool Tree, bool Inventory)> ReadFlagsAsync(RoslynDocumentId id)
            {
                var document = solution.GetDocument(id)!;
                var tree = await document.GetSyntaxTreeAsync();
                Assert.NotNull(tree);
                var inventoryId = new Lurp.Workspace.DocumentId(document.Name);
                Assert.Contains(inventoryId, inventory.Documents.Keys);
                return (GeneratedCode.IsGenerated(tree), inventory.GeneratedDocuments.Contains(inventoryId));
            }
        }
        finally
        {
            TestDatabase.DeleteDirectory(root);
        }
    }

    private static void AddInMemorySolution(AdhocWorkspace workspace, string root)
    {
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            filePath: Path.Combine(root, "DocumentationMode.slnx")));
    }
}
