namespace Lurp.Workspace;

internal sealed class ContextUpstreamProjection
{
    internal static readonly IReadOnlySet<string> TierKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(EdgeKind.Calls),
        nameof(EdgeKind.Constructs),
        nameof(EdgeKind.MethodGroupRef),
        nameof(EdgeKind.Reads),
        nameof(EdgeKind.Writes),
        nameof(EdgeKind.MayDispatchTo),
        nameof(EdgeKind.Handles),
        nameof(EdgeKind.RoutesTo)
    };

    private readonly ContextTierContext _context;
    private readonly ReachabilityWalk _walk;
    private readonly List<(string SymbolId, int Depth, ReachabilityWalk.Witness Witness)> _callers = [];
    private bool _advanced;

    internal ContextUpstreamProjection(ContextTierContext context)
    {
        _context = context;
        _walk = new ReachabilityWalk(context.TraversalGraph, context.SymbolId.Value, ImpactDirection.Upstream,
            TierKinds, null, ReachabilityWalk.Policy.CallerTier, context.CancellationToken);
    }

    internal ReachabilityWalk Walk => _walk;

    internal IReadOnlyDictionary<string, int> Coverage
    {
        get
        {
            EnsureAdvanced();
            return _walk.Coverage;
        }
    }

    internal IReadOnlyList<string> Seeds
    {
        get
        {
            EnsureAdvanced();
            return _walk.Seeds;
        }
    }

    internal List<CapsuleItem> BuildCallers(int minDepth, int maxDepth)
    {
        EnsureAdvanced();
        var items = new List<CapsuleItem>();
        foreach (var (id, depth, witness) in _callers)
        {
            _context.ThrowIfCancellationRequested();
            if (depth > maxDepth)
                break;
            if (depth < minDepth)
                continue;

            var edge = witness.Edge;
            var provenance = edge.Provenance;
            string reason;
            string? relationship = null;
            bool? direct = null;
            if (witness.Dispatch is { } dispatch)
            {
                provenance = witness.HasFrameworkEdge ? Provenance.FrameworkDerived : Provenance.Possible;
                reason = $"This dependency uses a {edge.Kind} edge ({edge.Provenance}). "
                         + $"The route to the anchor includes a MayDispatchTo edge ({dispatch.Provenance}). The runtime target can vary.";
                relationship = CapsuleRelationship.IndirectDispatchCandidate;
                direct = false;
            }
            else if (IsFrameworkEntry(edge))
            {
                reason = "Framework route or handler entry point that reaches the anchor.";
            }
            else if (depth == 1)
            {
                reason = $"Direct upstream dependency through a {edge.Kind} edge.";
                relationship = CapsuleRelationship.DirectCaller;
                direct = true;
            }
            else
            {
                reason = "Bounded upstream dependency within the requested hop limit.";
            }

            if (_context.BuildCapsuleItem(id, edge.Kind, provenance, reason, relationship, direct) is { } item)
                items.Add(item);
        }

        return items;
    }

    internal List<CapsuleItem> BuildTests()
    {
        EnsureAdvanced();
        var covered = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, depth) in _walk.Coverage)
        {
            _context.ThrowIfCancellationRequested();
            foreach (var candidate in TestSymbolDiscovery.ExpandProductionSymbolIds(id))
                if (!covered.TryGetValue(candidate, out var prior) || depth < prior)
                    covered[candidate] = depth;
        }

        var witnesses = new List<(string TargetId, int Depth, EdgeRecord Edge)>();
        foreach (var (id, depth) in covered)
        {
            _context.ThrowIfCancellationRequested();
            foreach (var edge in _context.TraversalGraph.GetOutgoingEdges(id, _context.CancellationToken)
                         .Where(edge => edge.Kind == nameof(EdgeKind.TestedBy)))
                witnesses.Add((edge.TargetSymbolId, depth, edge));
        }

        var tests = new Dictionary<string, (int Depth, EdgeRecord Edge)>(StringComparer.Ordinal);
        foreach (var witness in witnesses
                     .OrderBy(item => item.Depth)
                     .ThenByDescending(item => EdgeMerge.ProvenanceRank(item.Edge.Provenance))
                     .ThenBy(item => item.Edge.SourceSymbolId, StringComparer.Ordinal)
                     .ThenBy(item => item.TargetId, StringComparer.Ordinal))
            tests.TryAdd(witness.TargetId, (witness.Depth, witness.Edge));

        var items = new List<CapsuleItem>();
        foreach (var (id, evidence) in tests.OrderBy(pair => pair.Value.Depth).ThenBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var edge = evidence.Edge;
            if (_context.BuildCapsuleItem(id, edge.Kind, edge.Provenance,
                    "Persisted TestedBy evidence connects this test to the change scope.") is { } item)
                items.Add(item);
        }

        return items;
    }

    private void EnsureAdvanced()
    {
        if (_advanced)
            return;

        _walk.AdvanceTo(_context.MaxHops);
        _advanced = true;
        ComputeCallers();
    }

    private void ComputeCallers()
    {
        if (_walk.CompletedDepth == 0)
            return;

        var excluded = CallerExclusions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var depth = 1; depth <= _walk.CompletedDepth; depth++)
        {
            _context.ThrowIfCancellationRequested();
            var bySymbol = _walk.DepthByState
                .Where(pair => pair.Value == depth)
                .GroupBy(pair => pair.Key.SymbolId, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal);
            foreach (var group in bySymbol)
            {
                var id = group.Key;
                if (seen.Contains(id) || excluded.Contains(id))
                    continue;

                var best = group
                    .Select(pair => pair.Key)
                    .Where(state => !state.IsDispatchSource)
                    .OrderBy(state => IsFrameworkEntry(_walk.Witnesses[state].Edge) ? 1 : 0)
                    .ThenBy(state => _walk.Witnesses[state], Comparer<ReachabilityWalk.Witness>.Create(ReachabilityWalk.Compare))
                    .FirstOrDefault();
                if (best == default)
                    continue;

                seen.Add(id);
                _callers.Add((id, depth, _walk.Witnesses[best]));
            }
        }
    }

    private HashSet<string> CallerExclusions()
    {
        var excluded = new HashSet<string>(_walk.Seeds, StringComparer.Ordinal);
        if (!_context.SymbolId.IsType)
            return excluded;

        var types = new Queue<string>();
        var visitedTypes = new HashSet<string>(StringComparer.Ordinal) { _context.SymbolId.Value };
        types.Enqueue(_context.SymbolId.Value);
        while (types.TryDequeue(out var id))
        {
            foreach (var edge in _context.TraversalGraph.GetOutgoingEdges(id, _context.CancellationToken))
            {
                _context.ThrowIfCancellationRequested();
                if (edge.Kind == nameof(EdgeKind.Declares))
                    excluded.Add(edge.TargetSymbolId);
                if (edge.Kind == nameof(EdgeKind.Contains) && SymbolId.DocCommentIdOf(edge.TargetSymbolId) is ['T', ':', ..]
                    && visitedTypes.Add(edge.TargetSymbolId))
                {
                    excluded.Add(edge.TargetSymbolId);
                    types.Enqueue(edge.TargetSymbolId);
                }
            }
        }

        return excluded;
    }

    private static bool IsFrameworkEntry(EdgeRecord edge) =>
        edge.Kind is nameof(EdgeKind.RoutesTo) or nameof(EdgeKind.Handles);
}
