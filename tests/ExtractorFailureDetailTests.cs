using Lurp.Adapters;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Tests;

public sealed class ExtractorFailureDetailTests : IntegrationTestBase
{
    private const string FakeDescriptorPrefix = "Adapter:Fake (";

    [Fact]
    public void RecordNamesStageAndIdentity()
    {
        var compilation = CSharpCompilation.Create("FakeAsm",
            [CSharpSyntaxTree.ParseText("[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")]")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var ctx = new CompilationFactExtractor.StageContext("FakeProject", [],
            new BindingIncompletenessCollector("FakeProject", new EdgeLocationResolver(
                new Dictionary<SyntaxTree, Lurp.Workspace.DocumentId>(), new HashSet<Lurp.Workspace.DocumentId>())),
            [new("src/A.cs"), new("src/B.cs")],
            compilation.Assembly.Identity.GetDisplayName());

        CompilationFactExtractor.RunStage(ctx, "Adapter", "Fake", null, msg => msg,
            () => throw new InvalidOperationException("boom"));

        var rows = ctx.Incompleteness.ToRecords();
        Assert.Equal(["src/A.cs", "src/B.cs"], rows.Select(static row => row.DocumentPath));
        Assert.All(rows, static row =>
        {
            Assert.Equal(BindingIncompletenessReason.ExtractorFailure, row.Reason);
            Assert.Equal("Adapter:Fake (FakeAsm, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null)", row.Detail);
        });
    }

    [Fact]
    public async Task CapsuleSummaryNamesFailedStage()
    {
        WriteTwoProjects();
        var snapshot = await IndexWithFailingAdapterAsync();
        var anchor = ResolveSymbolId(snapshot, "global::P.Anchor.Run");

        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);

        var entry = Assert.Single(capsule.Completeness!.BindingIncompletenessSummary,
            static summary => summary is { ProjectName: "P", Reason: BindingIncompletenessReason.ExtractorFailure });
        Assert.Equal(["Adapter:Fake (P, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null)"], entry.Stages!);
    }

    [Fact]
    public async Task IncrementalCopyKeepsDetail()
    {
        WriteTwoProjects();
        var first = await IndexWithFailingAdapterAsync();
        var before = ReadFailureRows(first);
        Assert.NotEmpty(before);
        Assert.All(before, static row => Assert.StartsWith(FakeDescriptorPrefix, row.Detail));

        WriteFile("Q", "Other.cs", "namespace Q; public class Other { public void Run() { } public void More() { } }");
        CompilationFactExtractor.AdapterProviderTestOverride.Value = static _ => [new FakeAdapter()];
        IncrementalIndexer.IncrementalResult result;
        try
        {
            result = await RunIncrementalIndexWithResultAsync();
        }
        finally
        {
            CompilationFactExtractor.AdapterProviderTestOverride.Value = null;
        }

        var second = result.NewSnapshotId;
        Assert.NotEqual(first, second);
        Assert.Equal(
            before.Select(static row => (row.DocumentPath, row.Detail)),
            ReadFailureRows(second).Select(static row => (row.DocumentPath, row.Detail)));
    }

    [Fact]
    public async Task WarningIsOnItsOwnLine()
    {
        WriteTwoProjects();
        var sink = new CapturingOutputSink();
        await IndexWithFailingAdapterAsync(sink);

        var stdout = Lines(sink.Stdout);
        var stderr = Lines(sink.Stderr);
        Assert.Contains(stdout, static line =>
            System.Text.RegularExpressions.Regex.IsMatch(line, @"^  \[P\] \d+ symbols, \d+ edges, \d+ compiler diagnostics\.$"));
        Assert.Contains("  [P] WARNING: Adapter 'Fake' failed: boom", stderr);
        Assert.DoesNotContain(stdout.Concat(stderr), static line => line == "  [P] " || line == "  [P]");
        Assert.DoesNotContain(stdout.Concat(stderr), static line =>
            line.Contains("symbols,", StringComparison.Ordinal) && line.Contains("WARNING:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailureLinesKeepProjectPrefix()
    {
        WriteUnreadableSolution(TestDir);
        CreateProject("Good", new Dictionary<string, string> { ["Good.cs"] = "namespace Good; public class Fine { }" });
        CreateProject("Broken", new Dictionary<string, string> { ["Broken.cs"] = "namespace Broken; public class Thing { }" });
        var sink = new CapturingOutputSink();
        CompilationFactExtractor.DeclarationTestFault.Value = static project =>
        {
            if (project == "Broken")
                throw new InvalidOperationException("declaration boom");
        };
        try
        {
            using var store = OpenStore(DbPath);
            await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, CancellationToken.None);
        }
        finally
        {
            CompilationFactExtractor.DeclarationTestFault.Value = null;
        }

        Assert.Contains(Lines(sink.Stdout), static line => line.StartsWith("  [Blind] UNREADABLE:", StringComparison.Ordinal));
        Assert.Contains(Lines(sink.Stderr), static line => line == "  [Broken] FAILED: declaration boom");
    }

    private void WriteTwoProjects()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace P; public class Anchor { public void Run() { Helper(); } public void Helper() { } }",
            ["Second.cs"] = "namespace P; public class Second { public void Go(Anchor a) => a.Run(); }"
        });
        CreateProject("Q", new Dictionary<string, string>
        {
            ["Other.cs"] = "namespace Q; public class Other { public void Run() { } }"
        });
    }

    private async Task<string> IndexWithFailingAdapterAsync(IOutputSink? sink = null)
    {
        CompilationFactExtractor.AdapterProviderTestOverride.Value = static _ => [new FakeAdapter()];
        try
        {
            using var store = OpenStore(DbPath);
            await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink ?? new CapturingOutputSink(), false, false,
                CancellationToken.None);
            return store.LoadLatestSnapshot()!.SnapshotId;
        }
        finally
        {
            CompilationFactExtractor.AdapterProviderTestOverride.Value = null;
        }
    }

    private List<BindingIncompletenessRecord> ReadFailureRows(string snapshotId)
    {
        using var store = OpenStore(DbPath);
        return [.. store.GetBindingIncompleteness(snapshotId, "P")
            .Where(static row => row.Reason == BindingIncompletenessReason.ExtractorFailure)];
    }

    private static List<string> Lines(string text) =>
        [.. text.Split('\n').Select(static line => line.TrimEnd('\r'))];

    private sealed class FakeAdapter : IFrameworkAdapter
    {
        public string Name => "Fake";
        public string Version => "fake-v1";
        public string Description => "Throws for project P.";

        public AdapterExtractionResult Extract(AdapterExtractionContext context) =>
            context.Compilation.AssemblyName == "P"
                ? throw new InvalidOperationException("boom")
                : new List<EdgeRecord>();
    }
}
