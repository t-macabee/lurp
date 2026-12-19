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

    private void EnsureAdvancedTo(int targetDepth) => _walk.AdvanceTo(targetDepth);
}
