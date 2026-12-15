namespace Lurp.Workspace;

[Flags]
internal enum MemberAccess { None = 0, Read = 1, Write = 2 }

internal static class SeedResolver
{
    internal static IReadOnlyList<string> ResolveSeeds(TraversalGraph graph, string anchorId,
        ImpactDirection direction, IReadOnlySet<string>? kinds, CancellationToken token)
    {
        var additional = new HashSet<string>(StringComparer.Ordinal);
        var docCommentId = SymbolId.DocCommentIdOf(anchorId);
        if (docCommentId is ['T', ':', ..])
        {
            var addDeclaresTargets = direction == ImpactDirection.Upstream ||
                                     (kinds != null && !kinds.Contains(nameof(EdgeKind.Declares)));
            if (addDeclaresTargets)
            {
                foreach (var edge in graph.GetOutgoingEdges(anchorId, token))
                    if (edge.Kind == nameof(EdgeKind.Declares) && edge.TargetSymbolId != anchorId)
                        additional.Add(edge.TargetSymbolId);
            }
        }
        else if (docCommentId is [('P' or 'E'), ':', ..])
        {
            foreach (var accessor in graph.GetAccessors(anchorId, token))
                if (accessor.SymbolId != anchorId)
                    additional.Add(accessor.SymbolId);
        }

        var seeds = new List<string>(additional.Count + 1) { anchorId };
        seeds.AddRange(additional.Order(StringComparer.Ordinal));
        return seeds;
    }
}

internal sealed class ReachabilityWalk
{
    internal enum Policy { Impact, CallerTier }

    internal readonly record struct State(string SymbolId, MemberAccess Access = MemberAccess.None, bool IsDispatchSource = false);

    internal sealed record Witness(State Parent, EdgeRecord Edge, MemberAccess ParentAccess,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Read = null,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Write = null,
        EdgeRecord? Dispatch = null, bool HasFrameworkEdge = false)
    {
        internal (EdgeRecord Edge, MemberAccess ParentAccess) HopFor(MemberAccess access) => access switch
        {
            MemberAccess.Read when Read.HasValue => Read.Value,
            MemberAccess.Write when Write.HasValue => Write.Value,
            _ => (Edge, ParentAccess)
        };
    }

    internal readonly record struct Expansion(EdgeRecord Edge, MemberAccess ParentAccess = MemberAccess.None);

    private readonly TraversalGraph _graph;
    private readonly string _anchorId;
    private readonly ImpactDirection _direction;
    private readonly IReadOnlySet<string>? _kinds;
    private readonly HashSet<string>? _provenance;
    private readonly Policy _policy;
    private readonly CancellationToken _token;
    private readonly Dictionary<State, int> _depthByState = [];
    private readonly Dictionary<State, Witness> _witnesses = [];
    private readonly Dictionary<State, long> _pathCounts = [];
    private readonly Dictionary<string, int> _coverage = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seedIds = new(StringComparer.Ordinal);
    private List<State> _lastLevel = [];
    private bool _initialized;
    private bool _exhausted;

    internal ReachabilityWalk(TraversalGraph graph, string anchorId, ImpactDirection direction,
        IReadOnlySet<string>? kinds, HashSet<string>? provenance, Policy policy, CancellationToken token)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _anchorId = string.IsNullOrEmpty(anchorId) ? throw new ArgumentException("Symbol id is required.", nameof(anchorId)) : anchorId;
        _direction = direction;
        _kinds = kinds;
        _provenance = provenance;
        _policy = policy;
        _token = token;
    }

    internal string AnchorId => _anchorId;

    internal ImpactDirection Direction => _direction;

    internal int CompletedDepth { get; private set; }

    internal bool Exhausted => _exhausted;

    internal IReadOnlyList<string> Seeds { get; private set; } = [];

    internal IReadOnlyDictionary<State, int> DepthByState => _depthByState;

    internal IReadOnlyDictionary<State, Witness> Witnesses => _witnesses;

    internal IReadOnlyDictionary<State, long> PathCounts => _pathCounts;

    internal IReadOnlyDictionary<string, int> Coverage => _coverage;

    internal IReadOnlyList<State> LastLevel => _lastLevel;

    internal void AdvanceTo(int limit)
    {
        _token.ThrowIfCancellationRequested();
        EnsureInitialized(limit);
        while (CompletedDepth < limit && _lastLevel.Count > 0 && !_exhausted)
        {
            _token.ThrowIfCancellationRequested();
            var completedLevel = ExpandLevel(_lastLevel, CompletedDepth + 1);
            CompletedDepth++;
            _lastLevel = completedLevel;
            if (completedLevel.Count == 0)
                _exhausted = true;
        }
    }

    internal List<Expansion> LegalExpansions(State state)
    {
        if (_kinds is { Count: 0 })
            return [];

        var expansions = new List<Expansion>();
        foreach (var expansion in _graph.Expand(state.SymbolId, state, _direction, _policy, _token))
        {
            if ((_kinds == null || _kinds.Contains(expansion.Edge.Kind)) &&
                (_provenance == null || _provenance.Contains(expansion.Edge.Provenance)))
                expansions.Add(expansion);
        }

        return expansions;
    }

    internal bool HasLegalContinuation(State state, IReadOnlySet<string> witnessSymbols) =>
        LegalExpansions(state).Any(expansion =>
        {
            var neighbor = NeighborOf(expansion.Edge);
            return !witnessSymbols.Contains(neighbor) && !_seedIds.Contains(neighbor);
        });

    internal static long SaturatingAdd(long left, long right) =>
        left > long.MaxValue - right ? long.MaxValue : left + right;

    internal static int CompareForExpansion(EdgeRecord left, EdgeRecord right, ImpactDirection direction)
    {
        var compared = string.CompareOrdinal(NeighborOf(left, direction), NeighborOf(right, direction));
        if (compared != 0) return compared;

        compared = string.CompareOrdinal(left.Kind, right.Kind);
        if (compared != 0) return compared;

        compared = string.CompareOrdinal(left.Provenance, right.Provenance);
        if (compared != 0) return compared;

        compared = string.CompareOrdinal(left.SourceDocumentPath, right.SourceDocumentPath);
        if (compared != 0) return compared;

        compared = Nullable.Compare(left.SourceStartLine, right.SourceStartLine);
        if (compared != 0) return compared;

        compared = Nullable.Compare(left.SourceStartColumn, right.SourceStartColumn);
        if (compared != 0) return compared;

        compared = string.CompareOrdinal(left.SourceSymbolId, right.SourceSymbolId);
        return compared != 0 ? compared : string.CompareOrdinal(left.TargetSymbolId, right.TargetSymbolId);
    }

    internal static int Compare(Witness left, Witness right)
    {
        var order = (left.Dispatch != null).CompareTo(right.Dispatch != null);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Parent.SymbolId, right.Parent.SymbolId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Edge.Kind, right.Edge.Kind);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Edge.TargetSymbolId, right.Edge.TargetSymbolId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Dispatch?.TargetSymbolId, right.Dispatch?.TargetSymbolId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Edge.Provenance, right.Edge.Provenance);
        if (order != 0) return order;
        order = ContextTierContext.CompareSites(left.Edge, right.Edge);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Edge.SourceSymbolId, right.Edge.SourceSymbolId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Dispatch?.Kind, right.Dispatch?.Kind);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.Dispatch?.Provenance, right.Dispatch?.Provenance);
        if (order != 0) return order;
        if (left.Dispatch != null && right.Dispatch != null)
        {
            order = ContextTierContext.CompareSites(left.Dispatch, right.Dispatch);
            if (order != 0) return order;
        }
        order = left.HasFrameworkEdge.CompareTo(right.HasFrameworkEdge);
        if (order != 0) return order;
        return StringComparer.Ordinal.Compare(left.Dispatch?.SourceSymbolId, right.Dispatch?.SourceSymbolId);
    }

    private void EnsureInitialized(int limit)
    {
        if (_initialized)
            return;

        _initialized = true;
        Seeds = limit > 0
            ? SeedResolver.ResolveSeeds(_graph, _anchorId, _direction, _kinds, _token)
            : [_anchorId];
        foreach (var seedId in Seeds)
        {
            _seedIds.Add(seedId);
            var state = new State(seedId);
            _depthByState[state] = 0;
            _pathCounts[state] = 1;
            _coverage[seedId] = 0;
            _lastLevel.Add(state);
        }
    }

    private List<State> ExpandLevel(List<State> parents, int targetDepth)
    {
        var next = new List<State>();
        foreach (var parent in parents
                     .OrderBy(state => state.SymbolId, StringComparer.Ordinal)
                     .ThenBy(state => state.Access)
                     .ThenBy(state => state.IsDispatchSource))
        {
            _token.ThrowIfCancellationRequested();
            var expansions = LegalExpansions(parent);
            expansions.Sort((left, right) =>
            {
                var order = CompareForExpansion(left.Edge, right.Edge, _direction);
                return order != 0 ? order : left.ParentAccess.CompareTo(right.ParentAccess);
            });

            if (_policy == Policy.Impact)
                ExpandImpactParent(parent, expansions, targetDepth, next);
            else
                ExpandCallerParent(parent, expansions, targetDepth, next);
        }

        return next;
    }

    private void ExpandImpactParent(State parent, List<Expansion> expansions, int targetDepth, List<State> next)
    {
        foreach (var group in expansions.GroupBy(expansion => NeighborOf(expansion.Edge), StringComparer.Ordinal))
        {
            var neighborId = group.Key;
            if (neighborId == parent.SymbolId || _seedIds.Contains(neighborId))
                continue;

            var access = MemberAccess.None;
            Expansion? read = null;
            Expansion? write = null;
            if (_direction == ImpactDirection.Downstream && _graph.HasDeclarations &&
                SymbolId.DocCommentIdOf(neighborId) is [('P' or 'E'), ':', ..])
            {
                foreach (var expansion in group)
                {
                    if (expansion.Edge.Kind == nameof(EdgeKind.Reads))
                        read ??= expansion;
                    else if (expansion.Edge.Kind == nameof(EdgeKind.Writes))
                        write ??= expansion;
                }

                if (read.HasValue) access |= MemberAccess.Read;
                if (write.HasValue) access |= MemberAccess.Write;
            }

            var state = new State(neighborId, access);
            if (_depthByState.TryGetValue(state, out var existingDepth))
            {
                if (existingDepth == targetDepth)
                    _pathCounts[state] = SaturatingAdd(_pathCounts[state], _pathCounts[parent]);
                continue;
            }

            var first = group.First();
            _depthByState[state] = targetDepth;
            _witnesses[state] = new Witness(parent, first.Edge, first.ParentAccess,
                read is { } readEdge ? (readEdge.Edge, readEdge.ParentAccess) : null,
                write is { } writeEdge ? (writeEdge.Edge, writeEdge.ParentAccess) : null);
            _pathCounts[state] = _pathCounts[parent];
            _coverage.TryAdd(neighborId, targetDepth);
            next.Add(state);
        }
    }

    private void ExpandCallerParent(State parent, List<Expansion> expansions, int targetDepth, List<State> next)
    {
        var parentWitness = _witnesses.GetValueOrDefault(parent);
        foreach (var expansion in expansions)
        {
            var edge = expansion.Edge;
            var neighborId = NeighborOf(edge);
            if (neighborId == parent.SymbolId || _seedIds.Contains(neighborId))
                continue;

            var isDispatch = edge.Kind == nameof(EdgeKind.MayDispatchTo);
            var state = new State(neighborId, MemberAccess.None, isDispatch);
            var witness = new Witness(parent, edge, expansion.ParentAccess,
                Dispatch: isDispatch ? edge : parentWitness?.Dispatch,
                HasFrameworkEdge: (!isDispatch && edge.Provenance == Provenance.FrameworkDerived) ||
                                  parentWitness?.HasFrameworkEdge == true);
            if (_depthByState.TryGetValue(state, out var existingDepth))
            {
                if (existingDepth == targetDepth && Compare(witness, _witnesses[state]) < 0)
                    _witnesses[state] = witness;
                continue;
            }

            _depthByState[state] = targetDepth;
            _witnesses[state] = witness;
            _coverage.TryAdd(neighborId, targetDepth);
            next.Add(state);
        }
    }

    private string NeighborOf(EdgeRecord edge) => NeighborOf(edge, _direction);

    private static string NeighborOf(EdgeRecord edge, ImpactDirection direction) =>
        direction switch
        {
            ImpactDirection.Downstream => edge.TargetSymbolId,
            ImpactDirection.Upstream => edge.SourceSymbolId,
            _ => throw new InvalidOperationException("Unknown impact direction")
        };
}
