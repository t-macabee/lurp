using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class ImpactGroupWorkTests : IntegrationTestBase
{
    private static readonly string Anchor = "A";
    private static readonly string Leaf = "ZLeaf";

    private sealed class CountingEdgeStore(IEdgeStore inner) : IEdgeStore
    {
        public int SiteLoads { get; private set; }
        public List<(string SourceSymbolId, string TargetSymbolId, string Kind)> SiteTriples { get; } = [];
        public int NonGeneratedSiteLoads { get; private set; }

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
            inner.ReadIncomingPage(snapshotId, ownerIds, kinds, after, cancellationToken);

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
            inner.ReadOutgoingPage(snapshotId, ownerIds, kinds, after, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples)
        {
            SiteLoads++;
            var triples = edgeTriples.ToList();
            SiteTriples.AddRange(triples);
            return inner.GetEdgeSites(snapshotId, triples);
        }

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetNonGeneratedEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges)
        {
            NonGeneratedSiteLoads++;
            return inner.GetNonGeneratedEdgesAtSites(snapshotId, edges);
        }

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) =>
            inner.GetAnnotations(snapshotId, symbolId);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);
    }

    private static EdgeRecord Edge(string source, string target, string kind = nameof(EdgeKind.Calls),
        string provenance = Provenance.CompilerProved, string? document = null, int? line = null,
        string? receiver = null) => new()
    {
        SnapshotId = "snap",
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        ExtractorVersion = VersionConstants.ExtractorVersion,
        SourceDocumentPath = document,
        SourceStartLine = line,
        SourceStartColumn = line.HasValue ? 0 : null,
        SourceEndLine = line,
        SourceEndColumn = line.HasValue ? 5 : null,
        ReceiverTypeConstraintsJson = receiver,
        Sites = document == null ? [] : [new EdgeSite(document, line ?? 0, 0, line ?? 0, 5)]
    };

    private static string Neighbor(int index) => $"N{index:D4}";

    private static List<EdgeRecord> SimpleFirstHopEdges(int count, ImpactDirection direction, bool located = false)
    {
        var edges = new List<EdgeRecord>();
        for (var index = 0; index < count; index++)
        {
            var neighbor = Neighbor(index);
            var document = located ? "src/Graph.cs" : null;
            var line = located ? index + 1 : (int?)null;
            edges.Add(direction == ImpactDirection.Downstream
                ? Edge(Anchor, neighbor, document: document, line: line)
                : Edge(neighbor, Anchor, document: document, line: line));
        }
        if (count > 0)
            edges.Add(direction == ImpactDirection.Downstream
                ? Edge(Neighbor(0), Leaf, document: located ? "src/Graph.cs" : null, line: located ? 900 : null)
                : Edge(Leaf, Neighbor(0), document: located ? "src/Graph.cs" : null, line: located ? 900 : null));
        return edges;
    }

    private static (ImpactReachability Reachability, CountingEdgeStore Store) Reach(
        List<EdgeRecord> edges, string anchor = "A", string snapshotId = "snap",
        IDeclarationStore? declarations = null, bool includeGenerated = true)
    {
        var store = new CountingEdgeStore(new FakeCapsuleEdgeStore(edges));
        var reachability = new ImpactReachability(store, snapshotId, declarations, includeGenerated);
        return (reachability, store);
    }

    private static ImpactResponse Page(ImpactReachability reachability, ImpactReachabilityResult result,
        string anchor, ImpactDirection direction, int maxDepth, int offset, int limit = 50,
        Func<ImpactResponse, int>? measure = null) =>
        ImpactPaging.BuildSymbolsResponse(
            "snap",
            new { },
            anchor,
            direction,
            maxDepth,
            result,
            reachability,
            [],
            offset,
            limit,
            "fp",
            ImpactRequest.CursorKind,
            measure ?? (static _ => 0));

    private static JsonElement Truncated(ImpactResponse response)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response));
        return document.RootElement.GetProperty("truncated").Clone();
    }

    private static string? NextCursor(ImpactResponse response)
    {
        var truncated = Truncated(response);
        return truncated.ValueKind == JsonValueKind.Null ? null : truncated.GetProperty("cursor").GetString();
    }

    private static List<(string Source, string Target, string Kind, string Provenance, int Count, int MaxDepth)> GroupTuples(
        ImpactResponse response) =>
        response.groups.Select(group => (
            group.first_hop_source_symbol_id,
            group.first_hop_target_symbol_id,
            group.edge_kind,
            group.provenance,
            group.symbol_count,
            group.max_depth)).ToList();

    private static List<(string Source, string Target, string Kind, string Provenance, int Count, int MaxDepth)>
        ExpectedSimpleGroups(int count, ImpactDirection direction)
    {
        var groups = new List<(string, string, string, string, int, int)>();
        if (count == 0)
            return groups;
        groups.Add(direction == ImpactDirection.Downstream
            ? (Anchor, Neighbor(0), nameof(EdgeKind.Calls), Provenance.CompilerProved, 2, 2)
            : (Neighbor(0), Anchor, nameof(EdgeKind.Calls), Provenance.CompilerProved, 2, 2));
        for (var index = 1; index < count; index++)
        {
            groups.Add(direction == ImpactDirection.Downstream
                ? (Anchor, Neighbor(index), nameof(EdgeKind.Calls), Provenance.CompilerProved, 1, 1)
                : (Neighbor(index), Anchor, nameof(EdgeKind.Calls), Provenance.CompilerProved, 1, 1));
        }
        return groups;
    }

    private static List<string> ExpectedSimpleSymbols(int count)
    {
        var symbols = Enumerable.Range(0, count).Select(Neighbor).ToList();
        if (count > 0)
        {
            symbols.Add(Leaf);
            return [.. Enumerable.Range(0, count).Select(Neighbor), Leaf];
        }
        return symbols;
    }

    [Theory]
    [InlineData(0, ImpactDirection.Downstream)]
    [InlineData(0, ImpactDirection.Upstream)]
    [InlineData(1, ImpactDirection.Downstream)]
    [InlineData(1, ImpactDirection.Upstream)]
    [InlineData(50, ImpactDirection.Downstream)]
    [InlineData(50, ImpactDirection.Upstream)]
    [InlineData(51, ImpactDirection.Downstream)]
    [InlineData(51, ImpactDirection.Upstream)]
    [InlineData(703, ImpactDirection.Downstream)]
    [InlineData(703, ImpactDirection.Upstream)]
    public void PageMatrix_FirstHopCounts_BothDirections_HandDerivedPages(int count, ImpactDirection direction)
    {
        var edges = SimpleFirstHopEdges(count, direction);
        var (reachability, _) = Reach(edges);
        var result = reachability.Trace(Anchor, direction, 3);
        var expectedSymbols = ExpectedSimpleSymbols(count);
        var expectedGroups = ExpectedSimpleGroups(count, direction);
        Assert.Equal(expectedSymbols, result.Symbols.Select(symbol => symbol.SymbolId).ToList());

        var collectedSymbols = new List<string>();
        var offset = 0;
        while (true)
        {
            var page = Page(reachability, result, Anchor, direction, 3, offset, 50);
            Assert.Equal(expectedSymbols.Count, page.symbol_count_total);
            Assert.Equal(expectedGroups.Count, page.group_count_total);
            Assert.Equal(offset, page.offset);
            collectedSymbols.AddRange(page.symbols.Select(symbol => symbol.symbol_id));
            if (offset == 0)
            {
                Assert.Equal(expectedGroups.Take(ImpactPaging.MaxFirstPageGroups), GroupTuples(page));
                Assert.Equal(expectedGroups.Count > page.groups.Count, page.groups_truncated);
            }
            else
            {
                Assert.Empty(page.groups);
                Assert.Equal(expectedGroups.Count > ImpactPaging.MaxFirstPageGroups, page.groups_truncated);
            }

            var cursor = NextCursor(page);
            var remaining = expectedSymbols.Count - (offset + page.symbols.Count);
            if (remaining > 0)
            {
                Assert.NotEqual(JsonValueKind.Null, Truncated(page).ValueKind);
                Assert.Equal("limit", Truncated(page).GetProperty("reason").GetString());
                Assert.Equal(remaining, Truncated(page).GetProperty("remaining").GetInt32());
                Assert.NotNull(cursor);
                var decoded = SequenceCursor.TryDecode(cursor!);
                Assert.NotNull(decoded);
                Assert.Equal(offset + page.symbols.Count, decoded!.Offset);
                offset = decoded.Offset;
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, Truncated(page).ValueKind);
                Assert.Null(cursor);
                break;
            }
        }

        Assert.Equal(expectedSymbols, collectedSymbols);

        var pastEnd = Page(reachability, result, Anchor, direction, 3, expectedSymbols.Count + 5, 50);
        Assert.Empty(pastEnd.symbols);
        Assert.Empty(pastEnd.hops);
        Assert.Equal(JsonValueKind.Null, Truncated(pastEnd).ValueKind);
        Assert.Equal(expectedSymbols.Count, pastEnd.symbol_count_total);
        Assert.Equal(expectedGroups.Count, pastEnd.group_count_total);
        Assert.Equal(expectedGroups.Count > ImpactPaging.MaxFirstPageGroups, pastEnd.groups_truncated);
    }

    [Fact]
    public void ConvergingPathsCyclesAndTies_UseWitnessFirstHop()
    {
        var edges = new List<EdgeRecord>
        {
            Edge(Anchor, "B"),
            Edge(Anchor, "C"),
            Edge("B", "D"),
            Edge("C", "D"),
            Edge("D", "B")
        };
        var (reachability, _) = Reach(edges);
        var downstream = reachability.Trace(Anchor, ImpactDirection.Downstream, 5);
        Assert.Equal(["B", "C", "D"], downstream.Symbols.Select(symbol => symbol.SymbolId));
        Assert.Equal(2L, downstream.Symbols.Single(symbol => symbol.SymbolId == "D").ShortestPathCount);
        var first = Page(reachability, downstream, Anchor, ImpactDirection.Downstream, 5, 0);
        Assert.Equal(
            [
                (Anchor, "B", nameof(EdgeKind.Calls), Provenance.CompilerProved, 2, 2),
                (Anchor, "C", nameof(EdgeKind.Calls), Provenance.CompilerProved, 1, 1)
            ],
            GroupTuples(first));

        var upstreamEdges = new List<EdgeRecord>
        {
            Edge("B", "Z"),
            Edge("C", "Z"),
            Edge("A", "B"),
            Edge("A", "C")
        };
        var (upstreamReach, _) = Reach(upstreamEdges);
        var upstream = upstreamReach.Trace("Z", ImpactDirection.Upstream, 5);
        Assert.Equal(["B", "C", "A"], upstream.Symbols.Select(symbol => symbol.SymbolId));
        Assert.Equal(2L, upstream.Symbols.Single(symbol => symbol.SymbolId == "A").ShortestPathCount);
        var upstreamPage = Page(upstreamReach, upstream, "Z", ImpactDirection.Upstream, 5, 0);
        Assert.Equal(
            [
                ("B", "Z", nameof(EdgeKind.Calls), Provenance.CompilerProved, 2, 2),
                ("C", "Z", nameof(EdgeKind.Calls), Provenance.CompilerProved, 1, 1)
            ],
            GroupTuples(upstreamPage));
    }

    [Fact]
    public void MultipleSeeds_TerminateWitnessAndKeepFirstEdgeIdentity()
    {
        var anchor = "T:Ns.Anchor";
        var member = "M:Ns.Member";
        var x = "M:Ns.A";
        var y = "M:Ns.B";
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(anchor, "Ns.Anchor", IndexedSymbolKind.Type);
        declarations.Add(member, "Ns.Member");
        declarations.Add(x, "Ns.A");
        declarations.Add(y, "Ns.B");
        var edges = new List<EdgeRecord>
        {
            Edge(anchor, member, nameof(EdgeKind.Declares)),
            Edge(member, x),
            Edge(anchor, y)
        };
        var (reachability, _) = Reach(edges, anchor, declarations: declarations);
        var result = reachability.Trace(anchor, ImpactDirection.Downstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal([x, y], result.Symbols.Select(symbol => symbol.SymbolId));
        Assert.Equal([member], result.WitnessPath(x).Select(hop => hop.SourceSymbolId));
        Assert.Equal([anchor], result.WitnessPath(y).Select(hop => hop.SourceSymbolId));
        var page = Page(reachability, result, anchor, ImpactDirection.Downstream, 2, 0);
        Assert.Equal(
            [
                (member, x, nameof(EdgeKind.Calls), Provenance.CompilerProved, 1, 1),
                (anchor, y, nameof(EdgeKind.Calls), Provenance.CompilerProved, 1, 1)
            ],
            GroupTuples(page));
    }

    [Fact]
    public void AccessSpecificHopFor_AndSupportEdge_DetermineFirstHopAndKindOrder()
    {
        var property = "P:Ns.Holder.Value";
        var getter = "M:Ns.Holder.Value.get";
        var setter = "M:Ns.Holder.Value.set";
        var bodyGet = "M:Ns.Body.Get";
        var bodySet = "M:Ns.Body.Set";
        var x = "M:Ns.X.Run";
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in new[] { property, getter, setter, bodyGet, bodySet, x })
            declarations.Add(id, id);
        declarations.Add(getter, getter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"get","associated_symbol":"P:Ns.Holder.Value"}""");
        declarations.Add(setter, setter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"set","associated_symbol":"P:Ns.Holder.Value"}""");
        declarations.SetAccessors(property, [(getter, "get"), (setter, "set")]);
        var edges = new List<EdgeRecord>
        {
            Edge(x, property, nameof(EdgeKind.Reads)),
            Edge(x, property, nameof(EdgeKind.Writes), Provenance.FrameworkDerived),
            Edge(getter, bodyGet),
            Edge(setter, bodySet)
        };
        var (reachability, _) = Reach(edges, x, declarations: declarations, includeGenerated: false);
        var result = reachability.Trace(x, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(2, result.WitnessPath(bodyGet).Count);
        Assert.Equal(nameof(EdgeKind.Reads), result.WitnessPath(bodyGet)[0].EdgeKind);
        Assert.Equal(nameof(EdgeKind.Writes), result.WitnessPath(bodySet)[0].EdgeKind);
        var page = Page(reachability, result, x, ImpactDirection.Downstream, 3, 0);
        Assert.Equal(
            [
                (x, property, nameof(EdgeKind.Reads), Provenance.CompilerProved, 2, 2),
                (x, property, nameof(EdgeKind.Writes), Provenance.FrameworkDerived, 1, 2)
            ],
            GroupTuples(page));

        var baseType = "T:Ns.Base";
        var midType = "T:Ns.Mid";
        var otherType = "T:Ns.Other";
        var mid2Type = "T:Ns.Mid2";
        var baseV = "M:Ns.Base.V";
        var midV = "M:Ns.Mid.V";
        var mid2V = "M:Ns.Mid2.V";
        var leafV = "M:Ns.Leaf.V";
        var caller = "M:Ns.Caller.Run";
        var supportDeclarations = new FakeCapsuleDeclarationStore();
        foreach (var id in new[] { baseType, midType, otherType, mid2Type, baseV, midV, mid2V, leafV, caller })
            supportDeclarations.Add(id, id, SymbolId.DocCommentIdOf(id) is ['T', ':', ..] ? IndexedSymbolKind.Type : IndexedSymbolKind.Method);
        var supportEdges = new List<EdgeRecord>
        {
            Edge(baseType, baseV, nameof(EdgeKind.Declares)),
            Edge(midType, midV, nameof(EdgeKind.Declares)),
            Edge(mid2Type, mid2V, nameof(EdgeKind.Declares)),
            Edge(midType, baseType, nameof(EdgeKind.Inherits)),
            Edge(otherType, baseType, nameof(EdgeKind.Inherits)),
            Edge(mid2Type, baseType, nameof(EdgeKind.Inherits)),
            Edge(baseV, midV, nameof(EdgeKind.MayDispatchTo)),
            Edge(baseV, mid2V, nameof(EdgeKind.MayDispatchTo)),
            Edge(mid2V, leafV),
            Edge(caller, baseV, nameof(EdgeKind.Calls), receiver: """[["T:Ns.Mid"]]"""),
            Edge(caller, baseV, nameof(EdgeKind.StaticallyCalls)),
            Edge(caller, baseV, nameof(EdgeKind.MethodGroupRef), Provenance.FrameworkDerived)
        };
        var (supportReach, _) = Reach(supportEdges, caller, declarations: supportDeclarations, includeGenerated: false);
        var supportResult = supportReach.Trace(caller, ImpactDirection.Downstream, 4, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(
            [caller + "-MethodGroupRef->" + baseV, baseV + "-MayDispatchTo->" + mid2V, mid2V + "-Calls->" + leafV],
            supportResult.WitnessPath(leafV).Select(hop => $"{hop.SourceSymbolId}-{hop.EdgeKind}->{hop.TargetSymbolId}"));
        var supportPage = Page(supportReach, supportResult, caller, ImpactDirection.Downstream, 4, 0);
        Assert.Equal(
            [
                (caller, baseV, nameof(EdgeKind.Calls), Provenance.CompilerProved, 2, 2),
                (caller, baseV, nameof(EdgeKind.MethodGroupRef), Provenance.FrameworkDerived, 2, 3)
            ],
            GroupTuples(supportPage));
    }

    [Fact]
    public void FirstPageSizeCut_KeepsTotalAndLaterPagesCompareWithFifty()
    {
        foreach (var count in new[] { 50, 51 })
        {
            var edges = SimpleFirstHopEdges(count, ImpactDirection.Downstream, located: true);
            var (reachability, store) = Reach(edges);
            var result = reachability.Trace(Anchor, ImpactDirection.Downstream, 3);
            var measures = 0;
            int Measure(ImpactResponse response)
            {
                measures++;
                return response.groups.Count > 10 ? int.MaxValue : 1;
            }

            var first = Page(reachability, result, Anchor, ImpactDirection.Downstream, 3, 0, 50, Measure);
            Assert.Single(first.symbols);
            Assert.Equal(10, first.groups.Count);
            Assert.Equal(count, first.group_count_total);
            Assert.True(first.groups_truncated);
            Assert.Equal("size", Truncated(first).GetProperty("reason").GetString());
            Assert.True(measures > 1);
            Assert.Equal(1, store.SiteLoads);
            var cursor = NextCursor(first);
            Assert.NotNull(cursor);
            var offset = SequenceCursor.TryDecode(cursor!)!.Offset;
            Assert.Equal(1, offset);

            var second = Page(reachability, result, Anchor, ImpactDirection.Downstream, 3, offset, 50,
                static _ => 1);
            Assert.Empty(second.groups);
            Assert.Equal(count, second.group_count_total);
            Assert.Equal(count > ImpactPaging.MaxFirstPageGroups, second.groups_truncated);
            Assert.Equal(2, store.SiteLoads);
        }
    }

    [Fact]
    public void SiteLoad_UsesOnlyWindowLocatedTriples_AndNotFittingMeasurements()
    {
        var edges = new List<EdgeRecord>
        {
            Edge(Anchor, "B1", document: "src/A.cs", line: 1),
            Edge(Anchor, "B2", document: "src/A.cs", line: 2),
            Edge(Anchor, "B3")
        };
        var (located, locatedStore) = Reach(edges);
        var result = located.Trace(Anchor, ImpactDirection.Downstream, 1);
        var measures = 0;
        var page = Page(located, result, Anchor, ImpactDirection.Downstream, 1, 0, 50, response =>
        {
            measures++;
            return response.symbols.Count > 1 ? int.MaxValue : 1;
        });
        Assert.Single(page.symbols);
        Assert.True(measures > 1);
        Assert.Equal(1, locatedStore.SiteLoads);
        Assert.Equal(
            [(Anchor, "B1", nameof(EdgeKind.Calls)), (Anchor, "B2", nameof(EdgeKind.Calls))],
            locatedStore.SiteTriples);

        locatedStore.SiteTriples.Clear();
        var unlocatedOnly = Page(located, result, Anchor, ImpactDirection.Downstream, 1, 2, 50);
        Assert.Equal(["B3"], unlocatedOnly.symbols.Select(symbol => symbol.symbol_id));
        Assert.Equal(1, locatedStore.SiteLoads);
        Assert.Empty(locatedStore.SiteTriples);

        var unlocatedEdges = new List<EdgeRecord> { Edge(Anchor, "B1"), Edge(Anchor, "B2") };
        var (unlocated, unlocatedStore) = Reach(unlocatedEdges);
        var unlocatedResult = unlocated.Trace(Anchor, ImpactDirection.Downstream, 1);
        _ = Page(unlocated, unlocatedResult, Anchor, ImpactDirection.Downstream, 1, 0, 50);
        Assert.Equal(0, unlocatedStore.SiteLoads);
        Assert.Equal(0, unlocatedStore.NonGeneratedSiteLoads);
    }

    [Fact]
    public void InvalidCursors_AreRejectedWithContractErrors()
    {
        var fingerprint = ImpactRequest.ComputeFingerprint(Anchor, ImpactDirection.Downstream, 3, null, null);
        Assert.True(RequestError.TryDecodeAndValidateCursor(
            new SequenceCursor("snap", fingerprint, ImpactRequest.CursorKind, 2).Encode(),
            "snap", fingerprint, ImpactRequest.CursorKind, out var offset, out var error));
        Assert.Null(error);
        Assert.Equal(2, offset);

        foreach (var raw in new[]
                 {
                     "not-a-token",
                     new SequenceCursor("other", fingerprint, ImpactRequest.CursorKind, 2).Encode(),
                     new SequenceCursor("snap", "wrong", ImpactRequest.CursorKind, 2).Encode(),
                     new SequenceCursor("snap", fingerprint, "context", 2).Encode()
                 })
        {
            Assert.False(RequestError.TryDecodeAndValidateCursor(
                raw, "snap", fingerprint, ImpactRequest.CursorKind, out _, out var failure));
            Assert.NotNull(failure);
            Assert.Equal(RequestErrorKind.InvalidCursor, failure!.Kind);
            Assert.StartsWith("ERROR: ", failure.FormatCli(), StringComparison.Ordinal);
        }
    }

    private sealed record RequestCounts(int OpenPragmas, int SchemaProbes, int ReadableChecks,
        int Resolutions, int SymbolBatches, int Metadata, int Freshness, int SemanticCauses,
        int IncomingPages, int SiteLoads, int OtherEdges, int Unknown, int Total);

    private static RequestCounts ClassifyRequest(List<string> statements)
    {
        var open = 0;
        var schema = 0;
        var readable = 0;
        var resolution = 0;
        var symbolBatches = 0;
        var metadata = 0;
        var freshness = 0;
        var semantic = 0;
        var incoming = 0;
        var sites = 0;
        var otherEdges = 0;
        var unknown = 0;
        var headerSeen = 0;
        var refsSeen = 0;
        var projectsSeen = 0;
        foreach (var raw in statements)
        {
            var sql = Regex.Replace(raw, @"\s+", " ").Trim();
            if (sql.StartsWith("PRAGMA ", StringComparison.Ordinal))
                open++;
            else if (sql.Contains("FROM sqlite_master WHERE type='table' AND name='schema_metadata'", StringComparison.Ordinal) ||
                     sql.Contains("SELECT version FROM schema_metadata", StringComparison.Ordinal))
                schema++;
            else if (sql.Contains("SELECT status FROM snapshots WHERE snapshot_id =", StringComparison.Ordinal))
                readable++;
            else if (sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal) &&
                     sql.Contains("FROM json_each(", StringComparison.Ordinal))
                symbolBatches++;
            else if (sql.Contains("FROM symbols s JOIN snapshot_symbols ss", StringComparison.Ordinal) &&
                     !sql.Contains("json_each(", StringComparison.Ordinal))
                resolution++;
            else if (sql.Contains("FROM snapshots s JOIN workspaces w", StringComparison.Ordinal) &&
                     sql.Contains("WHERE s.snapshot_id =", StringComparison.Ordinal))
            {
                if (headerSeen++ == 0) metadata++;
                else freshness++;
            }
            else if (sql.Contains("FROM project_references pr JOIN projects p", StringComparison.Ordinal))
            {
                if (refsSeen++ == 0) metadata++;
                else freshness++;
            }
            else if (sql.Contains("FROM projects WHERE snapshot_id =", StringComparison.Ordinal))
            {
                if (projectsSeen++ == 0) metadata++;
                else freshness++;
            }
            else if (sql.Contains("FROM snapshot_documents sd JOIN document_versions dv", StringComparison.Ordinal))
                freshness++;
            else if (sql.Contains("FROM semantic_changes", StringComparison.Ordinal))
                semantic++;
            else if (sql.Contains("JOIN edge_sites es", StringComparison.Ordinal) &&
                     sql.Contains("json_extract(j.value, '$[0]')", StringComparison.Ordinal))
                sites++;
            else if (sql.Contains("FROM edges", StringComparison.Ordinal) &&
                     sql.Contains("ORDER BY target_symbol_id, kind, source_symbol_id", StringComparison.Ordinal))
                incoming++;
            else if (sql.Contains("FROM edges", StringComparison.Ordinal))
                otherEdges++;
            else
                unknown++;
        }
        return new RequestCounts(open, schema, readable, resolution, symbolBatches, metadata, freshness,
            semantic, incoming, sites, otherEdges, unknown, statements.Count);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(703)]
    public async Task RequestTrace_SmallAndLarge_UsesBoundedWavesWindowSitesAndNoGroupSql(int count)
    {
        var calls = string.Join("\n", Enumerable.Range(0, count).Select(index =>
            $"        public static void M{index:D4}() => ImpactHub.Anchor.Go();"));
        CreateProject("ImpactHub", new Dictionary<string, string>
        {
            ["Calls.cs"] = $$"""
                namespace ImpactHub;
                public static class Anchor { public static void Go() { } }
                public static class Callers
                {
                {{calls}}
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var target = ResolveSymbolId(snapshotId, "global::ImpactHub.Anchor.Go");
        var sessionArgs = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(sessionArgs);
        var tool = new ImpactTool(session);
        var prewarmed = session.OpenReadStore();
        var connection = WriteObserver.GetStoreConnection(prewarmed);
        using var trace = new StatementTrace(connection);
        trace.Start();
        prewarmed.Dispose();

        var expectedIncoming = Math.Max(1, (count + 255) / 256) + 1;
        string? cursor = null;
        var firstPageCounts = default(RequestCounts);
        foreach (var pageIndex in new[] { 0, 1 })
        {
            session.InvalidateFreshnessCache();
            trace.Clear();
            var json = McpToolText.Of(tool.LurpImpact(
                symbol: target, direction: "upstream", kinds: ["Calls"], max_depth: 1, limit: 1, cursor: cursor));
            var statements = trace.Statements.ToList();
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            Assert.Equal(count, root.GetProperty("symbol_count_total").GetInt32());
            Assert.Equal(count, root.GetProperty("group_count_total").GetInt32());
            if (pageIndex == 0)
            {
                Assert.Equal(Math.Min(count, ImpactPaging.MaxFirstPageGroups), root.GetProperty("groups").GetArrayLength());
                Assert.Equal(count > ImpactPaging.MaxFirstPageGroups, root.GetProperty("groups_truncated").GetBoolean());
                cursor = root.GetProperty("truncated").GetProperty("cursor").GetString();
                Assert.NotNull(cursor);
            }
            else
            {
                Assert.Empty(root.GetProperty("groups").EnumerateArray());
                Assert.Equal(count > ImpactPaging.MaxFirstPageGroups, root.GetProperty("groups_truncated").GetBoolean());
            }

            var counts = ClassifyRequest(statements);
            Assert.Equal(0, counts.OpenPragmas);
            Assert.Equal(2, counts.SchemaProbes);
            Assert.Equal(1, counts.ReadableChecks);
            Assert.Equal(1, counts.Resolutions);
            Assert.Equal(2, counts.SymbolBatches);
            Assert.Equal(3, counts.Metadata);
            Assert.Equal(1, counts.Freshness);
            Assert.Equal(1, counts.SemanticCauses);
            Assert.True(counts.IncomingPages == expectedIncoming,
                $"Incoming pages {counts.IncomingPages}, expected {expectedIncoming}: {string.Join(" | ", statements)}");
            Assert.Equal(1, counts.SiteLoads);
            Assert.Equal(0, counts.OtherEdges);
            Assert.Equal(0, counts.Unknown);
            Assert.Equal(2 + 1 + 1 + 2 + 3 + 1 + 1 + expectedIncoming + 1, counts.Total);
            if (pageIndex == 0)
                firstPageCounts = counts;
            else
                Assert.Equal(firstPageCounts, counts);
        }

        var pooled = session.OpenReadStore();
        Assert.Same(connection, WriteObserver.GetStoreConnection(pooled));
        pooled.Dispose();
    }

    [Fact]
    public void PageAssembly_OnlyWindowUsesWitnessPath_AndGroupBuilderIsFirstPageOnly()
    {
        var path = Path.Combine(TestRepoRoot.Find(), "src", "Workspace", "ImpactPaging.cs");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
        var root = tree.GetRoot();
        var assembly = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == nameof(ImpactPaging.BuildSymbolsResponse));
        var witnessPathCalls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Count(invocation => IsNamed(invocation, nameof(ImpactReachabilityResult.WitnessPath)));
        var groupInvocations = assembly.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(invocation => IsNamed(invocation, "BuildFirstHopGroups"))
            .ToList();
        var guarded = groupInvocations.Count == 1 && groupInvocations[0].Ancestors().OfType<IfStatementSyntax>()
            .Any(statement => Regex.IsMatch(statement.Condition.ToString(), @"\boffset\b") &&
                              Regex.IsMatch(statement.Condition.ToString(), @"\b0\b"));
        Assert.True(witnessPathCalls == 1,
            $"Expected only the window WitnessPath call site in ImpactPaging; actual 2 includes per-symbol group building. Count={witnessPathCalls}.");
        Assert.True(guarded,
            $"Expected BuildFirstHopGroups guarded by offset == 0; actual invocations={groupInvocations.Count}, guarded={guarded}.");
    }

    private static bool IsNamed(InvocationExpressionSyntax invocation, string name) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == name,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText == name,
            _ => false
        };
}
