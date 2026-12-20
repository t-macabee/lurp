using System.Reflection;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class TraversalDepthTests : IntegrationTestBase
{
    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord Edge(string source, string target, string kind, string provenance, string? receiver = null) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        ReceiverTypeConstraintsJson = receiver
    };

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
            declarations.Add(id, id);
        return declarations;
    }

    private static ContextTierContext TierContext(IEdgeStore edges, IDeclarationStore declarations, string anchorId,
        int maxHops, CancellationToken cancellationToken = default) =>
        new(edges, declarations, "snap", SymbolId.Parse(anchorId), maxHops, false, null, cancellationToken);

    private static (IEdgeStore Edges, ContextCancellationTests.EdgeReadProbe Probe) Probe(IEdgeStore target,
        IEnumerable<string>? forbiddenIncoming = null, CancellationTokenSource? cancelSource = null)
    {
        var edges = DispatchProxy.Create<IEdgeStore, ContextCancellationTests.EdgeReadProbe>();
        var probe = (ContextCancellationTests.EdgeReadProbe)edges;
        probe.Target = target;
        probe.CancelSource = cancelSource;
        if (forbiddenIncoming != null)
            probe.ForbiddenIncomingIds.UnionWith(forbiddenIncoming);
        return (edges, probe);
    }

    private static List<CapsuleItem> BuildTests(ContextTierContext context) =>
        context.MaterializeCandidates(context.ListEligibleCandidates(context.Upstream.BuildTests()));

    private static string[] IdsOf(IEnumerable<CapsuleItem> items) => [.. items.Select(item => item.SymbolId)];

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

    [Fact]
    public void CoverageUsesShortestProductionDistance()
    {
        var anchor = Id("M:Ns.Target.Run");
        var anchorType = Id("T:Ns.Target");
        var b = Id("M:Ns.BCaller.Run");
        var cCaller = Id("M:Ns.CCaller.Run");
        var dCaller = Id("M:Ns.DCaller.Run");
        var contract = Id("M:Ns.IPinger.PingIt");
        var handler = Id("M:Ns.PingHandler.Handle");
        var tAnchor = Id("M:Ns.ATests.AnchorTest");
        var tType = Id("M:Ns.ATests.TypeTest");
        var tShared = Id("M:Ns.BTests.SharedTest");
        var tTie = Id("M:Ns.CTests.TieTest");
        var tHandler = Id("M:Ns.HTests.HandlerTest");
        var tD = Id("M:Ns.DTests.OnlyTest");

        var declarations = Decls(anchor, b, cCaller, dCaller, contract, handler, tAnchor, tType, tShared, tTie, tHandler, tD,
            Id("T:Ns.IPinger"));
        declarations.Add(anchorType, "Ns.Target", IndexedSymbolKind.Type);

        List<EdgeRecord> Edges() =>
        [
            Edge(b, anchor, nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(cCaller, b, nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(dCaller, cCaller, nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(contract, anchor, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            Edge(anchorType, Id("T:Ns.IPinger"), nameof(EdgeKind.Implements), Provenance.CompilerProved),
            Edge(handler, contract, nameof(EdgeKind.Calls), Provenance.CompilerProved,
                "[[\"" + Id("T:Ns.IPinger") + "\"]]"),
            Edge(handler, contract, nameof(EdgeKind.StaticallyCalls), Provenance.CompilerProved),
            Edge(anchorType, anchor, nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(anchor, tAnchor, nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(anchorType, tType, nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(b, tShared, nameof(EdgeKind.TestedBy), Provenance.Possible),
            Edge(dCaller, tShared, nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(contract, tTie, nameof(EdgeKind.TestedBy), Provenance.Possible),
            Edge(b, tTie, nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(handler, tHandler, nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(dCaller, tD, nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        ];

        var expected = new[] { tAnchor, tType, tShared, tTie, tHandler, tD };

        foreach (var reversed in new[] { false, true })
        {
            var edges = reversed ? Edges().AsEnumerable().Reverse().ToList() : Edges();
            var standalone = BuildTests(TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchor, 3));
            Assert.Equal(expected, IdsOf(standalone));
            Assert.Equal(Provenance.Possible, standalone.Single(item => item.SymbolId == tShared).Provenance);
            Assert.Equal(Provenance.CompilerProved, standalone.Single(item => item.SymbolId == tTie).Provenance);

            foreach (var intent in new[] { ContextIntent.Inspect, ContextIntent.Modify, ContextIntent.Diagnose })
            {
                var capsule = ContextAssembler.ResolveAndAssemble(new FakeCapsuleEdgeStore(edges), declarations,
                    new ContextLookup("snap", anchor, null, null),
                    new ContextAssemblyOptions(intent, 100_000, 3));
                Assert.Equal(expected, IdsOf(capsule.RelevantTests));
            }

            var typeStandalone = BuildTests(TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchorType, 3));
            Assert.Equal(expected, IdsOf(typeStandalone));

            foreach (var intent in new[] { ContextIntent.Inspect, ContextIntent.Modify, ContextIntent.Diagnose })
            {
                var capsule = ContextAssembler.ResolveAndAssemble(new FakeCapsuleEdgeStore(edges), declarations,
                    new ContextLookup("snap", anchorType, null, null),
                    new ContextAssemblyOptions(intent, 100_000, 3));
                Assert.Equal(expected, IdsOf(capsule.RelevantTests));
            }
        }

        var belowThree = BuildTests(TierContext(new FakeCapsuleEdgeStore(Edges()), declarations, anchor, 2));
        Assert.Equal(new[] { tAnchor, tType, tShared, tTie, tHandler }, IdsOf(belowThree));
        Assert.Equal(Provenance.Possible, belowThree.Single(item => item.SymbolId == tShared).Provenance);
    }

    [Fact]
    public void CancelledOrFaultedLevelDoesNotSucceed()
    {
        var a = Id("M:Ns.A.Run");
        var b = Id("M:Ns.B.Run");
        var c = Id("M:Ns.C.Run");
        var d = Id("M:Ns.D.Run");
        var declarations = Decls(a, b, c, d);
        List<EdgeRecord> ChainEdges() =>
        [
            Edge(b, a, nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(c, b, nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(d, c, nameof(EdgeKind.Calls), Provenance.CompilerProved)
        ];

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var (preEdges, preProbe) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var preContext = TierContext(preEdges, declarations, a, 3, preCancelled.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTests(preContext));
        Assert.Empty(preProbe.Log);

        using var cancelAfterRead = new CancellationTokenSource();
        var (readEdges, readProbe) = Probe(new FakeCapsuleEdgeStore(ChainEdges()), cancelSource: cancelAfterRead);
        readProbe.CancelAtRead = 1;
        var readContext = TierContext(readEdges, declarations, a, 3, cancelAfterRead.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTests(readContext));
        Assert.Equal([a], readProbe.IncomingSequence);

        using var betweenAdvances = new CancellationTokenSource();
        var (betweenEdges, betweenProbe) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var betweenContext = TierContext(betweenEdges, declarations, a, 3, betweenAdvances.Token);
        var walk = new ReachabilityWalk(betweenContext.TraversalGraph, a, ImpactDirection.Upstream,
            ContextUpstreamProjection.TierKinds, null, ReachabilityWalk.Policy.CallerTier, betweenAdvances.Token);
        walk.AdvanceTo(1);
        Assert.Equal(1, walk.Coverage[b]);
        Assert.Equal([a], betweenProbe.IncomingSequence);
        betweenAdvances.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => walk.AdvanceTo(3));
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTests(betweenContext));
        Assert.Equal([a], betweenProbe.IncomingSequence);

        var faulting = new FaultingEdgeStore(new FakeCapsuleEdgeStore(ChainEdges()), b);
        var faultContext = TierContext(faulting, declarations, a, 3);
        var fault = Assert.Throws<InvalidOperationException>(() => BuildTests(faultContext));
        Assert.Contains("Injected store failure", fault.Message, StringComparison.Ordinal);

        var freshContext = TierContext(new FakeCapsuleEdgeStore(ChainEdges()), declarations, a, 3);
        var freshCoverage = freshContext.Upstream.Coverage;
        Assert.Equal(2, freshCoverage[c]);
        Assert.Equal(3, freshCoverage[d]);
    }

    private sealed class FaultingEdgeStore(IEdgeStore inner, string failIncomingId) : IEdgeStore
    {
        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges) =>
            inner.GetEdgeSites(snapshotId, edges);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated) =>
            inner.GetEdgesAtSites(snapshotId, edges, includeGenerated);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) =>
            inner.GetAnnotations(snapshotId, symbolId);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds) =>
            inner.GetAnnotations(snapshotId, symbolIds);

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.ToList();
            if (owners.Contains(failIncomingId, StringComparer.Ordinal))
                throw new InvalidOperationException($"Injected store failure for '{failIncomingId}'.");
            return inner.ReadIncomingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
            inner.ReadOutgoingPage(snapshotId, ownerIds, kinds, after, cancellationToken);

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
    }
}
