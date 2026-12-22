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

    private static readonly string[] DispatchKind = [nameof(EdgeKind.MayDispatchTo)];

    private readonly IEdgeStore _edges;
    private readonly TraversalGraph _graph;
    private readonly string _snapshotId;
    private readonly IBindingIncompletenessStore? _bindingIncompleteness;
    private readonly SnapshotRow? _snapshot;
    private readonly ProjectFacts? _projectFacts;

    internal sealed record SelectionOptions(IReadOnlySet<string> Relations, bool IncludeDirect, bool IncludePolymorphic);

    internal GraphQueryEngine(IEdgeStore edges, IDeclarationStore declarations, string snapshotId, bool includeGenerated,
        IBindingIncompletenessStore? bindingIncompleteness = null, SnapshotRow? snapshot = null,
        TraversalGraph? graph = null)
    {
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(snapshotId);
        _edges = edges;
        _snapshotId = snapshotId;
        _bindingIncompleteness = bindingIncompleteness;
        _snapshot = snapshot;
        _projectFacts = snapshot == null ? null : ProjectFacts.FromRows(snapshot.Projects);
        _graph = graph ?? new TraversalGraph(edges, declarations, snapshotId, includeGenerated);
    }

    internal sealed record Row(string Direction, string Route, string Relation, string FarSymbolId, EdgeRecord Relationship);

    internal sealed record QueryNodeFilter(IReadOnlySet<string>? Projects, bool ExcludeTests, string? NameContains, string? Scope = null);

    internal static string? NormalizeScope(string? scope) =>
        string.IsNullOrWhiteSpace(scope) ? null : scope.Replace('\\', '/').TrimEnd('/');

    internal static bool PathMatchesScope(string path, string scope)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Equals(scope, StringComparison.Ordinal) ||
               normalized.StartsWith(scope + "/", StringComparison.Ordinal);
    }

    internal sealed record SelectionResult(
        IReadOnlyList<QueryRow> Rows,
        IReadOnlyList<QueryGroup>? Groups,
        int MatchedSymbols,
        int ExcludedSymbols,
        int MatchedRelationships,
        int ExcludedRelationships,
        int MatchedSites,
        int ExcludedSites,
        IReadOnlyDictionary<(string Source, string Target, string Kind), IReadOnlyList<QueryRowSite>> SitesByRelationship,
        bool Exact,
        bool SitesExact,
        QueryScan Scan,
        GeneratedExclusions Excluded);

    internal sealed record DirectionScan(
        string Direction,
        IReadOnlyList<Row> Rows,
        string? StopReason,
        long ExaminedEdges,
        long PendingEdges,
        int Nodes,
        GeneratedExclusions Excluded)
    {
        internal bool Exact => StopReason == null;
    }

    internal sealed record GeneratedExclusions(IReadOnlyList<EdgeRecord> Seed, IReadOnlyList<EdgeRecord> Dispatch, bool Exact)
    {
        internal static GeneratedExclusions Combine(IReadOnlyList<DirectionScan> scans) => new(
            scans.SelectMany(static scan => scan.Excluded.Seed).ToList(),
            scans.SelectMany(static scan => scan.Excluded.Dispatch).ToList(),
            scans.All(static scan => scan.Excluded.Exact));
    }

    internal sealed record FacetResult(IReadOnlyList<QueryFacet> Facets, QueryScan Scan, GeneratedExclusions Excluded);

    internal QueryAnchor DescribeAnchor(string anchorId, CancellationToken token)
    {
        if (BoundaryNodeInfo.IsNodeId(anchorId))
            return new QueryAnchor(anchorId, BoundaryNodeInfo.FullyQualifiedNameOf(anchorId), BoundaryNodeInfo.Kind,
                null, null, [], 0, external: true);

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

    internal FacetResult ComputeFacets(string anchorId, IReadOnlySet<string> relations, bool includeDirect, bool includePolymorphic, CancellationToken token)
    {
        var options = new SelectionOptions(relations, includeDirect, includePolymorphic);
        var scans = new[]
        {
            Scan(anchorId, ImpactDirection.Upstream, options, token),
            Scan(anchorId, ImpactDirection.Downstream, options, token)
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
            scans.Sum(static scan => scan.Nodes)), GeneratedExclusions.Combine(scans));
    }

    internal sealed record CountResults(QueryUnresolved Unresolved, IReadOnlyList<QueryUnmodeled> Unmodeled);

    internal CountResults ComputeCounts(string anchorId, GeneratedExclusions excluded, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var registration = RegistrationMarkers.Resolve(_graph, anchorId, _graph.IncludeGenerated, token);
        var unresolved = BuildUnresolved(registration, token);

        var unmodeled = new List<QueryUnmodeled>();
        unmodeled.AddRange(BuildReflectionUnmodeled(registration.Seeds, token));
        unmodeled.AddRange(BuildBindingUnmodeled(anchorId, token));
        unmodeled.AddRange(BuildGeneratedExcluded(excluded));
        return new CountResults(unresolved, unmodeled);
    }

    private IEnumerable<QueryUnmodeled> BuildGeneratedExcluded(GeneratedExclusions excluded)
    {
        var scopes = new[] { (Name: "seed", Edges: excluded.Seed), (Name: "dispatch", Edges: excluded.Dispatch) };
        var sitesByTriple = EdgeSiteSelection.Read(_edges, _snapshotId, includeGenerated: true,
            scopes.SelectMany(static scope => scope.Edges).Select(static edge => new EdgeSiteSelection.Relationship(
                edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance, edge.SourceDocumentPath)));
        foreach (var (name, edges) in scopes)
        {
            if (edges.Count == 0)
                continue;
            var sites = new HashSet<EdgeSite>();
            var located = true;
            foreach (var edge in edges)
            {
                if (sitesByTriple.TryGetValue((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), out var edgeSites))
                    sites.UnionWith(edgeSites);
                else
                    located = false;
            }

            yield return new QueryUnmodeled("generated_excluded", name, sites.Count, excluded.Exact && located,
                ["include_generated_false"]);
        }
    }

    private QueryUnresolved BuildUnresolved(RegistrationMarkerSet registration, CancellationToken token)
    {
        var markers = registration.Markers;
        var scope = registration.ScopeIds.ToHashSet(StringComparer.Ordinal);
        var counts = new Dictionary<(string Subject, string? Form), int>();
        var sites = 0;
        var unlocated = 0;
        var relationships = 0;

        if (markers.Count > 0)
        {
            var rows = _edges.GetEdgesAtSites(_snapshotId, markers, _graph.IncludeGenerated);
            foreach (var marker in markers)
            {
                token.ThrowIfCancellationRequested();
                var key = (marker.SourceSymbolId, marker.TargetSymbolId, marker.Kind);
                if (!rows.TryGetValue(key, out var records) || records.Count == 0)
                {
                    relationships++;
                    unlocated++;
                    continue;
                }

                var visibleSites = 0;
                foreach (var record in records)
                    foreach (var evidence in record.Evidence)
                    {
                        if (evidence.Provenance != Provenance.RuntimeUnknown)
                            continue;
                        if (!_graph.IncludeGenerated && evidence.IsCrossGenerated)
                            continue;

                        visibleSites++;
                        sites++;
                        var subject = scope.Contains(marker.SourceSymbolId) ? "anchor" : "registering_owner";
                        var forms = RegistrationFacts.Forms(evidence.RegistrationJson);
                        if (forms.Count == 0)
                        {
                            counts[(subject, null)] = counts.GetValueOrDefault((subject, null)) + 1;
                            continue;
                        }

                        foreach (var form in forms.Distinct(StringComparer.Ordinal))
                        {
                            var bucket = (subject, (string?)form);
                            counts[bucket] = counts.GetValueOrDefault(bucket) + 1;
                        }
                    }

                if (visibleSites > 0)
                    relationships++;
                else
                {
                    relationships++;
                    unlocated++;
                }
            }
        }

        var breakdown = counts
            .OrderBy(static pair => pair.Key.Subject, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Key.Form == null ? 0 : 1)
            .ThenBy(static pair => pair.Key.Form, StringComparer.Ordinal)
            .Select(static pair => new QueryUnresolvedGroup(pair.Key.Subject, pair.Key.Form, pair.Value))
            .ToList();
        return new QueryUnresolved(sites, relationships, unlocated, unlocated == 0, breakdown);
    }

    private IEnumerable<QueryUnmodeled> BuildReflectionUnmodeled(IReadOnlyList<string> seeds,
        CancellationToken token)
    {
        var edges = _graph.ReadOutgoing(seeds, [nameof(EdgeKind.ReflectionTargetUnknown)], token)
            .Values.SelectMany(rows => rows)
            .Where(edge => edge.Kind == nameof(EdgeKind.ReflectionTargetUnknown))
            .ToList();
        if (edges.Count == 0)
            yield break;

        var relationships = edges
            .Select(static edge => new EdgeSiteSelection.Relationship(
                edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance, edge.SourceDocumentPath))
            .ToList();
        var sitesByTriple = EdgeSiteSelection.Read(_edges, _snapshotId, _graph.IncludeGenerated, relationships);
        var sites = 0;
        var located = true;
        foreach (var edge in edges)
        {
            var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
            if (edge.SourceDocumentPath == null || !sitesByTriple.TryGetValue(key, out var edgeSites) || edgeSites.Count == 0)
            {
                located = false;
                continue;
            }

            sites += edgeSites.Count;
        }

        yield return new QueryUnmodeled(
            nameof(EdgeKind.ReflectionTargetUnknown), "seed", sites, located, null);
    }

    private IEnumerable<QueryUnmodeled> BuildBindingUnmodeled(string anchorId, CancellationToken token)
    {
        if (_bindingIncompleteness == null)
            yield break;
        var records = _bindingIncompleteness.GetBindingIncompleteness(_snapshotId);
        var losses = records
            .Where(static record => BindingIncompletenessReason.UnobservableReasons.Contains(record.Reason))
            .ToList();
        if (losses.Count == 0)
            yield break;

        var projects = _snapshot?.Projects;
        var documents = _graph.RequestCache.GetParts(anchorId, token)
            .Select(static part => part.DocumentPath)
            .Where(static path => !string.IsNullOrEmpty(path))
            .Select(PathNormalizer.ToForwardSlash)
            .Distinct(PathNormalizer.PathComparer)
            .ToList();
        var anchorLosses = BindingObservation.AnchorDocumentLosses(documents, losses, projects);
        var anchorSites = anchorLosses.Sum(static record => record.Count);
        if (anchorSites > 0)
            yield return new QueryUnmodeled(
                "binding_incompleteness",
                "anchor_documents",
                anchorSites,
                true,
                anchorLosses.Select(static record => record.Reason).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());

        if (BoundaryNodeInfo.IsNodeId(anchorId))
            yield break;

        var callerProjects = BindingObservation.CallerProjects(SymbolId.Parse(anchorId), projects, token);
        if (callerProjects == null)
        {
            yield return new QueryUnmodeled(
                "binding_incompleteness",
                "caller_projects",
                0,
                false,
                losses.Select(static record => record.Reason).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
            yield break;
        }

        var callerLosses = losses.Where(record => callerProjects.Contains(record.ProjectName)).ToList();
        var callerSites = callerLosses.Sum(static record => record.Count);
        if (callerSites > 0)
            yield return new QueryUnmodeled(
                "binding_incompleteness",
                "caller_projects",
                callerSites,
                true,
                callerLosses.Select(static record => record.Reason).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
    }

    internal bool IsDispatchAnchor(string symbolId, CancellationToken token)
    {
        var memberId = DispatchMemberOf(symbolId, token);
        if (SymbolId.DocCommentIdOf(memberId) is not [('M' or 'P' or 'E'), ':', ..])
            return false;

        var metadata = _graph.RequestCache.GetMetadata(memberId, token);
        return SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.IsVirtual) ||
               SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.IsAbstract) ||
               SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.IsOverride) ||
               _graph.IsInterfaceMember(memberId, token);
    }

    internal IReadOnlyList<ImpactImplementerJson>? ReadImplementers(string anchorId, CancellationToken token)
    {
        if (!IsDispatchAnchor(anchorId, token))
            return null;

        var memberId = DispatchMemberOf(anchorId, token);
        var visited = new HashSet<string>(StringComparer.Ordinal) { memberId };
        var mappings = new List<EdgeRecord>();
        List<string> level = [memberId];
        while (level.Count > 0)
        {
            var edges = _graph.ReadOutgoing(level, DispatchKind, token);
            var next = new List<string>();
            foreach (var edge in level.SelectMany(owner => edges[owner]))
            {
                if (!visited.Add(edge.TargetSymbolId))
                    continue;
                next.Add(edge.TargetSymbolId);
                mappings.Add(edge);
            }

            level = next;
        }

        var memberSites = ReadImplementingMemberSites(mappings, token);
        return mappings
            .Select(edge => memberSites.TryGetValue(edge.TargetSymbolId, out var site)
                ? new ImpactImplementerJson(edge.TargetSymbolId, edge.Provenance,
                    site.DocumentPath, LineNumbers.ToOneBased(site.StartLine))
                : new ImpactImplementerJson(edge.TargetSymbolId, edge.Provenance,
                    edge.SourceDocumentPath, LineNumbers.ToOneBased(edge.SourceStartLine)))
            .OrderBy(static entry => entry.symbol_id, StringComparer.Ordinal)
            .ToList();
    }

    private Dictionary<string, EdgeSite> ReadImplementingMemberSites(IReadOnlyList<EdgeRecord> mappings, CancellationToken token)
    {
        var sitesByTriple = EdgeSiteSelection.Read(_edges, _snapshotId, _graph.IncludeGenerated,
            mappings.Select(static edge => new EdgeSiteSelection.Relationship(
                edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance, edge.SourceDocumentPath)));
        var ambiguous = sitesByTriple.Where(static entry => entry.Value.Count > 1).ToList();
        var cache = _graph.RequestCache;
        cache.PrepareDeclarationFacts(ambiguous.Select(static entry => entry.Key.Target), token);

        var result = new Dictionary<string, EdgeSite>(StringComparer.Ordinal);
        foreach (var (triple, sites) in ambiguous)
        {
            var declarations = cache.GetLocations(triple.Target, token);
            var memberSite = sites.FirstOrDefault(site => declarations.Any(declaration => Contains(declaration, site)));
            if (memberSite != null)
                result[triple.Target] = memberSite;
        }

        return result;
    }

    private static bool Contains(DeclarationLocation declaration, EdgeSite site)
    {
        var line = LineNumbers.ToOneBased(site.StartLine);
        return PathNormalizer.PathComparer.Equals(declaration.DocumentPath, site.DocumentPath) &&
               line >= declaration.StartLine && line <= declaration.EndLine;
    }

    private string DispatchMemberOf(string symbolId, CancellationToken token) =>
        _graph.GetAccessorInfo(symbolId, token)?.AssociatedId ?? symbolId;

    internal DirectionScan Scan(string anchorId, ImpactDirection direction, SelectionOptions options, CancellationToken token)
    {
        var upstream = direction == ImpactDirection.Upstream;
        var seedIds = new HashSet<string>(StringComparer.Ordinal);
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var events = new List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)>();
        var nodeCapReached = false;
        var seedKinds = new HashSet<string>(options.Relations, StringComparer.Ordinal);
        if (options.IncludePolymorphic)
            seedKinds.UnionWith(BridgeKinds);

        var hooks = new ReachabilityWalk.Hooks(
            Continue: (parent, edge, _) => options.IncludePolymorphic &&
                (BridgeKinds.Contains(edge.Kind) ||
                 (!upstream && seedIds.Contains(parent.SymbolId))),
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

        var walk = new ReachabilityWalk(_graph, anchorId, direction, seedKinds, null,
            upstream ? ReachabilityWalk.Policy.CallerTier : ReachabilityWalk.Policy.Impact, token, hooks);
        walk.Initialize();
        foreach (var seed in walk.Seeds)
        {
            seedIds.Add(seed);
            nodes.Add(seed);
        }

        var excludedSeed = new List<EdgeRecord>();
        var excludedDispatch = new List<EdgeRecord>();
        void CollectExcluded(TraversalGraph graph, List<string> owners, IReadOnlySet<string> kinds)
        {
            foreach (var owner in owners)
                (seedIds.Contains(owner) ? excludedSeed : excludedDispatch).AddRange(
                    graph.GeneratedExcludedEdges(owner, direction, kinds, token)
                        .Where(edge => !seedIds.Contains(TraversalGraph.NeighborOf(edge, direction))));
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
            var levelKinds = !upstream && walk.CompletedDepth > 0
                ? (options.IncludePolymorphic ? BridgeKinds : seedKinds)
                : seedKinds;
            var count = upstream
                ? _edges.CountIncomingEdges(_snapshotId, owners, levelKinds, token)
                : _edges.CountOutgoingEdges(_snapshotId, owners, levelKinds, token);
            var edgeBudget = MaxExaminedEdges - examined;
            if (count > edgeBudget)
            {
                stopReason = QueryStopReasons.EdgeCap;
                pending = count;
                if (edgeBudget > 0)
                {
                    var (levelGraph, edgesRead) = _graph.ReadPartialLevel(owners, direction, levelKinds, edgeBudget, token);
                    walk.AdvanceFinalLevel(levelGraph);
                    CollectExcluded(levelGraph, owners, levelKinds);
                    examined += edgesRead;
                    pending -= edgesRead;
                }
                break;
            }

            walk.AdvanceTo(walk.CompletedDepth + 1);
            CollectExcluded(_graph, owners, levelKinds);
            if (nodeCapReached)
            {
                stopReason = QueryStopReasons.NodeCap;
                pending = count;
                break;
            }

            examined += count;
        }

        var rows = upstream ? IncomingRows(events, seedIds, options, token) : OutgoingRows(events, seedIds, options, token);
        return new DirectionScan(
            upstream ? QueryDirections.Incoming : QueryDirections.Outgoing,
            rows, stopReason, examined, pending, nodes.Count,
            new GeneratedExclusions(excludedSeed, excludedDispatch, stopReason == null));
    }

    private Dictionary<(string Source, string Target, string Kind), string> RouteClasses(
        List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)> events,
        CancellationToken token)
    {
        var result = new Dictionary<(string Source, string Target, string Kind), string>();
        var bridges = events.Select(static item => item.Edge)
            .Where(static edge => BridgeKinds.Contains(edge.Kind))
            .ToList();
        if (bridges.Count == 0)
            return result;

        var mappingSources = bridges
            .Where(static edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))
            .Select(static edge => edge.SourceSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (mappingSources.Count > 0)
        {
            _graph.PrepareDeclaringTypes(mappingSources, token);
            var owners = mappingSources
                .SelectMany(source => _graph.GetDeclaringTypeIds(source, token))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (owners.Count > 0)
                _graph.PrefetchSymbols(owners, token);
        }

        foreach (var edge in bridges)
        {
            var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
            if (!result.ContainsKey(key))
                result[key] = ClassifyBridge(edge, token);
        }

        return result;
    }

    private string ClassifyBridge(EdgeRecord edge, CancellationToken token)
    {
        if (edge.Kind is nameof(EdgeKind.Handles) or nameof(EdgeKind.RoutesTo))
            return QueryRoutes.ViaFramework;
        if (edge.Kind == nameof(EdgeKind.MayDispatchTo))
            return _graph.IsInterfaceMember(edge.SourceSymbolId, token)
                ? QueryRoutes.ViaContract
                : QueryRoutes.ViaOverride;
        return QueryRoutes.Direct;
    }

    private static string RouteOf(EdgeRecord edge, Dictionary<(string Source, string Target, string Kind), string> routes)
    {
        if (!BridgeKinds.Contains(edge.Kind))
            return QueryRoutes.Direct;
        return routes.TryGetValue((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), out var route)
            ? route
            : QueryRoutes.Direct;
    }

    private List<Row> IncomingRows(
        List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)> events,
        HashSet<string> seedIds, SelectionOptions options, CancellationToken token)
    {
        var routeClasses = RouteClasses(events, token);
        var bridgeRoutesByState = new Dictionary<ReachabilityWalk.State, HashSet<string>>();
        foreach (var (_, edge, result) in events)
        {
            if (!BridgeKinds.Contains(edge.Kind))
                continue;
            if (!bridgeRoutesByState.TryGetValue(result, out var routes))
                bridgeRoutesByState[result] = routes = new HashSet<string>(StringComparer.Ordinal);
            routes.Add(RouteOf(edge, routeClasses));
        }

        var rows = new Dictionary<(string Relation, string Far, string Source, string Target),
            (EdgeRecord Edge, HashSet<string> Routes)>();
        foreach (var (parent, edge, _) in events)
        {
            if (!options.Relations.Contains(edge.Kind) ||
                !(seedIds.Contains(parent.SymbolId) || bridgeRoutesByState.ContainsKey(parent)) ||
                seedIds.Contains(edge.SourceSymbolId))
                continue;
            string route;
            if (BridgeKinds.Contains(edge.Kind))
                route = RouteOf(edge, routeClasses);
            else if (bridgeRoutesByState.TryGetValue(parent, out var parentRoutes))
                route = QueryRoutes.Choose(parentRoutes);
            else
                route = QueryRoutes.Direct;

            var key = (edge.Kind, edge.SourceSymbolId, edge.SourceSymbolId, edge.TargetSymbolId);
            if (!rows.TryGetValue(key, out var entry))
                rows[key] = entry = (edge, new HashSet<string>(StringComparer.Ordinal));
            entry.Routes.Add(route);
        }

        return Ordered(rows.Values.Select(static entry =>
            new Row(QueryDirections.Incoming, QueryRoutes.Choose(entry.Routes), entry.Edge.Kind,
                entry.Edge.SourceSymbolId, entry.Edge)));
    }

    private List<Row> OutgoingRows(
        List<(ReachabilityWalk.State Parent, EdgeRecord Edge, ReachabilityWalk.State Result)> events,
        HashSet<string> seedIds, SelectionOptions options, CancellationToken token)
    {
        var routeClasses = RouteClasses(events, token);
        var rows = new Dictionary<(string Relation, string Far, string Source, string Target),
            (EdgeRecord Edge, string Far, HashSet<string> Routes)>();
        var originsByState = new Dictionary<ReachabilityWalk.State, List<(EdgeRecord Relationship, string Route)>>();
        var bridgeEvents = new Dictionary<ReachabilityWalk.State, List<(EdgeRecord Edge, ReachabilityWalk.State Result)>>();
        var queue = new Queue<(ReachabilityWalk.State State, EdgeRecord Relationship, string Route)>();
        var queued = new HashSet<(ReachabilityWalk.State State, string Source, string Target, string Kind, string Route)>();

        void Emit(EdgeRecord relationship, string far, string route)
        {
            if (seedIds.Contains(far))
                return;
            var key = (relationship.Kind, far, relationship.SourceSymbolId, relationship.TargetSymbolId);
            if (!rows.TryGetValue(key, out var entry))
                rows[key] = entry = (relationship, far, new HashSet<string>(StringComparer.Ordinal));
            entry.Routes.Add(route);
        }

        void AddOrigin(ReachabilityWalk.State state, EdgeRecord relationship, string route)
        {
            var key = (state, relationship.SourceSymbolId, relationship.TargetSymbolId, relationship.Kind, route);
            if (!queued.Add(key))
                return;
            if (!originsByState.TryGetValue(state, out var origins))
                originsByState[state] = origins = [];
            origins.Add((relationship, route));
            queue.Enqueue((state, relationship, route));
        }

        foreach (var (parent, edge, result) in events)
        {
            if (seedIds.Contains(parent.SymbolId))
            {
                if (options.Relations.Contains(edge.Kind))
                {
                    var initialRoute = RouteOf(edge, routeClasses);
                    Emit(edge, edge.TargetSymbolId, initialRoute);
                    AddOrigin(result, edge, initialRoute);
                }
            }
            if (BridgeKinds.Contains(edge.Kind))
            {
                if (!bridgeEvents.TryGetValue(parent, out var list))
                    bridgeEvents[parent] = list = [];
                list.Add((edge, result));
            }
        }

        if (seedIds.Count > 1 && bridgeEvents.Count > 0)
        {
            foreach (var edge in _graph.ReadOutgoing(seedIds, options.Relations, token).Values.SelectMany(static edges => edges))
            {
                if (edge.TargetSymbolId == edge.SourceSymbolId || !seedIds.Contains(edge.TargetSymbolId))
                    continue;
                var route = BridgeKinds.Contains(edge.Kind) ? ClassifyBridge(edge, token) : QueryRoutes.Direct;
                AddOrigin(new ReachabilityWalk.State(edge.TargetSymbolId), edge, route);
            }
        }

        while (queue.Count > 0)
        {
            var (state, relationship, route) = queue.Dequeue();
            if (!bridgeEvents.TryGetValue(state, out var next))
                continue;
            foreach (var (bridgeEdge, result) in next)
            {
                var nextRoute = route == QueryRoutes.Direct
                    ? RouteOf(bridgeEdge, routeClasses)
                    : route;
                Emit(relationship, result.SymbolId, nextRoute);
                AddOrigin(result, relationship, nextRoute);
            }
        }

        return Ordered(rows.Values.Select(static entry =>
            new Row(QueryDirections.Outgoing, QueryRoutes.Choose(entry.Routes), entry.Edge.Kind,
                entry.Far, entry.Edge)));
    }

    private static List<Row> Ordered(IEnumerable<Row> rows) => rows
        .OrderBy(static row => row.Direction, StringComparer.Ordinal)
        .ThenBy(static row => row.Route, StringComparer.Ordinal)
        .ThenBy(static row => row.Relation, StringComparer.Ordinal)
        .ThenBy(static row => row.FarSymbolId, StringComparer.Ordinal)
        .ThenBy(static row => row.Relationship.SourceSymbolId, StringComparer.Ordinal)
        .ThenBy(static row => row.Relationship.TargetSymbolId, StringComparer.Ordinal)
        .ToList();

    internal SelectionResult Select(string anchorId, IReadOnlyList<ImpactDirection> directions,
        IReadOnlySet<string> relations, bool includeDirect, bool includePolymorphic,
        QueryNodeFilter filter, IReadOnlyList<string>? groupBy, CancellationToken token)
    {
        var options = new SelectionOptions(relations, includeDirect, includePolymorphic);
        var scans = directions.Select(direction => Scan(anchorId, direction, options, token)).ToList();
        var observed = scans.SelectMany(static scan => scan.Rows).ToList();
        var farIds = observed.Select(static row => row.FarSymbolId).Distinct(StringComparer.Ordinal).ToList();
        _graph.PrefetchSymbols(farIds, token);

        var relationships = observed
            .Select(static row => row.Relationship)
            .DistinctBy(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))
            .Select(static edge => new EdgeSiteSelection.Relationship(
                edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance, edge.SourceDocumentPath))
            .ToList();
        var sitesByTriple = EdgeSiteSelection.Read(_edges, _snapshotId, _graph.IncludeGenerated, relationships);
        if (filter.Scope is { } batchScope)
        {
            var unmatchedFarIds = observed
                .Where(row => !SitesMatchScope(row, sitesByTriple, batchScope))
                .Select(static row => row.FarSymbolId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            _graph.RequestCache.PrepareParts(unmatchedFarIds, token);
        }

        bool DispatchPasses(Row row) => row.Route == QueryRoutes.Direct ? options.IncludeDirect : options.IncludePolymorphic;

        bool NodePasses(Row row)
        {
            var key = SymbolKey(row.FarSymbolId);
            if (filter.Projects is { } projects &&
                (key.AssemblyName == null || !projects.Contains(key.AssemblyName)))
                return false;
            if (filter.ExcludeTests && key.AssemblyName != null && _projectFacts != null &&
                _projectFacts.IsTestProject(key.AssemblyName))
                return false;
            if (filter.NameContains is { } nameContains)
            {
                var info = _graph.RequestCache.GetSymbolInfo(row.FarSymbolId, token);
                var simpleName = SymbolSearchNames.SimpleName(
                    SymbolId.DocCommentIdOf(row.FarSymbolId),
                    info?.FullyQualifiedName ?? row.FarSymbolId);
                if (!simpleName.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            if (filter.Scope is { } scope)
            {
                if (!SitesMatchScope(row, sitesByTriple, scope) &&
                    !_graph.RequestCache.GetParts(row.FarSymbolId, token)
                        .Any(part => PathMatchesScope(part.DocumentPath, scope)))
                    return false;
            }
            return true;
        }

        var matched = new List<Row>();
        var excluded = new List<Row>();
        foreach (var row in observed)
        {
            if (DispatchPasses(row) && NodePasses(row))
                matched.Add(row);
            else
                excluded.Add(row);
        }

        var orderedMatched = Ordered(matched);
        var scanExact = scans.All(static scan => scan.Exact);
        var stop = scans.Select(static scan => scan.StopReason)
            .FirstOrDefault(static reason => reason == QueryStopReasons.EdgeCap)
            ?? scans.Select(static scan => scan.StopReason).FirstOrDefault(static reason => reason != null);
        var scan = new QueryScan(
            stop,
            scans.Sum(static scan => scan.ExaminedEdges),
            scans.Sum(static scan => scan.PendingEdges),
            scans.Sum(static scan => scan.Nodes));

        bool IsUnlocated(EdgeRecord edge)
        {
            if (edge.SourceDocumentPath == null)
                return true;
            return !sitesByTriple.TryGetValue((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), out var sites) ||
                   sites.Count == 0;
        }

        var matchedSymbolIds = orderedMatched.Select(static row => row.FarSymbolId).ToHashSet(StringComparer.Ordinal);
        var matchedSymbols = matchedSymbolIds.Count;
        var excludedSymbols = excluded.Select(static row => row.FarSymbolId)
            .Distinct(StringComparer.Ordinal)
            .Count(id => !matchedSymbolIds.Contains(id));

        int DistinctRelationshipCount(IReadOnlyList<Row> rows) => rows
            .Select(static row => (row.Relationship.SourceSymbolId, row.Relationship.TargetSymbolId, row.Relationship.Kind))
            .Distinct()
            .Count();

        var matchedRelationshipTriples = orderedMatched
            .Select(static row => (row.Relationship.SourceSymbolId, row.Relationship.TargetSymbolId, row.Relationship.Kind))
            .ToHashSet();
        var matchedRelationships = matchedRelationshipTriples.Count;
        var excludedRelationships = excluded
            .Select(static row => (row.Relationship.SourceSymbolId, row.Relationship.TargetSymbolId, row.Relationship.Kind))
            .Distinct()
            .Count(triple => !matchedRelationshipTriples.Contains(triple));

        HashSet<(string Document, int StartLine, int StartColumn, int EndLine, int EndColumn)> SiteSet(
            IReadOnlyList<Row> rows)
        {
            var seen = new HashSet<(string Document, int StartLine, int StartColumn, int EndLine, int EndColumn)>();
            foreach (var row in rows)
            {
                var triple = (row.Relationship.SourceSymbolId, row.Relationship.TargetSymbolId, row.Relationship.Kind);
                if (!sitesByTriple.TryGetValue(triple, out var sites))
                    continue;
                foreach (var site in sites)
                    seen.Add((site.DocumentPath, site.StartLine, site.StartColumn, site.EndLine, site.EndColumn));
            }
            return seen;
        }

        var matchedSiteSet = SiteSet(orderedMatched);
        var matchedSites = matchedSiteSet.Count;
        var excludedSites = SiteSet(excluded).Count(site => !matchedSiteSet.Contains(site));
        var matchedUnlocated = orderedMatched.Any(row => IsUnlocated(row.Relationship));

        QueryRowSite RowSite(EdgeSite site) => new(
            site.DocumentPath,
            LineNumbers.ToOneBased(site.StartLine),
            site.StartColumn,
            LineNumbers.ToOneBased(site.EndLine),
            site.EndColumn);
        var sitesByRelationship = sitesByTriple.ToDictionary(
            static pair => pair.Key,
            pair => (IReadOnlyList<QueryRowSite>)pair.Value.Select(RowSite).ToList());

        var responseRows = orderedMatched.Select(row =>
        {
            var relationship = row.Relationship;
            var triple = (relationship.SourceSymbolId, relationship.TargetSymbolId, relationship.Kind);
            var unlocated = IsUnlocated(relationship);
            var sites = !unlocated && sitesByTriple.TryGetValue(triple, out var storedSites)
                ? storedSites
                : Array.Empty<EdgeSite>();
            var info = _graph.RequestCache.GetSymbolInfo(row.FarSymbolId, token);
            var metadata = _graph.RequestCache.GetMetadata(row.FarSymbolId, token);
            var key = SymbolKey(row.FarSymbolId);
            var symbol = new QueryRowSymbol(
                row.FarSymbolId,
                info?.FullyQualifiedName,
                info?.Kind.ToString(),
                key.AssemblyName,
                SymbolMetadata.GetString(metadata, SymbolMetadataKeys.Signature));
            var listedSites = sites.Take(ImpactHop.MaxSitesPerHop)
                .Select(RowSite)
                .ToList();
            return new QueryRow(
                row.Direction,
                row.Route,
                row.Relation,
                relationship.Provenance,
                symbol,
                relationship.SourceSymbolId,
                relationship.TargetSymbolId,
                sites.Count,
                unlocated,
                listedSites,
                []);
        }).ToList();

        IReadOnlyList<QueryGroup>? groups = null;
        if (groupBy is { Count: > 0 })
        {
            var exactByDirection = scans.ToDictionary(static scan => scan.Direction, static scan => scan.Exact,
                StringComparer.Ordinal);
            var grouped = new Dictionary<string[], List<Row>>(KeySequenceComparer.Ordinal);
            foreach (var row in orderedMatched)
            {
                var key = QueryGroupKeys.Key(row.Direction, SymbolKey(row.FarSymbolId).AssemblyName,
                    row.Relation, row.Route, groupBy);
                if (!grouped.TryGetValue(key, out var list))
                    grouped[key] = list = [];
                list.Add(row);
            }

            groups = grouped
                .OrderBy(static pair => pair.Key, KeySequenceComparer.Ordinal)
                .Select(pair =>
                {
                    var first = pair.Value[0];
                    var siteSet = new HashSet<(string Document, int StartLine, int StartColumn, int EndLine, int EndColumn)>();
                    var unlocated = false;
                    foreach (var row in pair.Value)
                    {
                        var relationship = row.Relationship;
                        if (IsUnlocated(relationship))
                        {
                            unlocated = true;
                            continue;
                        }
                        var triple = (relationship.SourceSymbolId, relationship.TargetSymbolId, relationship.Kind);
                        foreach (var site in sitesByTriple[triple])
                            siteSet.Add((site.DocumentPath, site.StartLine, site.StartColumn, site.EndLine, site.EndColumn));
                    }
                    var exact = exactByDirection.TryGetValue(first.Direction, out var directionExact)
                        ? directionExact
                        : scanExact;
                    return new QueryGroup(
                        first.Direction,
                        groupBy.Contains(QueryGroupKeys.Project, StringComparer.Ordinal)
                            ? SymbolKey(first.FarSymbolId).AssemblyName
                            : null,
                        groupBy.Contains(QueryGroupKeys.Relation, StringComparer.Ordinal) ? first.Relation : null,
                        groupBy.Contains(QueryGroupKeys.DispatchRoute, StringComparer.Ordinal) ? first.Route : null,
                        pair.Value.Select(static row => row.FarSymbolId).Distinct(StringComparer.Ordinal).Count(),
                        DistinctRelationshipCount(pair.Value),
                        siteSet.Count,
                        exact,
                        exact && !unlocated,
                        []);
                })
                .ToList();
        }

        return new SelectionResult(
            responseRows,
            groups,
            matchedSymbols,
            excludedSymbols,
            matchedRelationships,
            excludedRelationships,
            matchedSites,
            excludedSites,
            sitesByRelationship,
            scanExact,
            scanExact && !matchedUnlocated,
            scan,
            GeneratedExclusions.Combine(scans));
    }

    private static bool SitesMatchScope(Row row, Dictionary<(string Source, string Target, string Kind), IReadOnlyList<EdgeSite>> sitesByTriple, string scope)
    {
        var triple = (row.Relationship.SourceSymbolId, row.Relationship.TargetSymbolId, row.Relationship.Kind);
        return sitesByTriple.TryGetValue(triple, out var rowSites) &&
               rowSites.Any(site => PathMatchesScope(site.DocumentPath, scope));
    }

    private static (string? AssemblyName, string DocCommentId) SymbolKey(string symbolId)
    {
        var docCommentId = SymbolId.DocCommentIdOf(symbolId);
        if (docCommentId.Length == symbolId.Length)
            return (null, docCommentId);
        return (MetadataReferenceIdentity.SimpleName(symbolId[(docCommentId.Length + 1)..]), docCommentId);
    }
}
