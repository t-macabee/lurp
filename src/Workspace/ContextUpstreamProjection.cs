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
    private readonly HashSet<string> _callerIds = new(StringComparer.Ordinal);
    private HashSet<string>? _callerExclusions;
    private int _computedThroughDepth;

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
            EnsureAdvancedTo(_context.MaxHops);
            return _walk.Coverage;
        }
    }

    internal IReadOnlyList<string> Seeds
    {
        get
        {
            EnsureAdvancedTo(Math.Min(1, _context.MaxHops));
            return _walk.Seeds;
        }
    }

    internal IEnumerable<ContextTierCandidate> BuildCallers(int minDepth, int maxDepth)
    {
        if (minDepth > maxDepth)
            throw new ArgumentOutOfRangeException(nameof(minDepth), minDepth, "The caller depth range is empty.");

        EnsureAdvancedTo(Math.Min(maxDepth, _context.MaxHops));
        return EnumerateCallers(minDepth, maxDepth);
    }

    private IEnumerable<ContextTierCandidate> EnumerateCallers(int minDepth, int maxDepth)
    {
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

            yield return new ContextTierCandidate(id, edge.Kind, provenance, reason, relationship, direct);
        }
    }

    internal IEnumerable<ContextTierCandidate> BuildTests()
    {
        EnsureAdvancedTo(_context.MaxHops);
        var covered = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, depth) in _walk.Coverage)
        {
            _context.ThrowIfCancellationRequested();
            foreach (var candidate in TestSymbolDiscovery.ExpandProductionSymbolIds(id))
                if (!covered.TryGetValue(candidate, out var prior) || depth < prior)
                    covered[candidate] = depth;
        }

        var coveredIds = covered.Keys.Distinct(StringComparer.Ordinal).ToList();
        var testedByBySymbol = _context.TraversalGraph.ReadOutgoing(coveredIds, [nameof(EdgeKind.TestedBy)], _context.CancellationToken);
        var witnesses = new List<(string TargetId, int Depth, EdgeRecord Edge)>();
        foreach (var (id, depth) in covered)
        {
            _context.ThrowIfCancellationRequested();
            foreach (var edge in testedByBySymbol.GetValueOrDefault(id, [])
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

        return EnumerateTests();

        IEnumerable<ContextTierCandidate> EnumerateTests()
        {
            foreach (var (id, evidence) in tests.OrderBy(pair => pair.Value.Depth).ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                _context.ThrowIfCancellationRequested();
                var edge = evidence.Edge;
                yield return new ContextTierCandidate(id, edge.Kind, edge.Provenance,
                    "Persisted TestedBy evidence connects this test to the change scope.");
            }
        }
    }

    private void EnsureAdvancedTo(int targetDepth)
    {
        _walk.AdvanceTo(targetDepth);
        if (_walk.CompletedDepth <= _computedThroughDepth)
            return;

        ComputeCallers(_computedThroughDepth + 1, _walk.CompletedDepth);
        _computedThroughDepth = _walk.CompletedDepth;
    }

    private void ComputeCallers(int fromDepth, int toDepth)
    {
        var excluded = _callerExclusions ??= CallerExclusions();
        for (var depth = fromDepth; depth <= toDepth; depth++)
        {
            _context.ThrowIfCancellationRequested();
            var bySymbol = _walk.DepthByState
                .Where(pair => pair.Value == depth)
                .GroupBy(pair => pair.Key.SymbolId, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal);
            foreach (var group in bySymbol)
            {
                var id = group.Key;
                if (_callerIds.Contains(id) || excluded.Contains(id))
                    continue;

                var best = group
                    .Select(pair => pair.Key)
                    .Where(state => !state.IsDispatchSource)
                    .OrderBy(state => IsFrameworkEntry(_walk.Witnesses[state].Edge) ? 1 : 0)
                    .ThenBy(state => _walk.Witnesses[state], Comparer<ReachabilityWalk.Witness>.Create(ReachabilityWalk.Compare))
                    .FirstOrDefault();
                if (best == default)
                    continue;

                _callerIds.Add(id);
                _callers.Add((id, depth, _walk.Witnesses[best]));
            }
        }
    }

    private HashSet<string> CallerExclusions()
    {
        var excluded = new HashSet<string>(_walk.Seeds, StringComparer.Ordinal);
        if (!_context.SymbolId.IsType)
            return excluded;

        var visitedTypes = new HashSet<string>(StringComparer.Ordinal) { _context.SymbolId.Value };
        var currentTypes = new List<string> { _context.SymbolId.Value };
        var kinds = new[] { nameof(EdgeKind.Declares), nameof(EdgeKind.Contains) };
        while (currentTypes.Count > 0)
        {
            var outgoingByType = _context.TraversalGraph.ReadOutgoing(currentTypes, kinds, _context.CancellationToken);
            var nextTypes = new List<string>();
            foreach (var id in currentTypes)
            {
                _context.ThrowIfCancellationRequested();
                foreach (var edge in outgoingByType.GetValueOrDefault(id, []))
                {
                    if (edge.Kind == nameof(EdgeKind.Declares))
                        excluded.Add(edge.TargetSymbolId);
                    if (edge.Kind == nameof(EdgeKind.Contains) && SymbolId.DocCommentIdOf(edge.TargetSymbolId) is ['T', ':', ..]
                        && visitedTypes.Add(edge.TargetSymbolId))
                    {
                        excluded.Add(edge.TargetSymbolId);
                        nextTypes.Add(edge.TargetSymbolId);
                    }
                }
            }
            currentTypes = nextTypes;
        }

        return excluded;
    }

    private static bool IsFrameworkEntry(EdgeRecord edge) =>
        edge.Kind is nameof(EdgeKind.RoutesTo) or nameof(EdgeKind.Handles);
}
