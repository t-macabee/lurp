namespace Lurp.Workspace;

/// <summary>
///     Reachability traversal over the edge graph: reports each reached symbol
///     with its depth, a deterministic witness path and its shortest-path
///     count. It never enumerates one entry per path, so memory stays
///     O(symbols + edges examined) instead of growing exponentially with
///     <c>maxDepth</c>.
/// </summary>
public sealed class ImpactReachability
{
    private readonly TraversalGraph _graph;
    private readonly string _snapshotId;
    private readonly IEdgeStore _store;

    public ImpactReachability(IEdgeStore store, string snapshotId) : this(store, snapshotId, store as IDeclarationStore, true)
    {
    }

    public ImpactReachability(IEdgeStore store, string snapshotId, IDeclarationStore? declarations)
        : this(store, snapshotId, declarations, true)
    {
    }

    internal ImpactReachability(IEdgeStore store, string snapshotId, IDeclarationStore? declarations, bool includeGenerated)
        : this(new TraversalGraph(store, declarations, snapshotId, includeGenerated), store, snapshotId)
    {
    }

    internal ImpactReachability(TraversalGraph graph, IEdgeStore store, string snapshotId)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _snapshotId = snapshotId ?? throw new ArgumentNullException(nameof(snapshotId));
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
    }

    internal static readonly IReadOnlySet<string> DefaultTraversalKinds = Enum.GetNames<EdgeKind>()
        .Where(name => name is not nameof(EdgeKind.Declares) and not nameof(EdgeKind.Contains) and not nameof(EdgeKind.TestedBy))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    ///     Computes the reached-symbol set with a level-by-level BFS. The anchor
    ///     sits at depth 0 and is not part of the result.
    ///     <para>
    ///     Shortest-path counts count shortest symbol routes: parallel edges
    ///     between the same symbol pair (for example <c>Calls</c> and
    ///     <c>StaticallyCalls</c> on one static call site) count once. The
    ///     sum saturates at <see cref="long.MaxValue" /> instead of overflowing.
    ///     </para>
    /// </summary>
    public ImpactReachabilityResult Trace(string symbolId, ImpactDirection direction, int maxDepth,
        IReadOnlySet<string>? allowedEdgeKinds = null, HashSet<string>? allowedProvenance = null,
        bool includeSource = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(symbolId))
            throw new ArgumentException("Symbol id is required.", nameof(symbolId));

        cancellationToken.ThrowIfCancellationRequested();
        var walk = new ReachabilityWalk(_graph, symbolId, direction, allowedEdgeKinds, allowedProvenance,
            ReachabilityWalk.Policy.Impact, cancellationToken);
        walk.AdvanceTo(maxDepth);
        if (maxDepth > 0 && walk.CompletedDepth == maxDepth && walk.LastLevel.Count > 0)
            walk.PrepareLastLevel();

        var symbols = new List<ImpactReachedSymbol>();
        var witnesses = new Dictionary<string, ReachabilityWalk.State>(StringComparer.Ordinal);
        var seedIds = walk.Seeds.ToHashSet(StringComparer.Ordinal);
        var orderedStates = walk.DepthByState.Keys
            .Where(state => !seedIds.Contains(state.SymbolId))
            .OrderBy(state => walk.DepthByState[state])
            .ThenBy(state => state, ReachabilityWalk.StateOrder)
            .ToList();
        foreach (var group in orderedStates.GroupBy(state => state.SymbolId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var visit = group.First();
            var shortest = walk.DepthByState[visit];
            var shortestStates = group.TakeWhile(candidate => walk.DepthByState[candidate] == shortest).ToList();
            var count = shortestStates.Aggregate(0L, (total, candidate) =>
                ReachabilityWalk.SaturatingAdd(total, walk.PathCounts[candidate]));
            var isFrontier = shortest == maxDepth &&
                             shortestStates.Any(candidate => HasLegalEdgeOffWitnessPath(candidate, walk));
            symbols.Add(new ImpactReachedSymbol(visit.SymbolId, shortest, count, isFrontier,
                BuildHop(walk.Witnesses[visit].Edge, includeSource)));
            witnesses.Add(visit.SymbolId, visit);
        }

        return new ImpactReachabilityResult(symbolId, symbols,
            new HashSet<string>(walk.Seeds, StringComparer.Ordinal), witnesses,
            new Dictionary<ReachabilityWalk.State, ReachabilityWalk.Witness>(walk.Witnesses), includeSource);
    }

    private static bool HasLegalEdgeOffWitnessPath(ReachabilityWalk.State visit, ReachabilityWalk walk)
    {
        var witnessSymbols = new HashSet<string>(StringComparer.Ordinal) { visit.SymbolId };
        var current = visit;
        while (walk.Witnesses.TryGetValue(current, out var witness))
        {
            current = witness.Parent;
            witnessSymbols.Add(current.SymbolId);
        }

        return walk.HasLegalContinuation(visit, witnessSymbols);
    }

    internal static ImpactHop BuildHop(EdgeRecord edge, bool includeSource)
    {
        return new ImpactHop(edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance,
            includeSource ? edge.SourceDocumentPath : null,
            includeSource ? LineNumbers.ToOneBased(edge.SourceStartLine) : null,
            includeSource ? edge.SourceStartColumn : null,
            includeSource ? LineNumbers.ToOneBased(edge.SourceEndLine) : null,
            includeSource ? edge.SourceEndColumn : null);
    }

    /// <summary>
    ///     Loads the ordered sites from <c>edge_sites</c> for every located hop in one
    ///     query and sets <see cref="ImpactHop.SiteCount" /> and <see cref="ImpactHop.Sites" />
    ///     (capped at <see cref="ImpactHop.MaxSitesPerHop" />, 1-based lines, D155.7).
    /// </summary>
    public void PopulateSites(IEnumerable<ImpactHop> hops)
    {
        var hopList = hops as IReadOnlyList<ImpactHop> ?? [.. hops];
        var triples = new HashSet<(string Source, string Target, string Kind)>();
        foreach (var hop in hopList)
            if (hop.SourceDocument != null)
                triples.Add((hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind));

        if (triples.Count == 0)
            return;

        if (!_graph.IncludeGenerated)
        {
            PopulateVisibleSites(hopList);
            return;
        }

        var sitesByTriple = _store.GetEdgeSites(_snapshotId, triples);
        foreach (var hop in hopList)
        {
            if (hop.SourceDocument == null)
                continue;

            if (!sitesByTriple.TryGetValue((hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind), out var sites) || sites.Count == 0)
                continue;

            hop.SiteCount = sites.Count;
            hop.Sites = sites
                .Take(ImpactHop.MaxSitesPerHop)
                .Select(static s => new ImpactHopSite(
                    s.DocumentPath,
                    LineNumbers.ToOneBased(s.StartLine),
                    s.StartColumn,
                    LineNumbers.ToOneBased(s.EndLine),
                    s.EndColumn))
                .ToList();
        }
    }

    private void PopulateVisibleSites(IReadOnlyList<ImpactHop> hopList)
    {
        var records = new List<EdgeRecord>();
        foreach (var hop in hopList)
        {
            if (hop.SourceDocument == null)
                continue;
            records.Add(new EdgeRecord
            {
                SourceSymbolId = hop.SourceSymbolId,
                TargetSymbolId = hop.TargetSymbolId,
                Kind = hop.EdgeKind,
                Provenance = hop.Provenance,
                SnapshotId = _snapshotId,
                ExtractorVersion = string.Empty,
                SourceDocumentPath = hop.SourceDocument
            });
        }

        if (records.Count == 0)
            return;

        var byTriple = _store.GetEdgesAtSites(_snapshotId, records, includeGenerated: false);
        foreach (var hop in hopList)
        {
            if (hop.SourceDocument == null)
                continue;

            var key = (hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind);
            if (!byTriple.TryGetValue(key, out var siteRecords) || siteRecords.Count == 0)
                continue;

            var selected = EdgeMerge.CollapseBatch(siteRecords)[0];
            hop.SiteCount = selected.Sites.Count;
            hop.Sites = selected.Sites
                .Take(ImpactHop.MaxSitesPerHop)
                .Select(static s => new ImpactHopSite(
                    s.DocumentPath,
                    LineNumbers.ToOneBased(s.StartLine),
                    s.StartColumn,
                    LineNumbers.ToOneBased(s.EndLine),
                    s.EndColumn))
                .ToList();
        }
    }
}

public sealed class ImpactReachedSymbol
{
    public ImpactReachedSymbol(string symbolId, int depth, long shortestPathCount, bool isFrontier, ImpactHop parentHop)
    {
        SymbolId = symbolId ?? throw new ArgumentNullException(nameof(symbolId));
        Depth = depth;
        ShortestPathCount = shortestPathCount;
        IsFrontier = isFrontier;
        ParentHop = parentHop ?? throw new ArgumentNullException(nameof(parentHop));
    }

    public string SymbolId { get; }

    public int Depth { get; }

    /// <summary>
    ///     Number of shortest-length symbol routes from the anchor to this symbol.
    ///     Parallel edges between two symbols count once. Saturates at
    ///     <see cref="long.MaxValue" />.
    /// </summary>
    public long ShortestPathCount { get; }

    /// <summary>
    ///     True when this symbol sits at the depth bound and has at least one
    ///     filtered edge to a symbol outside its own witness path.
    /// </summary>
    public bool IsFrontier { get; }

    public ImpactHop ParentHop { get; }
}

public sealed class ImpactReachabilityResult
{
    private readonly IReadOnlySet<string> _seeds;
    private readonly IReadOnlyDictionary<string, ReachabilityWalk.State> _witnesses;
    private readonly IReadOnlyDictionary<ReachabilityWalk.State, ReachabilityWalk.Witness> _parents;
    private readonly bool _includeSource;

    internal ImpactReachabilityResult(string anchorSymbolId, IReadOnlyList<ImpactReachedSymbol> symbols,
        IReadOnlySet<string> seeds, IReadOnlyDictionary<string, ReachabilityWalk.State> witnesses,
        IReadOnlyDictionary<ReachabilityWalk.State, ReachabilityWalk.Witness> parents, bool includeSource)
    {
        AnchorSymbolId = anchorSymbolId ?? throw new ArgumentNullException(nameof(anchorSymbolId));
        Symbols = symbols ?? throw new ArgumentNullException(nameof(symbols));
        _seeds = seeds;
        _witnesses = witnesses;
        _parents = parents;
        _includeSource = includeSource;
    }

    public string AnchorSymbolId { get; }

    /// <summary>Reached symbols (anchor excluded), sorted by depth, then symbol ID (ordinal).</summary>
    public IReadOnlyList<ImpactReachedSymbol> Symbols { get; }

    /// <summary>
    ///     The witness path from a depth-zero starting point to <paramref name="symbolId" />,
    ///     in traversal order (first hop first). Empty for the starting points and
    ///     for symbols that were not reached.
    /// </summary>
    public List<ImpactHop> WitnessPath(string symbolId)
    {
        ArgumentNullException.ThrowIfNull(symbolId);

        var hops = new List<ImpactHop>();
        foreach (var edge in WitnessEdges(symbolId))
            hops.Add(ImpactReachability.BuildHop(edge, _includeSource));
        hops.Reverse();
        return hops;
    }

    internal IEnumerable<EdgeRecord> WitnessEdges(string symbolId)
    {
        if (!_witnesses.TryGetValue(symbolId, out var current))
            yield break;

        var access = MemberAccess.None;
        (EdgeRecord Edge, MemberAccess ParentAccess)? support = null;
        while (!_seeds.Contains(current.SymbolId))
        {
            var witness = _parents[current];
            var (edge, parentAccess) = support ?? witness.HopFor(access);
            yield return edge;
            access = parentAccess;
            support = witness.Support;
            current = witness.Parent;
        }
    }

    /// <summary>
    ///     One <see cref="ImpactPath" /> per reached symbol that is not the parent
    ///     of another reached symbol: the leaves of the witness tree, so no
    ///     emitted path is a prefix of another. A leaf at the depth bound whose
    ///     filtered edges leave its witness path carries
    ///     <c>truncated = true</c> and <c>truncation_reason = "max depth reached"</c>.
    /// </summary>
    public IReadOnlyList<ImpactPath> WitnessLeafPaths()
    {
        var parents = new HashSet<ReachabilityWalk.State>();
        foreach (var visit in _witnesses.Values)
        {
            var current = visit;
            while (_parents.TryGetValue(current, out var witness) && parents.Add(witness.Parent))
                current = witness.Parent;
        }

        var leaves = new List<ImpactPath>();
        foreach (var symbol in Symbols)
        {
            if (parents.Contains(_witnesses[symbol.SymbolId]))
                continue;

            leaves.Add(new ImpactPath(WitnessPath(symbol.SymbolId),
                symbol.IsFrontier,
                symbol.IsFrontier ? "max depth reached" : null));
        }

        return leaves
            .OrderBy(path => path.TotalSteps)
            .ThenBy(PathKey, StringComparer.Ordinal)
            .ToList();
    }

    private static string PathKey(ImpactPath path)
    {
        if (path.Hops.Count == 0)
            return string.Empty;

        var first = path.Hops[0];
        var chain = string.Join('>', path.Hops.Select(static hop => $"{hop.SourceSymbolId}-{hop.EdgeKind}->{hop.TargetSymbolId}"));
        return $"{first.SourceSymbolId}\u0001{first.TargetSymbolId}\u0001{first.EdgeKind}\u0001{path.TotalSteps:D4}\u0001{chain}";
    }
}
