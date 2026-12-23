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
        var callers = string.Join('\n', Enumerable.Range(0, 20).Select(i =>
            $"    public void Call{i:D2}() => new Target().Hit();"));
        CreateProject("DupCut", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace DupCut; public class Target { public void Hit() { } }",
            ["Callers.cs"] = $$"""
                namespace DupCut;
                public class Caller
                {
                {{callers}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::DupCut.Target.Hit");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 5000, 1), store, store);
        Assert.NotEmpty(capsule.DirectCallers.ContinueWith);
        Assert.True(capsule.InclusionReasons.TryGetValue("omitted_tiers_budget_exhausted", out var recovery),
            "omitted_tiers_budget_exhausted is missing");
        Assert.Contains("continue_with", recovery, StringComparison.Ordinal);
        Assert.DoesNotContain("--tier=", recovery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedTypeAnchorShowsSiblingTypes()
    {
        CreateProject("Nest", new Dictionary<string, string>
        {
            ["Nest.cs"] = """
                namespace Nest;
                public class Outer
                {
                    public class A { public void MemberOfA() { } }
                    public class B { public void MemberOfB() { } }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var outerA = ResolveSymbolId(snapshot, "global::Nest.Outer.A");
        var memberOfA = ResolveSymbolId(snapshot, "global::Nest.Outer.A.MemberOfA");
        var outerB = ResolveSymbolId(snapshot, "global::Nest.Outer.B");
        var outer = ResolveSymbolId(snapshot, "global::Nest.Outer");
        using var store = OpenStore(DbPath);

        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, outerA, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        var fqns = capsule.SurroundingSource.Rows.Select(static row => row.symbol.fqn).ToList();
        Assert.Contains("global::Nest.Outer.B", fqns);
        Assert.Contains("global::Nest.Outer.A", fqns);
        Assert.DoesNotContain("global::Nest.Outer.A.MemberOfA", fqns);
        foreach (var continuation in capsule.SurroundingSource.ContinueWith)
        {
            var relations = (IEnumerable<string>)continuation.Arguments["relations"]!;
            Assert.Contains("Contains", relations);
        }

        var engine = new GraphQueryEngine(store, store, snapshot, includeGenerated: false, store);
        var replay = engine.Select(outer, [ImpactDirection.Downstream], new HashSet<string>(StringComparer.Ordinal) { "Contains" },
            includeDirect: true, includePolymorphic: false, new GraphQueryEngine.QueryNodeFilter(null, false, null, null), null, CancellationToken.None);
        Assert.Equal(
            replay.Rows.Select(static r => r.symbol.symbol_id).Order(StringComparer.Ordinal),
            capsule.SurroundingSource.Rows.Select(static r => r.symbol.symbol_id).Order(StringComparer.Ordinal));

        var memberCapsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, memberOfA, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.Contains(memberCapsule.SurroundingSource.Rows, static row => row.symbol.fqn == "global::Nest.Outer.A.MemberOfA");
        Assert.DoesNotContain(memberCapsule.SurroundingSource.Rows, static row => row.symbol.fqn == "global::Nest.Outer.B");

        var outerCapsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, outer, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.Empty(outerCapsule.SurroundingSource.Rows);
        _ = outerB;
    }


    [Fact]
    public async Task PathsOnlySummarizedCut_WritesLargerBudgetHint()
    {
        var callers = string.Join('\n', Enumerable.Range(0, 60).Select(i =>
            $"    public void Call{i:D2}(Target t) => t.Hit();"));
        CreateProject("PathsCut", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace PathsCut; public class Target { public void Hit() { } }",
            ["Callers.cs"] = $$"""
                namespace PathsCut;
                public class Callers
                {
                {{callers}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::PathsCut.Target.Hit");
        using var store = OpenStore(DbPath);
        ContextCapsule? found = null;
        foreach (var budget in new[] { 3000, 4000, 5000, 6000, 8000, 10000, 12000, 16000, 20000 })
        {
            var capsule = ContextAssembler.ResolveAndAssemble(store, store,
                new ContextLookup(snapshot, anchor, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, budget, 1, Scope: "src/PathsCut/Target.cs"), store, store);
            if (capsule.OmittedTiers.Any(static entry => entry.Category == "incoming_paths" && entry.Reason == "summarized")
                && !capsule.OmittedTiers.Any(static entry => entry.Category != "incoming_paths"
                    && entry.Reason is "summarized" or "budget_exhausted"))
            {
                found = capsule;
                break;
            }
        }

        Assert.NotNull(found);
        Assert.True(found.InclusionReasons.TryGetValue("omitted_tiers_budget_exhausted", out var hint),
            "omitted_tiers_budget_exhausted is missing");
        Assert.Contains("content budget", hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CapsuleOnlyTrimWritesBudgetHint()
    {
        var testMethods = string.Join('\n', Enumerable.Range(0, 80).Select(i =>
            $"    public void T{i:D2}() {{ var padding = \"{new string('t', 500)}\"; }}"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target { public void Hit() { } }
                public class Caller { public void Run(Target t) => t.Hit(); }
                public class Tests
                {
                {{testMethods}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        using var store = OpenStore(DbPath);
        var edges = Enumerable.Range(0, 80)
            .Select(i => new EdgeRecord
            {
                SourceSymbolId = anchor,
                TargetSymbolId = ResolveSymbolId(snapshot, $"global::Core.Tests.T{i:D2}"),
                Kind = nameof(EdgeKind.TestedBy),
                Provenance = Provenance.FrameworkDerived,
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/Core/Core.cs",
                SourceStartLine = 1,
                SourceStartColumn = 1,
                SourceEndLine = 1,
                SourceEndColumn = 5
            }).ToList();
        store.SaveEdges(snapshot, edges);

        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 24_000, 1), store, store);
        Assert.True(ContextCapsuleJson.Measure(capsule) <= 24_000);
        Assert.Empty(capsule.Contracts.ContinueWith);
        Assert.Empty(capsule.DirectCallees.ContinueWith);
        Assert.Empty(capsule.DirectCallers.ContinueWith);
        Assert.Empty(capsule.RegisteredImplementations.ContinueWith);
        Assert.Empty(capsule.SurroundingSource.ContinueWith);
        Assert.Contains(capsule.OmittedTiers, static entry =>
            entry.Category == "relevant_tests" && entry.Reason == "budget_exhausted");
        Assert.True(capsule.InclusionReasons.TryGetValue("omitted_tiers_budget_exhausted", out var hint),
            "omitted_tiers_budget_exhausted is missing");
        Assert.Contains("content budget", hint, StringComparison.OrdinalIgnoreCase);
    }
}
