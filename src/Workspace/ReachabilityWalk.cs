namespace Lurp.Workspace;

[Flags]
internal enum MemberAccess { None = 0, Read = 1, Write = 2 }

[Flags]
internal enum DispatchSupport { None = 0, Reference = 1, Call = 2, Read = 4, Write = 8 }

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
                foreach (var edge in graph.ReadOutgoing(anchorId, [nameof(EdgeKind.Declares)], token))
                    if (edge.Kind == nameof(EdgeKind.Declares) && edge.TargetSymbolId != anchorId)
                        additional.Add(edge.TargetSymbolId);
            }
        }
        else if (docCommentId is [('P' or 'E'), ':', ..])
        {
            graph.PrefetchAccessors([anchorId], token);
            foreach (var accessor in graph.GetAccessors(anchorId, token))
                if (accessor.SymbolId != anchorId)
                    additional.Add(accessor.SymbolId);
        }

        graph.RemoveRecordBoilerplate(additional, token);
        if (!graph.IncludeGenerated)
            graph.RemoveGeneratedOnly(additional, token);

        var seeds = new List<string>(additional.Count + 1) { anchorId };
        seeds.AddRange(additional.Order(StringComparer.Ordinal));
        return seeds;
    }
}

internal sealed class ReachabilityWalk
{
    internal enum Policy { Impact, CallerTier }

    internal readonly record struct State(string SymbolId, MemberAccess Access = MemberAccess.None,
        bool IsDispatchSource = false, DispatchSupport GuardSupports = DispatchSupport.None,
        string GuardSourceId = "", string GuardTargetId = "",
        bool ChainAllPossible = true, string PendingImplementationId = "", bool PendingAllPossible = true,
        string PendingMappingSourceId = "", string PendingMappingTypeArguments = "");

    internal static readonly IComparer<State> StateOrder = Comparer<State>.Create(CompareState);

    internal static int CompareState(State left, State right)
    {
        var order = StringComparer.Ordinal.Compare(left.SymbolId, right.SymbolId);
        if (order != 0) return order;
        order = left.Access.CompareTo(right.Access);
        if (order != 0) return order;
        order = left.IsDispatchSource.CompareTo(right.IsDispatchSource);
        if (order != 0) return order;
        order = left.GuardSupports.CompareTo(right.GuardSupports);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.GuardSourceId, right.GuardSourceId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.GuardTargetId, right.GuardTargetId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.PendingImplementationId, right.PendingImplementationId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.PendingMappingSourceId, right.PendingMappingSourceId);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.PendingMappingTypeArguments, right.PendingMappingTypeArguments);
        if (order != 0) return order;
        order = left.ChainAllPossible.CompareTo(right.ChainAllPossible);
        if (order != 0) return order;
        return left.PendingAllPossible.CompareTo(right.PendingAllPossible);
    }

    internal sealed record Witness(State Parent, EdgeRecord Edge, MemberAccess ParentAccess,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Read = null,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Write = null,
        EdgeRecord? Dispatch = null, bool HasFrameworkEdge = false,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Support = null,
        IReadOnlyList<SupportCandidate>? SupportCandidates = null)
    {
        internal (EdgeRecord Edge, MemberAccess ParentAccess)? HopFor(MemberAccess access) => access switch
        {
            MemberAccess.Read => Read,
            MemberAccess.Write => Write,
            _ => null
        };
    }

    internal readonly record struct Expansion(EdgeRecord Edge, MemberAccess ParentAccess = MemberAccess.None);

    internal readonly record struct SupportCandidate(EdgeRecord Edge, MemberAccess ParentAccess, DispatchSupport Supports);

    private readonly record struct SupportAssessment(Expansion Expansion, bool Permits, State ResultState,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Support = null);

    private readonly record struct AccessHops(Expansion? Read, Expansion? Write)
    {
        internal MemberAccess Access =>
            (Read.HasValue ? MemberAccess.Read : MemberAccess.None) |
            (Write.HasValue ? MemberAccess.Write : MemberAccess.None);

        internal AccessHops With(Expansion expansion) => expansion.Edge.Kind switch
        {
            nameof(EdgeKind.Reads) => this with { Read = Read ?? expansion },
            nameof(EdgeKind.Writes) => this with { Write = Write ?? expansion },
            _ => this
        };
    }

    private readonly record struct PairSupports(DispatchSupport Supports, List<SupportCandidate> Candidates, AccessHops Hops);

    internal sealed record Hooks(
        Func<State, EdgeRecord, State, bool>? Continue = null,
        Action<State, EdgeRecord, State>? Observe = null,
        Func<State, IReadOnlySet<string>?>? KindsFor = null,
        Func<bool>? StopRequested = null);

    private readonly TraversalGraph _graph;
    private TraversalGraph _expansionSource;
    private TraversalGraph _expansionGraph;
    private readonly string _anchorId;
    private readonly ImpactDirection _direction;
    private readonly IReadOnlySet<string>? _kinds;
    private readonly HashSet<string>? _provenance;
    private readonly Policy _policy;
    private readonly CancellationToken _token;
    private readonly DispatchEligibility _eligibility;
    private readonly Hooks? _hooks;
    private readonly Dictionary<IReadOnlySet<string>, TraversalGraph> _graphsByKinds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<State, int> _depthByState = [];
    private readonly Dictionary<State, Witness> _witnesses = [];
    private readonly Dictionary<State, long> _pathCounts = [];
    private readonly Dictionary<string, int> _coverage = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seedIds = new(StringComparer.Ordinal);
    private readonly HashSet<State> _queuedStates = [];
    private List<State> _lastLevel = [];
    private bool _initialized;
    private bool _exhausted;
    private int _preparedFrontierDepth = -1;

    internal ReachabilityWalk(TraversalGraph graph, string anchorId, ImpactDirection direction,
        IReadOnlySet<string>? kinds, HashSet<string>? provenance, Policy policy, CancellationToken token,
        Hooks? hooks = null)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _hooks = hooks;
        _expansionSource = graph;
        _expansionGraph = graph.WithExpansionKinds(kinds);
        _anchorId = string.IsNullOrEmpty(anchorId) ? throw new ArgumentException("Symbol id is required.", nameof(anchorId)) : anchorId;
        _direction = direction;
        _kinds = kinds;
        _provenance = provenance;
        _policy = policy;
        _token = token;
        _eligibility = new DispatchEligibility(graph, token);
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

    internal void AdvanceFinalLevel(TraversalGraph levelGraph)
    {
        _expansionSource = levelGraph;
        _expansionGraph = levelGraph.WithExpansionKinds(_kinds);
        _graphsByKinds.Clear();
        AdvanceTo(CompletedDepth + 1);
        _exhausted = true;
    }

    internal void Initialize() => EnsureInitialized(1);

    internal void PrepareLastLevel() => PrepareParents(_lastLevel);

    private void PrepareParents(List<State> parents)
    {
        if (_hooks?.KindsFor == null)
        {
            _expansionGraph.PrepareLevel(parents.Select(state => (state.SymbolId, state.Access)), _direction, _token);
            return;
        }

        foreach (var group in parents.GroupBy(state => ExpansionContext(state).Graph, ReferenceEqualityComparer.Instance))
            ((TraversalGraph)group.Key!).PrepareLevel(group.Select(state => (state.SymbolId, state.Access)), _direction, _token);
    }

    private (TraversalGraph Graph, IReadOnlySet<string>? Kinds) ExpansionContext(State state)
    {
        var kinds = _hooks?.KindsFor?.Invoke(state);
        if (kinds == null)
            return (_expansionGraph, _kinds);
        if (!_graphsByKinds.TryGetValue(kinds, out var graph))
            _graphsByKinds[kinds] = graph = _expansionSource.WithExpansionKinds(kinds);
        return (graph, kinds);
    }

    internal List<Expansion> LegalExpansions(State state)
    {
        var (graph, kinds) = ExpansionContext(state);
        if (kinds is { Count: 0 })
            return [];

        var expansions = new List<Expansion>();
        foreach (var expansion in graph.Expand(state.SymbolId, state, _direction, _policy, _token))
        {
            if (_direction == ImpactDirection.Downstream && IsBridged(expansion.Edge, state) &&
                _seedIds.Contains(expansion.Edge.SourceSymbolId))
                continue;
            if ((kinds == null || kinds.Contains(expansion.Edge.Kind)) &&
                (_provenance == null || _provenance.Contains(expansion.Edge.Provenance)))
                expansions.Add(expansion);
        }

        return expansions;
    }

    internal bool HasLegalContinuation(State state, IReadOnlySet<string> witnessSymbols)
    {
        var expansions = LegalExpansions(state);
        if (_direction == ImpactDirection.Upstream && state.PendingImplementationId.Length > 0)
        {
            var supportSourceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expansion in expansions)
                if (IsAccessKind(expansion.Edge.Kind))
                    supportSourceIds.Add(expansion.Edge.SourceSymbolId);
            if (_preparedFrontierDepth != CompletedDepth)
            {
                _preparedFrontierDepth = CompletedDepth;
                foreach (var frontierState in _lastLevel)
                {
                    if (frontierState.PendingImplementationId.Length == 0 || frontierState.Equals(state))
                        continue;
                    foreach (var expansion in LegalExpansions(frontierState))
                        if (IsAccessKind(expansion.Edge.Kind))
                            supportSourceIds.Add(expansion.Edge.SourceSymbolId);
                }
            }
            if (supportSourceIds.Count > 0)
            {
                var supportEdges = _graph.ReadOutgoing(supportSourceIds, DispatchEligibility.AccessEvidenceKinds, _token);
                _eligibility.PrepareAccessEvidence(supportEdges.Values.SelectMany(static rows => rows));
            }
        }
        _eligibility.PrepareAccessEvidence(expansions.Select(static expansion => expansion.Edge));
        return expansions
            .GroupBy(expansion => NeighborOf(expansion.Edge), StringComparer.Ordinal)
            .Any(group =>
            {
                var neighborId = group.Key;
                return !witnessSymbols.Contains(neighborId) && !_seedIds.Contains(neighborId) &&
                       group.Any(expansion => Assess(state, expansion, neighborId, MemberAccess.None).Permits);
            });
    }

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
            _queuedStates.Add(state);
            _lastLevel.Add(state);
        }
    }

    private List<State> ExpandLevel(List<State> parents, int targetDepth)
    {
        PrepareParents(parents);
        var next = new List<State>();
        var orderedParents = parents.OrderBy(state => state, StateOrder).ToList();
        var expansionsByParent = new Dictionary<State, List<Expansion>>();
        var supportSourceIds = new HashSet<string>(StringComparer.Ordinal);
        var declaringIds = new HashSet<string>(StringComparer.Ordinal);
        var accessorOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parent in orderedParents)
        {
            _token.ThrowIfCancellationRequested();
            var expansions = LegalExpansions(parent);
            SortExpansions(expansions);
            expansionsByParent[parent] = expansions;
            foreach (var expansion in expansions)
            {
                if (IsAccessKind(expansion.Edge.Kind) &&
                    (_direction == ImpactDirection.Downstream || parent.PendingImplementationId.Length > 0))
                    supportSourceIds.Add(expansion.Edge.SourceSymbolId);
                if (SymbolId.DocCommentIdOf(expansion.Edge.TargetSymbolId) is [('P' or 'E'), ':', ..])
                    accessorOwners.Add(expansion.Edge.TargetSymbolId);
                if (_direction == ImpactDirection.Downstream &&
                    expansion.Edge.Kind == nameof(EdgeKind.MayDispatchTo) &&
                    parent.GuardSourceId.Length > 0)
                    declaringIds.Add(expansion.Edge.TargetSymbolId);
            }
            if (parent.PendingImplementationId.Length > 0)
            {
                declaringIds.Add(parent.PendingImplementationId);
                if (SymbolId.DocCommentIdOf(parent.PendingImplementationId) is [('P' or 'E'), ':', ..])
                    accessorOwners.Add(parent.PendingImplementationId);
            }
            if (SymbolId.DocCommentIdOf(parent.SymbolId) is [('P' or 'E'), ':', ..])
                accessorOwners.Add(parent.SymbolId);
        }
        if (supportSourceIds.Count > 0)
        {
            var supportEdges = _graph.ReadOutgoing(supportSourceIds, DispatchEligibility.AccessEvidenceKinds, _token);
            _eligibility.PrepareAccessEvidence(supportEdges.Values.SelectMany(static rows => rows));
        }
        if (declaringIds.Count > 0)
        {
            var declaringEdges = _graph.ReadIncoming(declaringIds, [nameof(EdgeKind.Declares)], _token);
            var declaringTypes = declaringEdges.Values
                .SelectMany(static edges => edges)
                .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
                .Select(static edge => edge.SourceSymbolId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (declaringTypes.Count > 0)
                _graph.PrepareIncomingInherits(declaringTypes, _token);
        }
        if (accessorOwners.Count > 0)
            _graph.PrefetchAccessors(accessorOwners, _token);

        foreach (var parent in orderedParents)
        {
            _token.ThrowIfCancellationRequested();
            if (_hooks?.StopRequested?.Invoke() == true)
                break;
            var expansions = expansionsByParent[parent];

            var parentWitness = _witnesses.GetValueOrDefault(parent);
            foreach (var group in expansions.GroupBy(expansion => NeighborOf(expansion.Edge), StringComparer.Ordinal))
            {
                if (_hooks?.StopRequested?.Invoke() == true)
                    break;
                var neighborId = group.Key;
                if (neighborId == parent.SymbolId || _seedIds.Contains(neighborId))
                    continue;

                var groupList = group.ToList();
                var carriesAccess = _policy == Policy.Impact && _direction == ImpactDirection.Downstream &&
                                    _graph.HasDeclarations &&
                                    SymbolId.DocCommentIdOf(neighborId) is [('P' or 'E'), ':', ..];
                var groupHops = default(AccessHops);
                if (carriesAccess)
                    foreach (var expansion in groupList)
                        groupHops = groupHops.With(expansion);

                Dictionary<(string SourceId, string TargetId), PairSupports>? supportsByPair = null;
                if (_direction == ImpactDirection.Downstream)
                {
                    foreach (var expansion in groupList)
                    {
                        if (!IsAccessKind(expansion.Edge.Kind))
                            continue;
                        var edge = expansion.Edge;
                        var evidence = _eligibility.GetAccessEvidence(edge.SourceSymbolId, edge.TargetSymbolId);
                        var pair = (evidence.SourceId, evidence.TargetId);
                        var supports = SupportsFor(edge.Kind, evidence);
                        var candidate = new SupportCandidate(edge, expansion.ParentAccess, supports);
                        supportsByPair ??= [];
                        if (!supportsByPair.TryGetValue(pair, out var existing))
                            existing = new PairSupports(DispatchSupport.None, [], default);
                        existing.Candidates.Add(candidate);
                        supportsByPair[pair] = existing with
                        {
                            Supports = existing.Supports | supports,
                            Hops = carriesAccess ? existing.Hops.With(expansion) : default
                        };
                    }
                }

                var permitting = new List<SupportAssessment>();
                foreach (var expansion in groupList)
                {
                    var assessment = Assess(parent, expansion, neighborId, groupHops.Access, supportsByPair);
                    if (assessment.Permits)
                        permitting.Add(assessment);
                }

                if (permitting.Count == 0)
                    continue;

                if (_hooks?.Observe is { } observe)
                    foreach (var permitted in permitting)
                        observe(parent, permitted.Expansion.Edge, permitted.ResultState);

                var recorded = _hooks?.Continue != null
                    ? permitting
                    : _policy == Policy.Impact
                        ? OnePerEvidencePair(permitting)
                        : [BestCaller(parent, parentWitness, permitting)];
                RecordPermittedStates(parent, parentWitness, recorded, groupHops, supportsByPair,
                    neighborId, targetDepth, next);
            }
        }

        return next;
    }

    private List<SupportAssessment> OnePerEvidencePair(List<SupportAssessment> permitting)
    {
        if (_direction != ImpactDirection.Downstream || !IsAccessKind(permitting[0].Expansion.Edge.Kind))
            return [permitting[0]];
        return
        [
            .. permitting
                .Where(static assessment => IsAccessKind(assessment.Expansion.Edge.Kind))
                .DistinctBy(static assessment =>
                    (assessment.ResultState.GuardSourceId, assessment.ResultState.GuardTargetId))
        ];
    }

    private static SupportAssessment BestCaller(State parent, Witness? parentWitness, List<SupportAssessment> permitting)
    {
        var chosen = permitting[0];
        var witness = CallerWitness(parent, parentWitness, chosen.Expansion, chosen.Support);
        foreach (var assessment in permitting.Skip(1))
        {
            var candidate = CallerWitness(parent, parentWitness, assessment.Expansion, assessment.Support);
            if (Compare(candidate, witness) < 0)
            {
                chosen = assessment;
                witness = candidate;
            }
        }

        return chosen;
    }

    private Witness ImpactWitness(State parent, SupportAssessment assessment, AccessHops groupHops,
        Dictionary<(string SourceId, string TargetId), PairSupports>? supportsByPair)
    {
        var hops = groupHops;
        IReadOnlyList<SupportCandidate>? supportCandidates = null;
        if (_direction == ImpactDirection.Downstream && IsAccessKind(assessment.Expansion.Edge.Kind) &&
            supportsByPair != null &&
            supportsByPair.TryGetValue(
                (assessment.ResultState.GuardSourceId, assessment.ResultState.GuardTargetId), out var pairSupports))
        {
            hops = pairSupports.Hops;
            supportCandidates = pairSupports.Candidates;
        }

        return new Witness(parent, assessment.Expansion.Edge, assessment.Expansion.ParentAccess,
            hops.Read is { } read ? (read.Edge, read.ParentAccess) : null,
            hops.Write is { } write ? (write.Edge, write.ParentAccess) : null,
            Support: assessment.Support, SupportCandidates: supportCandidates);
    }

    private void RecordPermittedStates(State parent, Witness? parentWitness, List<SupportAssessment> permitting,
        AccessHops groupHops, Dictionary<(string SourceId, string TargetId), PairSupports>? supportsByPair,
        string neighborId, int targetDepth, List<State> next)
    {
        var continuation = _hooks?.Continue;
        var byState = new Dictionary<State, (Witness Witness, bool Continues)>();
        var order = new List<State>();
        foreach (var assessment in permitting)
        {
            var candidate = _policy == Policy.Impact
                ? ImpactWitness(parent, assessment, groupHops, supportsByPair)
                : CallerWitness(parent, parentWitness, assessment.Expansion, assessment.Support);
            var continues = continuation?.Invoke(parent, assessment.Expansion.Edge, assessment.ResultState) ?? true;
            if (!byState.TryGetValue(assessment.ResultState, out var existing))
            {
                byState[assessment.ResultState] = (candidate, continues);
                order.Add(assessment.ResultState);
            }
            else
            {
                var best = _policy == Policy.CallerTier && Compare(candidate, existing.Witness) < 0
                    ? candidate
                    : existing.Witness;
                byState[assessment.ResultState] = (best, existing.Continues || continues);
            }
        }

        foreach (var state in order)
        {
            var (witness, continues) = byState[state];
            if (_depthByState.TryGetValue(state, out var existingDepth))
            {
                if (existingDepth == targetDepth)
                {
                    if (_policy == Policy.Impact)
                        _pathCounts[state] = SaturatingAdd(_pathCounts[state], _pathCounts[parent]);
                    else if (Compare(witness, _witnesses[state]) < 0)
                        _witnesses[state] = witness;
                }
                if (continues && _queuedStates.Add(state))
                    next.Add(state);
                continue;
            }

            _depthByState[state] = targetDepth;
            _witnesses[state] = witness;
            _pathCounts[state] = _pathCounts[parent];
            _coverage.TryAdd(neighborId, targetDepth);
            if (continues)
            {
                _queuedStates.Add(state);
                next.Add(state);
            }
        }
    }

    private static Witness CallerWitness(State parent, Witness? parentWitness, Expansion expansion,
        (EdgeRecord Edge, MemberAccess ParentAccess)? support = null)
    {
        var isDispatch = expansion.Edge.Kind == nameof(EdgeKind.MayDispatchTo);
        return new Witness(parent, expansion.Edge, expansion.ParentAccess,
            Dispatch: isDispatch ? expansion.Edge : parentWitness?.Dispatch,
            HasFrameworkEdge: (!isDispatch && expansion.Edge.Provenance == Provenance.FrameworkDerived) ||
                              parentWitness?.HasFrameworkEdge == true,
            Support: support);
    }

    private void SortExpansions(List<Expansion> expansions)
    {
        expansions.Sort((left, right) =>
        {
            var order = CompareForExpansion(left.Edge, right.Edge, _direction);
            return order != 0 ? order : left.ParentAccess.CompareTo(right.ParentAccess);
        });
    }

    private SupportAssessment Assess(State parent, Expansion expansion, string neighborId, MemberAccess resultAccess,
        Dictionary<(string SourceId, string TargetId), PairSupports>? supportsByPair = null)
    {
        var edge = expansion.Edge;
        var isMapping = edge.Kind == nameof(EdgeKind.MayDispatchTo);

        if (_direction == ImpactDirection.Downstream)
        {
            if (isMapping)
            {
                var (permits, supports, guardSource, guardTarget, chainAllPossible, support) =
                    AssessDownstreamMapping(parent, expansion, neighborId);
                var result = new State(neighborId, DispatchedAccess(parent, edge, neighborId, supports),
                    IsDispatchSource: true, GuardSupports: supports, GuardSourceId: guardSource, GuardTargetId: guardTarget,
                    ChainAllPossible: chainAllPossible);
                return new SupportAssessment(expansion, permits, result, support);
            }

            if (IsAccessKind(edge.Kind))
            {
                var evidence = _eligibility.GetAccessEvidence(edge.SourceSymbolId, edge.TargetSymbolId);
                var supports = SupportsFor(edge.Kind, evidence);
                var access = resultAccess;
                if (supportsByPair != null &&
                    supportsByPair.TryGetValue((evidence.SourceId, evidence.TargetId), out var pairSupports))
                {
                    supports = pairSupports.Supports;
                    access = pairSupports.Hops.Access;
                }
                var result = new State(neighborId, access, GuardSupports: supports,
                    GuardSourceId: evidence.SourceId, GuardTargetId: evidence.TargetId);
                return new SupportAssessment(expansion, true, result);
            }

            return new SupportAssessment(expansion, true,
                new State(neighborId, resultAccess));
        }

        if (isMapping)
        {
            var pending = parent.PendingImplementationId.Length > 0 ? parent.PendingImplementationId : parent.SymbolId;
            var pendingAllPossible =
                (parent.PendingImplementationId.Length > 0 ? parent.PendingAllPossible : true) &&
                edge.Provenance == Provenance.Possible;
            var pendingTypeArguments = EdgeMerge.MergeTypeArguments(edge.TypeArgumentsJson, null) ?? string.Empty;
            return new SupportAssessment(expansion, true,
                new State(neighborId, resultAccess, IsDispatchSource: true,
                    PendingImplementationId: pending, PendingAllPossible: pendingAllPossible,
                    PendingMappingSourceId: edge.SourceSymbolId,
                    PendingMappingTypeArguments: pendingTypeArguments));
        }

        if (IsAccessKind(edge.Kind))
        {
            if (parent.PendingImplementationId.Length == 0)
                return new SupportAssessment(expansion, true, new State(neighborId, resultAccess));

            var evidence = _eligibility.GetAccessEvidence(edge.SourceSymbolId, edge.TargetSymbolId);
            var implementationId = parent.PendingImplementationId;
            var allowSubtype = parent.PendingAllPossible;
            var wanted = edge.Kind switch
            {
                nameof(EdgeKind.Reads) => MemberAccess.Read,
                nameof(EdgeKind.Writes) => MemberAccess.Write,
                _ => MemberAccess.Read | MemberAccess.Write
            };
            var permits = Permits(edge.Kind, evidence, implementationId, allowSubtype, wanted,
                parent.PendingMappingSourceId, parent.PendingMappingTypeArguments);
            return new SupportAssessment(expansion, permits, new State(neighborId, resultAccess));
        }

        return new SupportAssessment(expansion, true, new State(neighborId, resultAccess));
    }

    private static bool IsBridged(EdgeRecord edge, State state) =>
        edge.Kind == nameof(EdgeKind.MayDispatchTo) && edge.SourceSymbolId != state.SymbolId;

    private MemberAccess DispatchedAccess(State parent, EdgeRecord edge, string neighborId, DispatchSupport supports)
    {
        if (SymbolId.DocCommentIdOf(neighborId) is not [('P' or 'E'), ':', ..])
            return MemberAccess.None;

        MemberAccess access;
        if (IsBridged(edge, parent))
            access = _graph.GetAccessorInfo(parent.SymbolId, _token) is { } accessor
                ? TraversalGraph.AccessOfRole(accessor.Role)
                : MemberAccess.None;
        else if (parent.Access == MemberAccess.None && _seedIds.Contains(parent.SymbolId))
            access = _graph.GetPossibleAccess(parent.SymbolId, _token);
        else
            access = parent.Access;

        var supported = SupportsToAccess(supports);
        return supported == MemberAccess.None ? access : access & supported;
    }

    private bool Permits(string edgeKind, DispatchEligibility.AccessEvidence evidence, string implementationId,
        bool allowSubtypeWitness, MemberAccess wanted, string mappingSourceId, string mappingTypeArguments)
    {
        if (edgeKind == nameof(EdgeKind.MethodGroupRef))
            return true;
        if (edgeKind == nameof(EdgeKind.Calls))
            return _eligibility.EvaluateAccessKind(evidence, nameof(EdgeKind.Calls), MemberAccess.None,
                implementationId, allowSubtypeWitness, mappingSourceId, mappingTypeArguments).Accepted;
        if (edgeKind == nameof(EdgeKind.Reads))
            return (wanted & MemberAccess.Read) != 0 &&
                   _eligibility.EvaluateAccessKind(evidence, nameof(EdgeKind.Reads), MemberAccess.Read,
                       implementationId, allowSubtypeWitness, mappingSourceId, mappingTypeArguments).Accepted;
        if (edgeKind == nameof(EdgeKind.Writes))
            return (wanted & MemberAccess.Write) != 0 &&
                   _eligibility.EvaluateAccessKind(evidence, nameof(EdgeKind.Writes), MemberAccess.Write,
                       implementationId, allowSubtypeWitness, mappingSourceId, mappingTypeArguments).Accepted;
        var available = SupportsFor(edgeKind, evidence);
        foreach (var support in SupportOrder)
        {
            if ((available & support) != DispatchSupport.None &&
                SupportPermits(support, evidence, implementationId, allowSubtypeWitness, wanted,
                    mappingSourceId, mappingTypeArguments))
                return true;
        }
        return false;
    }

    private (bool Permits, DispatchSupport Supports, string Source, string Target, bool ChainAllPossible,
        (EdgeRecord Edge, MemberAccess ParentAccess)? Support) AssessDownstreamMapping(
        State parent, Expansion expansion, string neighborId)
    {
        var chainAllPossible = parent.ChainAllPossible && expansion.Edge.Provenance == Provenance.Possible;
        if (parent.GuardSourceId.Length == 0)
            return (true, DispatchSupport.None, "", "", true, null);
        if (parent.GuardSupports == DispatchSupport.None)
            return (false, DispatchSupport.None, parent.GuardSourceId, parent.GuardTargetId, chainAllPossible, null);

        var evidence = _eligibility.GetAccessEvidence(parent.GuardSourceId, parent.GuardTargetId);
        var wanted = expansion.ParentAccess != MemberAccess.None
            ? expansion.ParentAccess
            : SupportsToAccess(parent.GuardSupports);
        var permitting = DispatchSupport.None;
        var mappingSourceId = expansion.Edge.SourceSymbolId;
        var mappingTypeArguments = EdgeMerge.MergeTypeArguments(expansion.Edge.TypeArgumentsJson, null) ?? string.Empty;
        foreach (var support in SupportOrder)
        {
            if ((parent.GuardSupports & support) != 0 &&
                SupportPermits(support, evidence, neighborId, chainAllPossible, wanted,
                    mappingSourceId, mappingTypeArguments))
                permitting |= support;
        }

        if (permitting == DispatchSupport.None)
            return (false, DispatchSupport.None, parent.GuardSourceId, parent.GuardTargetId, chainAllPossible, null);
        (EdgeRecord Edge, MemberAccess ParentAccess)? supportEdge = null;
        if (!parent.IsDispatchSource && _witnesses.TryGetValue(parent, out var parentWitness) &&
            parentWitness.SupportCandidates is { } candidates)
        {
            foreach (var candidate in candidates)
            {
                if ((candidate.Supports & permitting) == DispatchSupport.None)
                    continue;
                supportEdge = (candidate.Edge, candidate.ParentAccess);
                break;
            }
        }
        return (true, permitting, parent.GuardSourceId, parent.GuardTargetId, chainAllPossible, supportEdge);
    }

    private static readonly DispatchSupport[] SupportOrder =
    [
        DispatchSupport.Reference,
        DispatchSupport.Call,
        DispatchSupport.Read,
        DispatchSupport.Write
    ];

    private bool SupportPermits(DispatchSupport support, DispatchEligibility.AccessEvidence evidence,
        string implementationId, bool allowSubtypeWitness, MemberAccess wanted,
        string mappingSourceId, string mappingTypeArguments)
    {
        var edgeKind = support switch
        {
            DispatchSupport.Reference => nameof(EdgeKind.MethodGroupRef),
            DispatchSupport.Call => nameof(EdgeKind.Calls),
            DispatchSupport.Read => nameof(EdgeKind.Reads),
            DispatchSupport.Write => nameof(EdgeKind.Writes),
            _ => string.Empty
        };
        return edgeKind.Length != 0 && Permits(edgeKind, evidence, implementationId, allowSubtypeWitness, wanted,
            mappingSourceId, mappingTypeArguments);
    }

    private static MemberAccess SupportsToAccess(DispatchSupport supports)
    {
        var access = MemberAccess.None;
        if ((supports & DispatchSupport.Read) != 0) access |= MemberAccess.Read;
        if ((supports & DispatchSupport.Write) != 0) access |= MemberAccess.Write;
        return access;
    }

    private static DispatchSupport SupportsFor(string edgeKind, DispatchEligibility.AccessEvidence evidence)
    {
        if (edgeKind == nameof(EdgeKind.MethodGroupRef))
            return evidence.HasMethodGroupRef ? DispatchSupport.Reference : DispatchSupport.None;
        if (edgeKind == nameof(EdgeKind.Calls))
            return evidence.HasCalls ? DispatchSupport.Call : DispatchSupport.None;
        if (edgeKind == nameof(EdgeKind.Reads))
            return evidence.HasReads ? DispatchSupport.Read : DispatchSupport.None;
        if (edgeKind == nameof(EdgeKind.Writes))
            return evidence.HasWrites ? DispatchSupport.Write : DispatchSupport.None;
        if (edgeKind != nameof(EdgeKind.StaticallyCalls))
            return DispatchSupport.None;

        var supports = DispatchSupport.None;
        if (evidence.HasMethodGroupRef) supports |= DispatchSupport.Reference;
        if (evidence.HasCalls) supports |= DispatchSupport.Call;
        if (evidence.HasReads) supports |= DispatchSupport.Read;
        if (evidence.HasWrites) supports |= DispatchSupport.Write;
        return supports;
    }

    private static bool IsAccessKind(string kind) =>
        kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.MethodGroupRef) or nameof(EdgeKind.Reads) or
            nameof(EdgeKind.Writes) or nameof(EdgeKind.StaticallyCalls);

    private string NeighborOf(EdgeRecord edge) => NeighborOf(edge, _direction);

    private static string NeighborOf(EdgeRecord edge, ImpactDirection direction) =>
        direction switch
        {
            ImpactDirection.Downstream => edge.TargetSymbolId,
            ImpactDirection.Upstream => edge.SourceSymbolId,
            _ => throw new InvalidOperationException("Unknown impact direction")
        };
}
