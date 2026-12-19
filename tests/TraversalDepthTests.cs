using System.Reflection;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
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

    private static List<CapsuleItem> BuildTier(IContextTierBuilder builder) => builder.Context.MaterializeCandidates(builder.Context.ListEligibleCandidates(builder));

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

    private static string[] IdsOf(IEnumerable<CapsuleItem> items) => [.. items.Select(item => item.SymbolId)];

    [Fact]
    public async Task DirectPageReadsOnlyAnchor()
    {
        CreateProject("DepthApp", new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                namespace Depth;
                public class Chain
                {
                    public void A() { }
                    public void B() => A();
                    public void C() => B();
                    public void D() => C();
                }
                public class Pair
                {
                    public void A() { }
                    public void X() => A();
                    public void Y() => A();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var a = ResolveSymbolId(snapshot, "global::Depth.Chain.A");
        var b = ResolveSymbolId(snapshot, "global::Depth.Chain.B");
        var c = ResolveSymbolId(snapshot, "global::Depth.Chain.C");
        var d = ResolveSymbolId(snapshot, "global::Depth.Chain.D");

        foreach (var maxHops in new[] { 1, 3 })
        {
            var (edges, probe) = Probe(store, [b, c, d]);
            var page = ContextAssembler.BuildTierPage(edges, store, store, snapshot, SymbolId.Parse(a),
                "direct_callers", maxHops, false, 0, 100);
            Assert.Equal([b], IdsOf(page.Items));
            Assert.Equal(1, page.TotalItems);
            Assert.Equal([a], probe.IncomingSequence);
            Assert.NotEmpty(probe.Log);
            Assert.All(probe.Log, entry => Assert.Equal(snapshot, entry.SnapshotId));
        }

        var pairA = ResolveSymbolId(snapshot, "global::Depth.Pair.A");
        var expectedPair = new[]
        {
            ResolveSymbolId(snapshot, "global::Depth.Pair.X"),
            ResolveSymbolId(snapshot, "global::Depth.Pair.Y")
        }.OrderBy(id => id, StringComparer.Ordinal).ToArray();

        foreach (var maxHops in new[] { 1, 3 })
        {
            var (firstEdges, firstProbe) = Probe(store, expectedPair);
            var firstPage = ContextAssembler.BuildTierPage(firstEdges, store, store, snapshot, SymbolId.Parse(pairA),
                "direct_callers", maxHops, false, 0, 1);
            Assert.Equal([expectedPair[0]], IdsOf(firstPage.Items));
            Assert.Equal(2, firstPage.TotalItems);
            Assert.True(firstPage.HasMore);
            Assert.Equal(PageEnds.Limit, firstPage.PageEnd);
            Assert.Equal([pairA], firstProbe.IncomingSequence);

            var (secondEdges, secondProbe) = Probe(store, expectedPair);
            var secondPage = ContextAssembler.BuildTierPage(secondEdges, store, store, snapshot, SymbolId.Parse(pairA),
                "direct_callers", maxHops, false, 1, 1);
            Assert.Equal([expectedPair[1]], IdsOf(secondPage.Items));
            Assert.Equal(2, secondPage.TotalItems);
            Assert.False(secondPage.HasMore);
            Assert.Equal([pairA], secondProbe.IncomingSequence);
        }

        var sessionArgs = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        var session = McpSessionContext.Create(sessionArgs);
        var tool = new ContextTool(session);
        await using (session)
        {
            foreach (var maxHops in new int?[] { null, 1, 3 })
            {
                var firstJson = McpToolText.Of(tool.LurpContext(symbol: "Depth.Pair.A", tier: "direct_callers",
                    tier_limit: 1, max_hops: maxHops));
                using var first = JsonDocument.Parse(firstJson);
                var firstPage = first.RootElement.GetProperty("tier_page");
                Assert.Equal(2, firstPage.GetProperty("page").GetProperty("total").GetInt32());
                Assert.Equal([expectedPair[0]], PageItemIds(firstPage));
                var cursor = firstPage.GetProperty("page").GetProperty("next_cursor").GetString();
                Assert.False(string.IsNullOrEmpty(cursor));

                var secondJson = McpToolText.Of(tool.LurpContext(symbol: "Depth.Pair.A", tier: "direct_callers",
                    tier_limit: 1, max_hops: maxHops, cursor: cursor));
                using var second = JsonDocument.Parse(secondJson);
                var secondPage = second.RootElement.GetProperty("tier_page");
                Assert.Equal(1, secondPage.GetProperty("page").GetProperty("total").GetInt32() - secondPage.GetProperty("page").GetProperty("returned").GetInt32() - secondPage.GetProperty("page").GetProperty("remaining").GetInt32());
                Assert.Equal([expectedPair[1]], PageItemIds(secondPage));
                Assert.Equal(JsonValueKind.Null, secondPage.GetProperty("page").GetProperty("next_cursor").ValueKind);
            }

            var chainJson = McpToolText.Of(tool.LurpContext(symbol: "Depth.Chain.A", tier: "direct_callers", max_hops: 3));
            using var chainDoc = JsonDocument.Parse(chainJson);
            var chainPage = chainDoc.RootElement.GetProperty("tier_page");
            Assert.Equal(1, chainPage.GetProperty("page").GetProperty("total").GetInt32());
            Assert.Equal([b], PageItemIds(chainPage));
        }
    }

    private static string[] PageItemIds(JsonElement tierPage) =>
        [.. tierPage.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!)];

    [Fact]
    public void OneWalkResumesWithoutReplaying()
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

        var (emptyEdges, emptyProbe) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var emptyContext = TierContext(emptyEdges, declarations, a, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => emptyContext.Upstream.BuildCallers(2, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => emptyContext.Upstream.BuildCallers(3, 2));
        Assert.Empty(emptyProbe.Log);

        var (edges1, probe1) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var context1 = TierContext(edges1, declarations, a, 3);
        var walk1 = context1.Upstream.Walk;
        var states1 = walk1.DepthByState;
        var depths1 = new List<int>();

        var direct1 = BuildTier(new DirectCallersTierBuilder(context1));
        depths1.Add(walk1.CompletedDepth);
        Assert.Equal([b], IdsOf(direct1));
        Assert.Equal([a], probe1.IncomingSequence);

        var second1 = BuildTier(new SecondDegreeContextTierBuilder(context1));
        depths1.Add(walk1.CompletedDepth);
        Assert.Equal([c, d], IdsOf(second1));
        Assert.Equal([a, b, c], probe1.IncomingSequence);

        var tests1 = BuildTier(new RelevantTestsTierBuilder(context1));
        depths1.Add(walk1.CompletedDepth);
        Assert.Empty(tests1);
        Assert.Equal([a, b, c], probe1.IncomingSequence);

        var direct1Again = BuildTier(new DirectCallersTierBuilder(context1));
        depths1.Add(walk1.CompletedDepth);
        Assert.Equal([b], IdsOf(direct1Again));
        Assert.Equal([a, b, c], probe1.IncomingSequence);
        Assert.Equal([1, 3, 3, 3], depths1);
        Assert.Same(walk1, context1.Upstream.Walk);
        Assert.Same(states1, walk1.DepthByState);

        var (edges2, probe2) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var context2 = TierContext(edges2, declarations, a, 3);
        var walk2 = context2.Upstream.Walk;
        var depths2 = new List<int>();

        Assert.Empty(BuildTier(new RelevantTestsTierBuilder(context2)));
        depths2.Add(walk2.CompletedDepth);
        Assert.Equal([c, d], IdsOf(BuildTier(new SecondDegreeContextTierBuilder(context2))));
        depths2.Add(walk2.CompletedDepth);
        Assert.Equal([b], IdsOf(BuildTier(new DirectCallersTierBuilder(context2))));
        depths2.Add(walk2.CompletedDepth);
        Assert.Equal([b], IdsOf(BuildTier(new DirectCallersTierBuilder(context2))));
        depths2.Add(walk2.CompletedDepth);
        Assert.Equal([a, b, c], probe2.IncomingSequence);
        Assert.Equal([3, 3, 3, 3], depths2);
        Assert.Same(walk2, context2.Upstream.Walk);

        var (edges3, probe3) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var context3 = TierContext(edges3, declarations, a, 1);
        var secondBelowTwo = new SecondDegreeContextTierBuilder(context3);
        Assert.Equal("depth_bounded", ((IContextTierBuilder)secondBelowTwo).EmptyReason);
        Assert.Empty(BuildTier(secondBelowTwo));
        Assert.Empty(probe3.Log);
        Assert.Equal(0, context3.Upstream.Walk.CompletedDepth);

        var (edges4, probe4) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var context4 = TierContext(edges4, declarations, a, 2);
        Assert.Equal([c], IdsOf(BuildTier(new SecondDegreeContextTierBuilder(context4))));
        Assert.Equal([a, b], probe4.IncomingSequence);

        var (edges5, probe5) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var context5 = TierContext(edges5, declarations, a, 3);
        Assert.Equal([c, d], IdsOf(BuildTier(new SecondDegreeContextTierBuilder(context5))));
        Assert.Equal([a, b, c], probe5.IncomingSequence);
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
                "[[" + "\"" + Id("T:Ns.IPinger") + "\"" + "]]"),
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
            var standalone = BuildTier(new RelevantTestsTierBuilder(
                TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchor, 3)));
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

            var typeStandalone = BuildTier(new RelevantTestsTierBuilder(
                TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchorType, 3)));
            Assert.Equal(expected, IdsOf(typeStandalone));

            foreach (var intent in new[] { ContextIntent.Inspect, ContextIntent.Modify, ContextIntent.Diagnose })
            {
                var capsule = ContextAssembler.ResolveAndAssemble(new FakeCapsuleEdgeStore(edges), declarations,
                    new ContextLookup("snap", anchorType, null, null),
                    new ContextAssemblyOptions(intent, 100_000, 3));
                Assert.Equal(expected, IdsOf(capsule.RelevantTests));
            }
        }

        var belowThree = BuildTier(new RelevantTestsTierBuilder(
            TierContext(new FakeCapsuleEdgeStore(Edges()), declarations, anchor, 2)));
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
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTier(new DirectCallersTierBuilder(preContext)));
        Assert.Empty(preProbe.Log);

        using var cancelAfterRead = new CancellationTokenSource();
        var (readEdges, readProbe) = Probe(new FakeCapsuleEdgeStore(ChainEdges()), cancelSource: cancelAfterRead);
        readProbe.CancelAtRead = 1;
        var readContext = TierContext(readEdges, declarations, a, 3, cancelAfterRead.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTier(new DirectCallersTierBuilder(readContext)));
        Assert.Equal([a], readProbe.IncomingSequence);

        using var betweenAdvances = new CancellationTokenSource();
        var (betweenEdges, betweenProbe) = Probe(new FakeCapsuleEdgeStore(ChainEdges()));
        var betweenContext = TierContext(betweenEdges, declarations, a, 3, betweenAdvances.Token);
        Assert.Equal([b], IdsOf(BuildTier(new DirectCallersTierBuilder(betweenContext))));
        Assert.Equal([a], betweenProbe.IncomingSequence);
        betweenAdvances.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTier(new SecondDegreeContextTierBuilder(betweenContext)));
        Assert.ThrowsAny<OperationCanceledException>(() => BuildTier(new RelevantTestsTierBuilder(betweenContext)));
        Assert.Equal([a], betweenProbe.IncomingSequence);

        var faulting = new FaultingEdgeStore(new FakeCapsuleEdgeStore(ChainEdges()), b);
        var faultContext = TierContext(faulting, declarations, a, 3);
        var fault = Assert.Throws<InvalidOperationException>(
            () => BuildTier(new SecondDegreeContextTierBuilder(faultContext)));
        Assert.Contains("Injected store failure", fault.Message, StringComparison.Ordinal);

        var freshContext = TierContext(new FakeCapsuleEdgeStore(ChainEdges()), declarations, a, 3);
        Assert.Equal([c, d], IdsOf(BuildTier(new SecondDegreeContextTierBuilder(freshContext))));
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
