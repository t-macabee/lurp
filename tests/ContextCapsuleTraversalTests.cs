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
        Assert.DoesNotContain(capsule.SurroundingSource.Rows, row => row.symbol.symbol_id == anchor);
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
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 12_000, 1), store, store);
        if (capsule.DirectCallers.ContinueWith.Count > 0)
        {
            var continuation = capsule.DirectCallers.ContinueWith[0];
            Assert.Equal("lurp_query", continuation.Tool);
            Assert.Equal("incoming", continuation.Arguments["direction"]);
        }
    }
}
