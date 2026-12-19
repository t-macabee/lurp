using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class TraversalDepthTests : IntegrationTestBase
{
    [Fact]
    public async Task Capsule_TopologyHonorsMaxHops_AndSectionsStayDepthOne()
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
        var a = ResolveSymbolId(snapshot, "global::DepthProj.Chain.A");
        var c = ResolveSymbolId(snapshot, "global::DepthProj.Chain.C");
        using var store = OpenStore(DbPath);
        var one = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, c, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.Equal(1, one.Topology!.Current.IncomingSymbolCount);

        var two = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, c, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 2), store, store);
        Assert.Equal(2, two.Topology!.Current.IncomingSymbolCount);
        Assert.Contains(two.IncomingPaths, path => path.Hops.Any(hop => hop.SourceSymbolId == a));
        Assert.DoesNotContain(two.DirectCallers.Rows, row => row.symbol.symbol_id == a);
    }

    [Fact]
    public async Task Capsule_ScopeFilter_ExcludesRowsOutsideScope()
    {
        CreateProject("ScopeProj", new Dictionary<string, string>
        {
            ["A.cs"] = """
                namespace ScopeProj;
                public class Target { public void Hit() { } }
                public class InA { public void Call(Target t) => t.Hit(); }
                """,
            ["B.cs"] = """
                namespace ScopeProj;
                public class InB { public void Call(Target t) => t.Hit(); }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::ScopeProj.Target.Hit");
        using var store = OpenStore(DbPath);
        var scoped = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1, Scope: "src/ScopeProj/A.cs"), store, store);
        Assert.Contains(scoped.DirectCallers.Rows, row => row.symbol.fqn == "global::ScopeProj.InA.Call");
        Assert.DoesNotContain(scoped.DirectCallers.Rows, row => row.symbol.fqn == "global::ScopeProj.InB.Call");
    }
}
