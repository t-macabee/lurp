using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class SharedReachabilityTests : IntegrationTestBase
{
    [Fact]
    public async Task UpstreamExtensionSeeds()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Ext.cs"] = """
                namespace App;
                public interface IService { void Run(); }
                public static class Ext
                {
                    public static void Do(this IService service) { service.Run(); }
                }
                public class Callers
                {
                    public void A(IService s) => s.Do();
                    public void B(IService s) { s.Do(); s.Do(); }
                    public void C(IService s) => s.Do();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var extType = ResolveSymbolId(snapshot, "global::App.Ext");
        var doMethod = ResolveSymbolId(snapshot, "global::App.Ext.Do");
        var receiver = ResolveSymbolId(snapshot, "global::App.IService");
        var aId = ResolveSymbolId(snapshot, "global::App.Callers.A");
        var bId = ResolveSymbolId(snapshot, "global::App.Callers.B");
        var cId = ResolveSymbolId(snapshot, "global::App.Callers.C");

        var reachability = new ImpactReachability(store, snapshot);
        var expectedDefault = new[] { aId, bId, cId, receiver }.Order(StringComparer.Ordinal).ToArray();
        var fromMethod = reachability.Trace(doMethod, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        var fromType = reachability.Trace(extType, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(expectedDefault, fromMethod.Symbols.Select(static s => s.SymbolId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(expectedDefault, fromType.Symbols.Select(static s => s.SymbolId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(1L, fromType.Symbols.Single(s => s.SymbolId == bId).ShortestPathCount);
    }

    [Fact]
    public async Task ImpactRoutesStayStable()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                namespace App;
                public class Chain
                {
                    public void A() => B();
                    public void B() => C();
                    public void C() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var a = ResolveSymbolId(snapshot, "global::App.Chain.A");
        var b = ResolveSymbolId(snapshot, "global::App.Chain.B");
        var c = ResolveSymbolId(snapshot, "global::App.Chain.C");
        var reachability = new ImpactReachability(store, snapshot);
        var upstream = reachability.Trace(c, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(1, upstream.Symbols.Single(s => s.SymbolId == b).Depth);
        Assert.Equal(2, upstream.Symbols.Single(s => s.SymbolId == a).Depth);
    }
}
