using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class RequestReadTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-request-read-{Guid.NewGuid():N}.db");

    public void Dispose() => TestDatabase.Delete(_dbPath);

    private sealed record PageRead(string Method, List<string> Owners, List<string>? Kinds, string After, int Statements);

    private sealed class CountingPageStore(IEdgeStore inner) : IEdgeStore
    {
        public List<PageRead> Reads { get; } = [];
        public StatementTrace? Trace { get; set; }
        public Action<PageRead>? OnPage { get; set; }

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToList();
            var normalizedKinds = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, StringComparer.Ordinal).ToList();
            Trace?.Clear();
            var page = inner.ReadIncomingPage(snapshotId, owners, kinds, after, cancellationToken);
            var read = new PageRead(nameof(IEdgeStore.ReadIncomingPage), owners, normalizedKinds,
                after?.ToString() ?? string.Empty, Trace?.Statements.Count ?? 1);
            Reads.Add(read);
            OnPage?.Invoke(read);
            return page;
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToList();
            var normalizedKinds = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, StringComparer.Ordinal).ToList();
            Trace?.Clear();
            var page = inner.ReadOutgoingPage(snapshotId, owners, kinds, after, cancellationToken);
            var read = new PageRead(nameof(IEdgeStore.ReadOutgoingPage), owners, normalizedKinds,
                after?.ToString() ?? string.Empty, Trace?.Statements.Count ?? 1);
            Reads.Add(read);
            OnPage?.Invoke(read);
            return page;
        }

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges) =>
            inner.GetEdgeSites(snapshotId, edges);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated) =>
            inner.GetEdgesAtSites(snapshotId, edges, includeGenerated);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) =>
            inner.GetAnnotations(snapshotId, symbolId);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);
    }

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
            declarations.Add(id, id);
        return declarations;
    }

    private static EdgeRecord Edge(string source, string target, string kind, string provenance = Provenance.CompilerProved,
        bool crossGenerated = false) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        SourceDocumentPath = crossGenerated ? "src/gen.cs" : "src/test.cs",
        SourceStartLine = 1,
        SourceStartColumn = 0,
        SourceEndLine = 1,
        SourceEndColumn = 5,
        IsCrossGenerated = crossGenerated
    };

    [Fact]
    public void SharedEdges_CacheCoverageDirectionsAndFreshRequests()
    {
        var a = "M:Ns.A|Asm";
        var b = "M:Ns.B|Asm";
        var edges = new List<EdgeRecord>
        {
            Edge("M:Ns.S1|Asm", a, nameof(EdgeKind.Calls)),
            Edge("M:Ns.S2|Asm", a, nameof(EdgeKind.Calls)),
            Edge("M:Ns.S3|Asm", a, nameof(EdgeKind.Reads)),
            Edge("M:Ns.S4|Asm", b, nameof(EdgeKind.Calls)),
            Edge(a, "M:Ns.T1|Asm", nameof(EdgeKind.Calls)),
            Edge(a, "M:Ns.T2|Asm", nameof(EdgeKind.Reads)),
            Edge(b, "M:Ns.T3|Asm", nameof(EdgeKind.Calls))
        };
        var declarations = Decls(a, b, "M:Ns.S1|Asm", "M:Ns.S2|Asm", "M:Ns.S3|Asm", "M:Ns.S4|Asm", "M:Ns.T1|Asm", "M:Ns.T2|Asm", "M:Ns.T3|Asm");
        var counting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var graph = new TraversalGraph(counting, declarations, "snap", false);

        var first = graph.ReadIncoming([a, b, a], [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Single(counting.Reads);
        Assert.Equal([a, b], counting.Reads[0].Owners);
        Assert.Equal([nameof(EdgeKind.Calls)], counting.Reads[0].Kinds);
        Assert.Equal([nameof(EdgeKind.Calls)], first[a].Select(edge => edge.Kind).Distinct());
        Assert.Single(first[b]);
        Assert.DoesNotContain(first[a], edge => edge.Kind == nameof(EdgeKind.Reads));

        graph.ReadIncoming([a, b], [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Single(counting.Reads);

        var combined = graph.ReadIncoming([a, b], [nameof(EdgeKind.Calls), nameof(EdgeKind.Reads)], CancellationToken.None);
        Assert.Equal(2, counting.Reads.Count);
        Assert.Equal([nameof(EdgeKind.Reads)], counting.Reads[1].Kinds);
        Assert.Equal(3, combined[a].Count);
        Assert.Single(combined[a], edge => edge.Kind == nameof(EdgeKind.Reads));
        graph.ReadIncoming([a], [nameof(EdgeKind.Reads)], CancellationToken.None);
        Assert.Equal(2, counting.Reads.Count);

        var full = graph.ReadIncoming([a, b], null, CancellationToken.None);
        Assert.Equal(3, counting.Reads.Count);
        Assert.Null(counting.Reads[2].Kinds);
        Assert.Equal(3, full[a].Count);
        Assert.Equal(3, full[a].Select(edge => (edge.SourceSymbolId, edge.Kind)).Distinct().Count());
        Assert.Single(full[b]);
        graph.ReadIncoming([a, b], null, CancellationToken.None);
        Assert.Equal(3, counting.Reads.Count);

        var outgoing = graph.ReadOutgoing([a, b], [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Equal(4, counting.Reads.Count);
        Assert.Equal(nameof(IEdgeStore.ReadOutgoingPage), counting.Reads[3].Method);
        Assert.Single(outgoing[a]);
        Assert.Single(outgoing[b]);
        graph.ReadOutgoing([a], [nameof(EdgeKind.Reads)], CancellationToken.None);
        Assert.Equal(5, counting.Reads.Count);
        graph.ReadOutgoing([a, b], null, CancellationToken.None);
        Assert.Equal(6, counting.Reads.Count);
        Assert.Equal(2, graph.ReadOutgoing([a, b], null, CancellationToken.None)[a].Count);
        Assert.Equal(6, counting.Reads.Count);

        var fresh = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var freshGraph = new TraversalGraph(fresh, declarations, "snap", false);
        freshGraph.ReadIncoming([a, b], [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Single(fresh.Reads);
    }

    [Fact]
    public void SharedEdges_BothVisibilityModesFilterOnlyVisibleView()
    {
        var a = "M:Ns.A|Asm";
        var visible = "M:Ns.Visible|Asm";
        var generated = "M:Ns.Generated|Asm";
        var mixed = "M:Ns.Mixed|Asm";
        var edges = new List<EdgeRecord>
        {
            Edge(visible, a, nameof(EdgeKind.Calls)),
            Edge(generated, a, nameof(EdgeKind.Calls)),
            Edge(mixed, a, nameof(EdgeKind.Calls), crossGenerated: true)
        };
        var declarations = Decls(a, visible, generated, mixed);
        declarations.GeneratedOnly.Add(generated);

        var hiddenCounting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var hiddenGraph = new TraversalGraph(hiddenCounting, declarations, "snap", false);
        var hidden = hiddenGraph.ReadIncoming(a, [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Equal([visible], hidden.Select(edge => edge.SourceSymbolId).ToArray());
        Assert.Single(hiddenCounting.Reads);

        var includedCounting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var includedGraph = new TraversalGraph(includedCounting, declarations, "snap", true);
        var included = includedGraph.ReadIncoming(a, [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Equal(new[] { visible, generated, mixed }.OrderBy(id => id, StringComparer.Ordinal),
            included.Select(edge => edge.SourceSymbolId).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Single(includedCounting.Reads);
    }

    [Fact]
    public void SharedEdges_CancellationDiscardsPartialWaveAndRetryReadsAgain()
    {
        var owner = "M:Ns.Owner|Asm";
        var edges = Enumerable.Range(0, 300)
            .Select(index => Edge($"M:Ns.S{index:D3}|Asm", owner, nameof(EdgeKind.Calls)))
            .ToList();
        var declarations = Decls(new[] { owner }.Concat(edges.Select(edge => edge.SourceSymbolId)).ToArray());
        using var cts = new CancellationTokenSource();
        var counting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var graph = new TraversalGraph(counting, declarations, "snap", false);
        var canceled = false;
        counting.OnPage = _ =>
        {
            if (!canceled)
            {
                canceled = true;
                cts.Cancel();
            }
        };
        Assert.ThrowsAny<OperationCanceledException>(() =>
            graph.ReadIncoming(owner, [nameof(EdgeKind.Calls)], cts.Token));
        Assert.Single(counting.Reads);

        counting.OnPage = null;
        var retried = graph.ReadIncoming(owner, [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Equal(300, retried.Count);
        Assert.Equal(300, retried.Select(edge => edge.SourceSymbolId).Distinct().Count());
        Assert.Equal(3, counting.Reads.Count);
    }

    [Fact]
    public void SharedEdges_DeepExpansionReusesCoverageAcrossTiersImpactAndDetector()
    {
        var a = "M:Ns.A|Asm";
        var b = "M:Ns.B|Asm";
        var c = "M:Ns.C|Asm";
        var d = "M:Ns.D|Asm";
        var edges = new List<EdgeRecord>
        {
            Edge(b, a, nameof(EdgeKind.Calls)),
            Edge(c, b, nameof(EdgeKind.Calls)),
            Edge(d, c, nameof(EdgeKind.Calls)),
            Edge("M:Ns.ZCaller|Asm", a, nameof(EdgeKind.Reads))
        };
        var declarations = Decls(a, b, c, d, "M:Ns.ZCaller|Asm");
        var counting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var context = new ContextTierContext(counting, declarations, "snap", SymbolId.Parse(a), 3, false);

        Assert.Equal([b, "M:Ns.ZCaller|Asm"], ((IContextTierBuilder)new DirectCallersTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new DirectCallersTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new DirectCallersTierBuilder(context))).Select(item => item.SymbolId).Order().ToArray());
        Assert.Equal([c, d], ((IContextTierBuilder)new SecondDegreeContextTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new SecondDegreeContextTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new SecondDegreeContextTierBuilder(context))).Select(item => item.SymbolId).ToArray());
        _ = ((IContextTierBuilder)new ContractsTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new ContractsTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new ContractsTierBuilder(context)));
        _ = ((IContextTierBuilder)new RegisteredImplementationsTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new RegisteredImplementationsTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new RegisteredImplementationsTierBuilder(context)));
        _ = ((IContextTierBuilder)new SurroundingSiblingsTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new SurroundingSiblingsTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new SurroundingSiblingsTierBuilder(context)));
        _ = ((IContextTierBuilder)new RelevantTestsTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new RelevantTestsTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new RelevantTestsTierBuilder(context)));
        var traced = new ImpactReachability(context.TraversalGraph, counting, "snap")
            .Trace(a, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(2, traced.Symbols.Max(symbol => symbol.Depth));
        var capsule = new ContextCapsule(new CapsuleAnchor(a, "Ns.A", "Method", string.Empty));
        var detector = new UncertaintyDetector(context.TraversalGraph, declarations, "snap", SymbolId.Parse(a), false);
        detector.PopulateUncertainties(capsule, []);
        detector.PopulateSuggestedVerification(capsule);

        var duplicates = counting.Reads
            .GroupBy(read => (read.Method, Owners: string.Join('\u001f', read.Owners),
                Kinds: read.Kinds == null ? "*" : string.Join('\u001f', read.Kinds), read.After))
            .Where(group => group.Count() > 1)
            .ToList();
        Assert.True(duplicates.Count == 0,
            "Duplicate page coverage: " + string.Join("; ", duplicates.Select(group => group.Key)));
    }

    [Fact]
    public void SharedEdges_SecondDegreeUsesOneIncomingPageWavePerLevel()
    {
        var a = "M:Ns.A|Asm";
        var b = "M:Ns.B|Asm";
        var c = "M:Ns.C|Asm";
        var d = "M:Ns.D|Asm";
        var e = "M:Ns.E|Asm";
        var declarations = Decls(a, b, c, d, e);
        var edges = new List<EdgeRecord>
        {
            Edge(b, a, nameof(EdgeKind.Calls)),
            Edge(c, a, nameof(EdgeKind.Calls)),
            Edge(d, a, nameof(EdgeKind.Calls)),
            Edge(e, b, nameof(EdgeKind.Calls))
        };
        var counting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var context = new ContextTierContext(counting, declarations, "snap", SymbolId.Parse(a), 2, false);
        Assert.Equal([e], ((IContextTierBuilder)new SecondDegreeContextTierBuilder(context)).Context.MaterializeCandidates(((IContextTierBuilder)new SecondDegreeContextTierBuilder(context)).Context.ListEligibleCandidates((IContextTierBuilder)new SecondDegreeContextTierBuilder(context))).Select(item => item.SymbolId).ToArray());
        var incomingReads = counting.Reads.Count(read => read.Method == nameof(IEdgeStore.ReadIncomingPage));
        Assert.Equal(2, incomingReads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(703)]
    [InlineData(1025)]
    public void WaveBounds_CountsAtMostOnePagePer256RelationsAcrossOwners(int count)
    {
        var owners = Enumerable.Range(0, 17).Select(index => $"M:Ns.O{index:D2}|Asm").ToList();
        var edges = new List<EdgeRecord>();
        for (var index = 0; index < count; index++)
        {
            var owner = owners[index % owners.Count];
            edges.Add(Edge($"M:Ns.S{index:D4}|Asm", owner, nameof(EdgeKind.Calls)));
        }
        var declarations = Decls([.. owners, .. edges.Select(edge => edge.SourceSymbolId)]);
        var counting = new CountingPageStore(new FakeCapsuleEdgeStore(edges));
        var graph = new TraversalGraph(counting, declarations, "snap", false);
        var incoming = graph.ReadIncoming(owners, [nameof(EdgeKind.Calls)], CancellationToken.None);
        var expectedPages = Math.Max(1, (count + 255) / 256);
        Assert.Equal(count, incoming.Values.Sum(rows => rows.Count));
        Assert.Equal(expectedPages, counting.Reads.Count(read => read.Method == nameof(IEdgeStore.ReadIncomingPage)));

        var outgoingEdges = new List<EdgeRecord>();
        for (var index = 0; index < count; index++)
        {
            var owner = owners[index % owners.Count];
            outgoingEdges.Add(Edge(owner, $"M:Ns.T{index:D4}|Asm", nameof(EdgeKind.Calls)));
        }
        var outgoingCounting = new CountingPageStore(new FakeCapsuleEdgeStore(outgoingEdges));
        var outgoingGraph = new TraversalGraph(outgoingCounting, declarations, "snap", false);
        var outgoing = outgoingGraph.ReadOutgoing(owners, [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Equal(count, outgoing.Values.Sum(rows => rows.Count));
        Assert.Equal(expectedPages, outgoingCounting.Reads.Count(read => read.Method == nameof(IEdgeStore.ReadOutgoingPage)));
    }

    [Fact]
    public void WaveBounds_NoSupportAndEachSupportKind_InRealStoreTrace()
    {
        var owners = Enumerable.Range(0, 300).Select(index => $"M:Ns.O{index:D3}|Asm").ToList();
        var edges = new List<EdgeRecord>();
        foreach (var kind in DispatchEligibility.AccessEvidenceKinds)
            foreach (var owner in owners)
                edges.Add(Edge(owner, $"M:Ns.T:{kind}|Asm", kind));
        using (var setup = OpenStore())
        {
            SeedSnapshot(setup);
            setup.SaveEdges("s1", edges);
        }
        using var store = OpenStore();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        var counting = new CountingPageStore(store) { Trace = trace };
        var graph = new TraversalGraph(counting, null, "s1", true);

        graph.ReadOutgoing(owners, [nameof(EdgeKind.Inherits)], CancellationToken.None);
        Assert.Single(counting.Reads);
        Assert.InRange(counting.Reads[0].Statements, 1, 2);

        foreach (var kind in DispatchEligibility.AccessEvidenceKinds)
        {
            counting.Reads.Clear();
            var rows = graph.ReadOutgoing(owners, [kind], CancellationToken.None);
            Assert.Equal(300, rows.Values.Sum(list => list.Count));
            Assert.Equal(2, counting.Reads.Count);
            Assert.All(counting.Reads, read => Assert.InRange(read.Statements, 1, 2));
        }

        counting.Reads.Clear();
        var incoming = graph.ReadIncoming(owners, [nameof(EdgeKind.Calls)], CancellationToken.None);
        Assert.Equal(0, incoming.Values.Sum(list => list.Count));
        Assert.Single(counting.Reads);
        Assert.InRange(counting.Reads[0].Statements, 1, 3);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        return store;
    }

    private static void SeedSnapshot(SqliteIndexStore store)
    {
        store.SaveWorkspace("w1", "gitroot", "solution.sln");
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = "s1",
            WorkspaceId = "w1",
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow
        });
    }
}
