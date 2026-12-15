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

        if (!graph.IncludeGenerated)
            additional.RemoveWhere(id => graph.IsGeneratedOnly(id, token));

        var seeds = new List<string>(additional.Count + 1) { anchorId };
        seeds.AddRange(additional.Order(StringComparer.Ordinal));
        return seeds;
    }
}

internal sealed class ReachabilityWalk
{
    internal enum Policy { Impact, CallerTier }

    internal enum GuardKind { None, Call, Access, MethodGroupRef, MarkerOnly }

    internal readonly record struct State(string SymbolId, MemberAccess Access = MemberAccess.None,
        bool IsDispatchSource = false, GuardKind DispatchGuardKind = GuardKind.None,
        string GuardSourceId = "", string GuardTargetId = "", MemberAccess GuardAccess = MemberAccess.None,
        bool ChainAllPossible = true, string PendingImplementationId = "", bool PendingAllPossible = true);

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

    private readonly record struct SupportAssessment(Expansion Expansion, bool Permits, State ResultState);

    private readonly TraversalGraph _graph;
    private readonly string _anchorId;
    private readonly ImpactDirection _direction;
    private readonly IReadOnlySet<string>? _kinds;
    private readonly HashSet<string>? _provenance;
    private readonly Policy _policy;
    private readonly CancellationToken _token;
    private readonly DispatchEligibility _eligibility;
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
        LegalExpansions(state)
            .GroupBy(expansion => NeighborOf(expansion.Edge), StringComparer.Ordinal)
            .Any(group =>
            {
                var neighborId = group.Key;
                return !witnessSymbols.Contains(neighborId) && !_seedIds.Contains(neighborId) &&
                       group.Any(expansion => Assess(state, expansion, neighborId, MemberAccess.None).Permits);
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
                     .ThenBy(state => state.IsDispatchSource)
                     .ThenBy(state => state.DispatchGuardKind)
                     .ThenBy(state => state.GuardSourceId, StringComparer.Ordinal)
                     .ThenBy(state => state.GuardTargetId, StringComparer.Ordinal)
                     .ThenBy(state => state.GuardAccess)
                     .ThenBy(state => state.PendingImplementationId, StringComparer.Ordinal)
                     .ThenBy(state => state.ChainAllPossible)
                     .ThenBy(state => state.PendingAllPossible))
        {
            _token.ThrowIfCancellationRequested();
            var expansions = LegalExpansions(parent);
            expansions.Sort((left, right) =>
            {
                var order = CompareForExpansion(left.Edge, right.Edge, _direction);
                return order != 0 ? order : left.ParentAccess.CompareTo(right.ParentAccess);
            });

            var parentWitness = _witnesses.GetValueOrDefault(parent);
            foreach (var group in expansions.GroupBy(expansion => NeighborOf(expansion.Edge), StringComparer.Ordinal))
            {
                var neighborId = group.Key;
                if (neighborId == parent.SymbolId || _seedIds.Contains(neighborId))
                    continue;

                var groupList = group.ToList();
                var resultAccess = MemberAccess.None;
                Expansion? read = null;
                Expansion? write = null;
                if (_policy == Policy.Impact && _direction == ImpactDirection.Downstream && _graph.HasDeclarations &&
                    SymbolId.DocCommentIdOf(neighborId) is [('P' or 'E'), ':', ..])
                {
                    foreach (var expansion in groupList)
                    {
                        if (expansion.Edge.Kind == nameof(EdgeKind.Reads))
                            read ??= expansion;
                        else if (expansion.Edge.Kind == nameof(EdgeKind.Writes))
                            write ??= expansion;
                    }

                    if (read.HasValue) resultAccess |= MemberAccess.Read;
                    if (write.HasValue) resultAccess |= MemberAccess.Write;
                }

                var permitting = new List<SupportAssessment>();
                foreach (var expansion in groupList)
                {
                    var assessment = Assess(parent, expansion, neighborId, resultAccess);
                    if (assessment.Permits)
                        permitting.Add(assessment);
                }

                if (permitting.Count == 0)
                    continue;

                var chosen = permitting[0];
                Witness witness;
                if (_policy == Policy.Impact)
                {
                    witness = new Witness(parent, chosen.Expansion.Edge, chosen.Expansion.ParentAccess,
                        read is { } readEdge ? (readEdge.Edge, readEdge.ParentAccess) : null,
                        write is { } writeEdge ? (writeEdge.Edge, writeEdge.ParentAccess) : null);
                }
                else
                {
                    witness = CallerWitness(parent, parentWitness, chosen.Expansion);
                    foreach (var assessment in permitting.Skip(1))
                    {
                        var candidate = CallerWitness(parent, parentWitness, assessment.Expansion);
                        if (Compare(candidate, witness) < 0)
                        {
                            chosen = assessment;
                            witness = candidate;
                        }
                    }
                }

                var state = chosen.ResultState;
                if (_depthByState.TryGetValue(state, out var existingDepth))
                {
                    if (existingDepth == targetDepth)
                    {
                        if (_policy == Policy.Impact)
                            _pathCounts[state] = SaturatingAdd(_pathCounts[state], _pathCounts[parent]);
                        else if (Compare(witness, _witnesses[state]) < 0)
                            _witnesses[state] = witness;
                    }
                    continue;
                }

                _depthByState[state] = targetDepth;
                _witnesses[state] = witness;
                _pathCounts[state] = _pathCounts[parent];
                _coverage.TryAdd(neighborId, targetDepth);
                next.Add(state);
            }
        }

        return next;
    }

    private static Witness CallerWitness(State parent, Witness? parentWitness, Expansion expansion)
    {
        var isDispatch = expansion.Edge.Kind == nameof(EdgeKind.MayDispatchTo);
        return new Witness(parent, expansion.Edge, expansion.ParentAccess,
            Dispatch: isDispatch ? expansion.Edge : parentWitness?.Dispatch,
            HasFrameworkEdge: (!isDispatch && expansion.Edge.Provenance == Provenance.FrameworkDerived) ||
                              parentWitness?.HasFrameworkEdge == true);
    }

    private SupportAssessment Assess(State parent, Expansion expansion, string neighborId, MemberAccess resultAccess)
    {
        var edge = expansion.Edge;
        var isMapping = edge.Kind == nameof(EdgeKind.MayDispatchTo);

        if (_direction == ImpactDirection.Downstream)
        {
            if (isMapping)
            {
                var (permits, guardKind, guardSource, guardTarget, guardAccess, chainAllPossible) =
                    AssessDownstreamMapping(parent, expansion, neighborId);
                var result = new State(neighborId, resultAccess, IsDispatchSource: true,
                    DispatchGuardKind: guardKind, GuardSourceId: guardSource, GuardTargetId: guardTarget,
                    GuardAccess: guardAccess, ChainAllPossible: chainAllPossible);
                return new SupportAssessment(expansion, permits, result);
            }

            if (IsAccessKind(edge.Kind))
            {
                var evidence = _eligibility.GetAccessEvidence(edge.SourceSymbolId, edge.TargetSymbolId);
                var (guardKind, guardAccess) = GuardFromEvidence(evidence);
                var result = new State(neighborId, resultAccess, DispatchGuardKind: guardKind,
                    GuardSourceId: evidence.SourceId, GuardTargetId: evidence.TargetId, GuardAccess: guardAccess);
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
            return new SupportAssessment(expansion, true,
                new State(neighborId, resultAccess, IsDispatchSource: true,
                    PendingImplementationId: pending, PendingAllPossible: pendingAllPossible));
        }

        if (IsAccessKind(edge.Kind))
        {
            if (parent.PendingImplementationId.Length == 0)
                return new SupportAssessment(expansion, true, new State(neighborId, resultAccess));

            var evidence = _eligibility.GetAccessEvidence(edge.SourceSymbolId, edge.TargetSymbolId);
            var implementationId = parent.PendingImplementationId;
            var allowSubtype = parent.PendingAllPossible;
            bool permits;
            if (edge.Kind == nameof(EdgeKind.MethodGroupRef))
                permits = true;
            else if (edge.Kind == nameof(EdgeKind.Calls))
                permits = _eligibility.IsCallEligible(evidence, implementationId, allowSubtype);
            else if (edge.Kind == nameof(EdgeKind.Reads))
                permits = _eligibility.IsAccessEligible(evidence, MemberAccess.Read, implementationId, allowSubtype);
            else if (edge.Kind == nameof(EdgeKind.Writes))
                permits = _eligibility.IsAccessEligible(evidence, MemberAccess.Write, implementationId, allowSubtype);
            else
                permits = evidence.HasMethodGroupRef ||
                          (evidence.HasCalls && _eligibility.IsCallEligible(evidence, implementationId, allowSubtype)) ||
                          (evidence.HasReads && _eligibility.IsAccessEligible(evidence, MemberAccess.Read, implementationId, allowSubtype)) ||
                          (evidence.HasWrites && _eligibility.IsAccessEligible(evidence, MemberAccess.Write, implementationId, allowSubtype));
            return new SupportAssessment(expansion, permits, new State(neighborId, resultAccess));
        }

        return new SupportAssessment(expansion, true, new State(neighborId, resultAccess));
    }

    private (bool Permits, GuardKind Kind, string Source, string Target, MemberAccess Access, bool ChainAllPossible)
        AssessDownstreamMapping(State parent, Expansion expansion, string neighborId)
    {
        var chainAllPossible = parent.ChainAllPossible && expansion.Edge.Provenance == Provenance.Possible;
        switch (parent.DispatchGuardKind)
        {
            case GuardKind.None:
                return (true, GuardKind.None, "", "", MemberAccess.None, true);
            case GuardKind.MethodGroupRef:
                return (true, GuardKind.MethodGroupRef, parent.GuardSourceId, parent.GuardTargetId,
                    parent.GuardAccess, chainAllPossible);
            case GuardKind.MarkerOnly:
                return (false, GuardKind.MarkerOnly, parent.GuardSourceId, parent.GuardTargetId,
                    parent.GuardAccess, chainAllPossible);
            case GuardKind.Call:
            {
                var evidence = _eligibility.GetAccessEvidence(parent.GuardSourceId, parent.GuardTargetId);
                var permits = _eligibility.IsCallEligible(evidence, neighborId, chainAllPossible);
                return (permits, GuardKind.Call, parent.GuardSourceId, parent.GuardTargetId,
                    MemberAccess.None, chainAllPossible);
            }
            default:
            {
                var evidence = _eligibility.GetAccessEvidence(parent.GuardSourceId, parent.GuardTargetId);
                var wanted = expansion.ParentAccess != MemberAccess.None ? expansion.ParentAccess : parent.GuardAccess;
                var allowed = MemberAccess.None;
                if ((wanted & MemberAccess.Read) != 0 &&
                    _eligibility.IsAccessEligible(evidence, MemberAccess.Read, neighborId, chainAllPossible))
                    allowed |= MemberAccess.Read;
                if ((wanted & MemberAccess.Write) != 0 &&
                    _eligibility.IsAccessEligible(evidence, MemberAccess.Write, neighborId, chainAllPossible))
                    allowed |= MemberAccess.Write;
                return (allowed != MemberAccess.None, GuardKind.Access, parent.GuardSourceId, parent.GuardTargetId,
                    allowed, chainAllPossible);
            }
        }
    }

    private static (GuardKind Kind, MemberAccess Access) GuardFromEvidence(DispatchEligibility.AccessEvidence evidence)
    {
        if (evidence.HasReads || evidence.HasWrites)
        {
            var access = MemberAccess.None;
            if (evidence.HasReads) access |= MemberAccess.Read;
            if (evidence.HasWrites) access |= MemberAccess.Write;
            return (GuardKind.Access, access);
        }

        if (evidence.HasCalls)
            return (GuardKind.Call, MemberAccess.None);
        if (evidence.HasMethodGroupRef)
            return (GuardKind.MethodGroupRef, MemberAccess.None);
        return (GuardKind.MarkerOnly, MemberAccess.None);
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
