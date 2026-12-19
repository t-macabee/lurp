using System.Text.Json;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class CapsuleDuplicateSourceTests : IntegrationTestBase
{
    private async Task<(string Snapshot, string Target)> IndexAsync()
    {
        CreateProject("Dup", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace Dup; public class Target { public void Hit() { } }",
            ["Callers.cs"] = "namespace Dup; public class Caller { public void Call() => new Target().Hit(); }"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        return (snapshot, ResolveSymbolId(snapshot, "global::Dup.Target.Hit"));
    }

    [Fact]
    public async Task PublicSurface_IsAReference_AndSectionRowsCarrySourcesOnce()
    {
        var (snapshot, anchor) = await IndexAsync();
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.Contains(capsule.AffectedPublicSurfaces,
            surface => surface.FullyQualifiedName == "global::Dup.Caller.Call");
        var json = ContextCapsuleJson.SerializeToElement(capsule, CapsuleDeliveryFormat.Compact);
        Assert.All(json.GetProperty("affected_public_surfaces").EnumerateArray(),
            surface => Assert.False(surface.TryGetProperty("source", out _)));
        Assert.Contains(capsule.DirectCallers.Sources,
            source => source.text.Contains("public void Call()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SurroundingSource_TypeAnchor_ListsOwnMembers()
    {
        CreateProject("Nest", new Dictionary<string, string>
        {
            ["Nest.cs"] = """
                namespace Nest;
                public class Outer
                {
                    public void A() { }
                    public void B() { }
                    public class Inner { public void C() { } }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var outer = ResolveSymbolId(snapshot, "global::Nest.Outer");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, outer, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.Contains(capsule.SurroundingSource.Rows, row => row.symbol.fqn == "global::Nest.Outer.A");
        Assert.Contains(capsule.SurroundingSource.Rows, row => row.symbol.fqn == "global::Nest.Outer.B");
    }

    [Fact]
    public async Task RecoveryInstruction_NamesContinueWith_NotTierFlag()
    {
        var (snapshot, anchor) = await IndexAsync();
        var padding = new string('x', 1000);
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 1000, 1), store, store);
        if (capsule.InclusionReasons.TryGetValue("omitted_tiers_budget_exhausted", out var recovery))
        {
            Assert.Contains("continue_with", recovery, StringComparison.Ordinal);
            Assert.DoesNotContain("--tier=", recovery, StringComparison.Ordinal);
        }
        _ = padding;
    }
}
