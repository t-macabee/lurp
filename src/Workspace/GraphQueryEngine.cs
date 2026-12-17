namespace Lurp.Workspace;

internal sealed class GraphQueryEngine
{
    internal const long MaxExaminedEdges = 20_000;
    internal const int MaxNodes = 10_000;

    internal static readonly IReadOnlySet<string> BridgeKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(EdgeKind.MayDispatchTo),
        nameof(EdgeKind.Handles),
        nameof(EdgeKind.RoutesTo)
    };

    private readonly IEdgeStore _edges;
    private readonly TraversalGraph _graph;
    private readonly string _snapshotId;
    private readonly IReadOnlySet<string> _relations = ImpactReachability.DefaultTraversalKinds;

    internal GraphQueryEngine(IEdgeStore edges, IDeclarationStore declarations, string snapshotId, bool includeGenerated)
    {
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(snapshotId);
        _edges = edges;
        _snapshotId = snapshotId;
        _graph = new TraversalGraph(edges, declarations, snapshotId, includeGenerated);
    }

    internal sealed record Row(string Direction, string Relation, string FarSymbolId, EdgeRecord Relationship);

    internal sealed record DirectionScan(
        string Direction,
        IReadOnlyList<Row> Rows,
        string? StopReason,
        long ExaminedEdges,
        long PendingEdges,
        int Nodes)
    {
        internal bool Exact => StopReason == null;
    }

    internal sealed record FacetResult(IReadOnlyList<QueryFacet> Facets, QueryScan Scan);

    internal QueryAnchor DescribeAnchor(string anchorId, CancellationToken token)
    {
        var cache = _graph.RequestCache;
        var info = cache.GetSymbolInfo(anchorId, token)
            ?? throw new InvalidOperationException($"Anchor '{anchorId}' is not in snapshot '{_snapshotId}'.");
        var metadata = cache.GetMetadata(anchorId, token);

        var parts = cache.GetParts(anchorId, token);
        cache.PrepareDocuments(parts.Select(static part => part.DocumentVersionId), token);
        var spans = new List<QuerySpan>();
        foreach (var part in parts)
        {
            if (part.FullStart is not { } start || part.FullEnd is not { } end)
                continue;
            if (cache.GetDocument(part.DocumentVersionId, token)?.LineStarts is not { Length: > 0 } lineStarts)
                continue;
            var startLine = LineNumbers.ToOneBased(SourceLineMap.FindLineIndex(lineStarts, start));
            var endLine = LineNumbers.ToOneBased(SourceLineMap.FindEndLineIndex(lineStarts, start, end));
            spans.Add(new QuerySpan(part.DocumentPath, startLine, endLine));
        }

        return new QueryAnchor(
            anchorId,
            info.FullyQualifiedName,
            info.Kind.ToString(),
            MetadataReferenceIdentity.SimpleName(info.SymbolId.AssemblyIdentity),
            SymbolMetadata.GetString(metadata, SymbolMetadataKeys.Signature),
            spans,
            spans.Sum(static span => span.end_line - span.start_line + 1));
    }

    internal FacetResult ComputeFacets(string anchorId, CancellationToken token)
    {
        var scans = new[]
        {
            Scan(anchorId, ImpactDirection.Upstream, token),
            Scan(anchorId, ImpactDirection.Downstream, token)
        };

        var relationships = scans
            .SelectMany(static scan => scan.Rows)
            .Select(static row => row.Relationship)
            .DistinctBy(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))
            .Select(static edge => new EdgeSiteSelection.Relationship(
                edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance, edge.SourceDocumentPath))
            .ToList();
        var sites = EdgeSiteSelection.Read(_edges, _snapshotId, _graph.IncludeGenerated, relationships);

        var facets = new List<QueryFacet>();
        foreach (var scan in scans)
        {
            foreach (var group in scan.Rows.GroupBy(static row => row.Relation).OrderBy(static group => group.Key, StringComparer.Ordinal))
            {
                var distinctRelationships = group
                    .Select(static row => row.Relationship)
                    .DistinctBy(static edge => (edge.SourceSymbolId, edge.TargetSymbolId))
                    .ToList();
                var siteSet = new HashSet<EdgeSite>();
                var unlocated = false;
                foreach (var edge in distinctRelationships)
                {
                    if (edge.SourceDocumentPath == null ||
                        !sites.TryGetValue((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), out var edgeSites) ||
                        edgeSites.Count == 0)
                    {
                        unlocated = true;
                        continue;
                    }

                    siteSet.UnionWith(edgeSites);
                }

                facets.Add(new QueryFacet(
                    scan.Direction,
                    group.Key,
                    group.Select(static row => row.FarSymbolId).Distinct(StringComparer.Ordinal).Count(),
                    distinctRelationships.Count,
                    siteSet.Count,
                    scan.Exact,
                    scan.Exact && !unlocated));
            }
        }

        var stop = scans.Select(static scan => scan.StopReason)
            .FirstOrDefault(static reason => reason == QueryStopReasons.EdgeCap)
            ?? scans.Select(static scan => scan.StopReason).FirstOrDefault(static reason => reason != null);
        return new FacetResult(facets, new QueryScan(
            stop,
            scans.Sum(static scan => scan.ExaminedEdges),
            scans.Sum(static scan => scan.PendingEdges),
            scans.Sum(static scan => scan.Nodes)));
    }

    internal DirectionScan Scan(string anchorId, ImpactDirection direction, CancellationToken token)
    {
        var upstream = direction == ImpactDirection.Upstream;
        var seedIds = new HashSet<string>(StringComparer.Ordinal);
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var events = new List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)>();
        var nodeCapReached = false;

        var hooks = new ReachabilityWalk.Hooks(
            Continue: (parent, edge, _) => BridgeKinds.Contains(edge.Kind) || (!upstream && seedIds.Contains(parent.SymbolId)),
            Observe: (parent, edge, result) =>
            {
                if (!nodes.Contains(result.SymbolId) && nodes.Count >= MaxNodes)
                {
                    nodeCapReached = true;
                    return;
                }
                events.Add((parent, edge, result));
                nodes.Add(result.SymbolId);
            },
            KindsFor: upstream ? null : state => seedIds.Contains(state.SymbolId) ? null : BridgeKinds,
            StopRequested: () => nodeCapReached);

        var walk = new ReachabilityWalk(_graph, anchorId, direction, _relations, null,
            upstream ? ReachabilityWalk.Policy.CallerTier : ReachabilityWalk.Policy.Impact, token, hooks);
        walk.Initialize();
        foreach (var seed in walk.Seeds)
        {
            seedIds.Add(seed);
            nodes.Add(seed);
        }

        long examined = 0;
        long pending = 0;
        string? stopReason = null;
        if (nodes.Count > MaxNodes)
        {
            stopReason = QueryStopReasons.NodeCap;
            pending = 0;
        }
        while (stopReason == null && walk.LastLevel.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (nodes.Count > MaxNodes)
            {
                stopReason = QueryStopReasons.NodeCap;
                pending = 0;
                break;
            }
            var owners = walk.LastLevel.Select(static state => state.SymbolId).Distinct(StringComparer.Ordinal).ToList();
            var levelKinds = !upstream && walk.CompletedDepth > 0 ? BridgeKinds : _relations;
            var count = upstream
                ? _edges.CountIncomingEdges(_snapshotId, owners, levelKinds, token)
                : _edges.CountOutgoingEdges(_snapshotId, owners, levelKinds, token);
            if (examined + count > MaxExaminedEdges)
            {
                stopReason = QueryStopReasons.EdgeCap;
                pending = count;
                break;
            }

            walk.AdvanceTo(walk.CompletedDepth + 1);
            if (nodeCapReached)
            {
                stopReason = QueryStopReasons.NodeCap;
                pending = count;
                break;
            }

            examined += count;
        }

        var rows = upstream ? IncomingRows(events, seedIds) : OutgoingRows(events, seedIds);
        return new DirectionScan(
            upstream ? QueryDirections.Incoming : QueryDirections.Outgoing,
            rows, stopReason, examined, pending, nodes.Count);
    }

    private List<Row> IncomingRows(
        List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)> events,
        HashSet<string> seedIds)
    {
        var rows = new Dictionary<(string Relation, string Far, string Source, string Target), Row>();
        var bridgeReached = new HashSet<ReachabilityWalk.State>();
        foreach (var (_, edge, result) in events)
        {
            if (BridgeKinds.Contains(edge.Kind))
                bridgeReached.Add(result);
        }

        foreach (var (parent, edge, _) in events)
        {
            if (!_relations.Contains(edge.Kind) || !(seedIds.Contains(parent.SymbolId) || bridgeReached.Contains(parent)) ||
                seedIds.Contains(edge.SourceSymbolId))
                continue;
            rows.TryAdd((edge.Kind, edge.SourceSymbolId, edge.SourceSymbolId, edge.TargetSymbolId),
                new Row(QueryDirections.Incoming, edge.Kind, edge.SourceSymbolId, edge));
        }

        return Ordered(rows.Values);
    }

    private List<Row> OutgoingRows(
        List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)> events,
        HashSet<string> seedIds)
    {
        var rows = new Dictionary<(string Relation, string Far, string Source, string Target), Row>();
        var originsByState = new Dictionary<ReachabilityWalk.State, List<EdgeRecord>>();
        var bridgeEvents = new Dictionary<ReachabilityWalk.State, List<(EdgeRecord Edge, ReachabilityWalk.State Result)>>();
        var queue = new Queue<ReachabilityWalk.State>();

        void Emit(EdgeRecord relationship, string far)
        {
            if (seedIds.Contains(far))
                return;
            rows.TryAdd((relationship.Kind, far, relationship.SourceSymbolId, relationship.TargetSymbolId),
                new Row(QueryDirections.Outgoing, relationship.Kind, far, relationship));
        }

        void AddOrigin(ReachabilityWalk.State state, EdgeRecord origin)
        {
            if (!originsByState.TryGetValue(state, out var origins))
                originsByState[state] = origins = [];
            if (origins.Any(existing => existing.SourceSymbolId == origin.SourceSymbolId &&
                                        existing.TargetSymbolId == origin.TargetSymbolId && existing.Kind == origin.Kind))
                return;
            origins.Add(origin);
            queue.Enqueue(state);
        }

        foreach (var (parent, edge, result) in events)
        {
            if (seedIds.Contains(parent.SymbolId))
            {
                if (_relations.Contains(edge.Kind))
                {
                    Emit(edge, edge.TargetSymbolId);
                    AddOrigin(result, edge);
                }
            }
            else if (BridgeKinds.Contains(edge.Kind))
            {
                if (!bridgeEvents.TryGetValue(parent, out var list))
                    bridgeEvents[parent] = list = [];
                list.Add((edge, result));
            }
        }

        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            if (!bridgeEvents.TryGetValue(state, out var next))
                continue;
            foreach (var origin in originsByState[state].ToList())
                foreach (var (_, result) in next)
                {
                    Emit(origin, result.SymbolId);
                    AddOrigin(result, origin);
                }
        }

        return Ordered(rows.Values);
    }

    private static List<Row> Ordered(IEnumerable<Row> rows) => rows
        .OrderBy(static row => row.Relation, StringComparer.Ordinal)
        .ThenBy(static row => row.FarSymbolId, StringComparer.Ordinal)
        .ThenBy(static row => row.Relationship.SourceSymbolId, StringComparer.Ordinal)
        .ThenBy(static row => row.Relationship.TargetSymbolId, StringComparer.Ordinal)
        .ToList();
}
