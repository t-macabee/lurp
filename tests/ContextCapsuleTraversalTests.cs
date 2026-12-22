using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class ContextCapsuleTraversalTests : IntegrationTestBase
{
    [Fact]
    public async Task Capsule_MappedSections_ComeFromEngineRequests()
    {
        CreateProject("MapProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace MapProj;
                public interface IService { void Run(); }
                public class Anchor : IService
                {
                    public void Run() { Callee(); }
                    public void Callee() { }
                    public void Sibling() { }
                }
                public class Caller
                {
                    public void Call(Anchor anchor) => anchor.Run();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::MapProj.Anchor.Run");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);

        Assert.Contains(capsule.Contracts.Rows, row => row.symbol.fqn == "global::MapProj.IService.Run");
        Assert.Contains(capsule.DirectCallers.Rows, row => row.symbol.fqn == "global::MapProj.Caller.Call");
        Assert.Contains(capsule.DirectCallees.Rows, row => row.symbol.fqn == "global::MapProj.Anchor.Callee");
        Assert.Contains(capsule.SurroundingSource.Rows, row => row.symbol.fqn == "global::MapProj.Anchor.Sibling");
    }

    [Fact]
    public async Task Capsule_SectionRows_CarryEvidenceSources()
    {
        CreateProject("EvProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace EvProj;
                public class Anchor { public void Run() { } }
                public class Caller { public void Call(Anchor a) => a.Run(); }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::EvProj.Anchor.Run");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.NotEmpty(capsule.DirectCallers.Sources);
        var row = Assert.Single(capsule.DirectCallers.Rows);
        Assert.NotEmpty(row.evidence);
        Assert.Contains(row.evidence.SelectMany(static entry => entry.source_ids ?? []),
            id => capsule.DirectCallers.Sources.Any(source => source.id == id));
    }

    [Fact]
    public async Task Capsule_SectionCut_HasContinuationQueryRequest()
    {
        CreateProject("CutProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace CutProj;
                public class Target { public void Hit() { } }
                public class Callers
                {
                    public void C1(Target t) => t.Hit();
                    public void C2(Target t) => t.Hit();
                    public void C3(Target t) => t.Hit();
                    public void C4(Target t) => t.Hit();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::CutProj.Target.Hit");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 4_000, 1), store, store);
        Assert.NotEmpty(capsule.DirectCallers.ContinueWith);
        var continuation = capsule.DirectCallers.ContinueWith[0];
        Assert.Equal("lurp_query", continuation.Tool);
        Assert.Equal("incoming", continuation.Arguments["direction"]);
    }

    private const int CappedCallers = 20_001;

    private async Task<(string Snapshot, string Anchor)> IndexCappedHubAsync()
    {
        CreateProject("Hub", new Dictionary<string, string>
        {
            ["Hub.cs"] = "namespace Q;\ninternal class Hub\n{\n    internal void Ping() { }\n}\n"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Q.Hub.Ping");
        var assembly = AssemblyOf(anchor);
        SeedCalls(snapshot,
            Enumerable.Range(0, CappedCallers).Select(index => (SyntheticId("Callers", index, assembly), anchor)).ToList(),
            assembly);
        RefreshPlannerStatistics();
        return (snapshot, anchor);
    }

    private static List<string> ReasonsOf(ContextCapsule capsule, string category) =>
        capsule.OmittedTiers.Where(entry => entry.Category == category).Select(static entry => entry.Reason).ToList();

    private static void AssertImpactContinuationReachesEveryCaller(SqliteIndexStore store, string snapshot, CapsuleSection section)
    {
        var continuation = Assert.Single(section.ContinueWith, static entry => entry.Tool == "lurp_impact");
        var arguments = continuation.Arguments;
        var (request, error) = ImpactRequest.Parse(
            (string)arguments["symbol"]!,
            (string)arguments["direction"]!,
            [.. (IEnumerable<string>)arguments["kinds"]!],
            null,
            arguments["max_depth"]!.ToString(),
            null,
            null,
            !arguments.ContainsKey("exclude_generated"));
        Assert.Null(error);
        var traced = new ImpactReachability(store, snapshot, store, request!.IncludeGenerated)
            .Trace(request.Symbol, request.Direction, request.MaxDepth, request.AllowedKinds);
        Assert.Equal(CappedCallers, traced.Symbols.Count);
    }

    [Fact]
    public async Task EdgeCapSectionIsNeverReportedAsEmpty()
    {
        var (snapshot, anchor) = await IndexCappedHubAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 24_000, 1), store, store);

        Assert.Equal(CappedCallers, capsule.Topology!.Current.IncomingSymbolCount);
        Assert.False(capsule.DirectCallers.Exact);
        Assert.Null(capsule.DirectCallers.Total);
        Assert.NotEmpty(capsule.DirectCallers.Rows);
        Assert.Equal(["budget_exhausted"], ReasonsOf(capsule, "direct_callers"));
        Assert.Equal("lurp_query", capsule.DirectCallers.ContinueWith[0].Tool);
        AssertImpactContinuationReachesEveryCaller(store, snapshot, capsule.DirectCallers);
        Assert.True(ContextCapsuleJson.Measure(capsule) <= 24_000);
    }

    [Fact]
    public async Task EdgeCapSectionWithoutMatchingRowsIsScanCapped()
    {
        var (snapshot, anchor) = await IndexCappedHubAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 24_000, 1, Scope: "no/such/folder"), store, store);

        Assert.False(capsule.DirectCallers.Exact);
        Assert.Empty(capsule.DirectCallers.Rows);
        Assert.Equal(["scan_capped"], ReasonsOf(capsule, "direct_callers"));
        Assert.Equal(["scan_capped"], ReasonsOf(capsule, "affected_public_surfaces"));
        Assert.Equal(["empty"], ReasonsOf(capsule, "contracts"));
        Assert.True(capsule.Truncated);
        Assert.Contains("direct_callers", capsule.TruncatedCategories);
        Assert.Contains("lurp_impact", capsule.InclusionReasons["omitted_tiers_scan_capped"], StringComparison.Ordinal);
        AssertImpactContinuationReachesEveryCaller(store, snapshot, capsule.DirectCallers);
        Assert.Empty(capsule.Contracts.ContinueWith);
    }

    [Fact]
    public async Task EdgeCapLeavesTheSharedGraphWhole()
    {
        var (snapshot, anchor) = await IndexCappedHubAsync();
        using var store = OpenStore(DbPath);
        var graph = new TraversalGraph(store, store, snapshot, includeGenerated: false);
        var engine = new GraphQueryEngine(store, store, snapshot, includeGenerated: false, graph: graph);

        var selection = engine.Select(anchor, [ImpactDirection.Upstream], new HashSet<string>(StringComparer.Ordinal) { "Calls" },
            true, true, new GraphQueryEngine.QueryNodeFilter(null, false, null), null, CancellationToken.None);

        Assert.Equal("edge_cap", selection.Scan.stop_reason);
        Assert.Equal(CappedCallers, graph.ReadIncoming(anchor, ["Calls"], CancellationToken.None).Count);
    }
}
