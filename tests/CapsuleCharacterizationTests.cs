using System.Text.Json;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class CapsuleCharacterizationTests : IntegrationTestBase
{
    private const string AnchorSource = """
                                        namespace TestProject;

                                        public class Anchor
                                        {
                                            public int UsedByCaller(int x) => x;

                                            public void Unused() { }

                                            public string LargeAnchor(int p1, string p2, bool p3, double p4, long p5)
                                            {
                                                var a = p1 + p5;
                                                var b = p2 ?? "default";
                                                var c = p3 && p4 > 0;
                                                var d = new System.Collections.Generic.List<int> { p1, (int)p5 };
                                                var e = d.Count > 0 ? d[0] : -1;
                                                return b + ":" + a + "/" + e + "/" + c;
                                            }
                                        }

                                        public class Caller
                                        {
                                            public int CallAnchor() => new Anchor().UsedByCaller(42);

                                            public string CallLargeAnchor() => new Anchor().LargeAnchor(1, "x", true, 0.5, 10);
                                        }
                                        """;

    private const string StandaloneSource = """
                                            namespace TestProject;

                                            public class Standalone
                                            {
                                                public void NoCallers() { }
                                            }
                                            """;

    private async Task<(string SnapshotId, string UnusedId, string UsedId, string StandaloneId, string LargeAnchorId)> IndexFixtureAsync()
    {
        CreateProject("TestProject",
            new Dictionary<string, string>
            {
                ["Anchor.cs"] = AnchorSource,
                ["Standalone.cs"] = StandaloneSource
            });
        var snapshotId = await RunFullIndexAsync(DbPath);
        return (snapshotId,
            ResolveSymbolId(snapshotId, "global::TestProject.Anchor.Unused"),
            ResolveSymbolId(snapshotId, "global::TestProject.Anchor.UsedByCaller"),
            ResolveSymbolId(snapshotId, "global::TestProject.Standalone.NoCallers"),
            ResolveSymbolId(snapshotId, "global::TestProject.Anchor.LargeAnchor"));
    }

    private static ContextAssemblyOptions DefaultOptions(int budget = 50_000, int maxHops = 1) =>
        new(ContextIntent.Inspect, budget, maxHops);

    [Fact]
    public async Task Capsule_RespectsContentBudget()
    {
        var (snapshotId, _, usedId, _, _) = await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        var lookup = new ContextLookup(snapshotId, usedId, null, null);
        var generous = ContextAssembler.ResolveAndAssemble(store, store, lookup, DefaultOptions(), store, store);
        Assert.True(ContextCapsuleJson.Measure(generous) <= 50_000);
        Assert.False(generous.Truncated);

        var budget = ContextCapsuleJson.Measure(generous) - 100;
        var bounded = ContextAssembler.ResolveAndAssemble(store, store, lookup, DefaultOptions(budget), store, store);
        Assert.True(ContextCapsuleJson.Measure(bounded) <= budget);
        Assert.True(bounded.Truncated);
        Assert.NotEmpty(bounded.OmittedTiers);
    }

    [Fact]
    public async Task Capsule_TinyBudget_KeepsMandatoryAnchorMetadata()
    {
        var (snapshotId, _, _, _, largeAnchorId) = await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, largeAnchorId, null, null), DefaultOptions(1), store, store);
        Assert.Equal("Method", capsule.Anchor.Kind);
        Assert.Contains(capsule.OmittedTiers, static entry => entry.Category == "anchor");
    }

    [Fact]
    public async Task Capsule_EmptyTier_MeansProvedAbsence()
    {
        var (snapshotId, unusedId, _, standaloneId, _) = await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        var unused = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, unusedId, null, null), DefaultOptions(), store, store);
        Assert.Empty(unused.DirectCallers.Rows);
        Assert.Contains(unused.OmittedTiers, static e => e is { Category: "direct_callers", Reason: "empty" });
        Assert.False(unused.InclusionReasons.ContainsKey("omitted_tiers_unresolved"));

        var standalone = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, standaloneId, null, null), DefaultOptions(), store, store);
        Assert.Empty(standalone.DirectCallers.Rows);
        Assert.Contains(standalone.OmittedTiers, static e => e is { Category: "direct_callers", Reason: "empty" });
    }

    [Fact]
    public async Task Capsule_GapAnchor_MarksEverySectionUnresolved()
    {
        await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup("missing-anchor", null, "src/TestProject/Anchor.cs", 3), DefaultOptions(), store, store);
        Assert.Equal("gap", capsule.Anchor.Kind);
        Assert.Null(capsule.Topology);
        foreach (var section in ContextAssembler.SectionNames)
            Assert.Contains(capsule.OmittedTiers, entry => entry.Category == section && entry.Reason == "unresolved");
    }

    [Fact]
    public async Task Capsule_MappedSections_CarryCountsRowsAndNoSecondDegreeField()
    {
        var (snapshotId, _, usedId, _, _) = await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, usedId, null, null), DefaultOptions(), store, store);
        Assert.Contains(capsule.DirectCallers.Rows, row => row.symbol.fqn == "global::TestProject.Caller.CallAnchor");
        Assert.Equal(capsule.DirectCallers.Rows.Count, capsule.DirectCallers.Returned);
        Assert.Equal(capsule.DirectCallers.Total, capsule.DirectCallers.Returned + (capsule.DirectCallers.Remaining ?? 0));
        var json = ContextCapsuleJson.SerializeToElement(capsule, CapsuleDeliveryFormat.Compact);
        Assert.False(json.TryGetProperty("second_degree_context", out _));
        Assert.True(json.GetProperty("direct_callers").TryGetProperty("rows", out _));
        Assert.True(json.GetProperty("direct_callers").TryGetProperty("continue_with", out _));
    }

    [Fact]
    public async Task Capsule_Uncertainties_AreKindGroups()
    {
        var (snapshotId, _, usedId, _, _) = await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, usedId, null, null), DefaultOptions(), store, store);
        Assert.All(capsule.Uncertainties, group =>
        {
            Assert.False(string.IsNullOrEmpty(group.Kind));
            Assert.True(group.Count >= group.Items.Count);
        });
        var json = ContextCapsuleJson.SerializeToElement(capsule, CapsuleDeliveryFormat.Compact);
        Assert.False(json.TryGetProperty("uncertainties_omitted", out _));
    }

    [Fact]
    public async Task Capsule_MaxHops_DoesNotEmitSecondDegree()
    {
        CreateProject("DepthProj", new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                namespace DepthProj;
                public class Chain
                {
                    public void A() => B();
                    public void B() => C();
                    public void C() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var c = ResolveSymbolId(snapshot, "global::DepthProj.Chain.C");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, c, null, null), DefaultOptions(50_000, 2), store, store);
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "second_degree_context");
        var json = ContextCapsuleJson.SerializeToElement(capsule, CapsuleDeliveryFormat.Compact);
        Assert.False(json.TryGetProperty("second_degree_context", out _));
    }
}
