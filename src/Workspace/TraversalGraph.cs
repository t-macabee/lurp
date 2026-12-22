using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class TraversalGraph
{
    private sealed class OwnerEdges
    {
        internal Dictionary<(string Source, string Target, string Kind), List<EdgeRecord>> Rows { get; } = [];
        internal HashSet<string> CompletedKinds { get; } = new(StringComparer.Ordinal);
        internal bool AllKinds { get; set; }
    }

    private sealed class ScopedEvidenceCache
    {
        internal HashSet<string> RootIds { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> SupportingIds { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ScopeIds { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, List<ScopedEvidenceEdge>> ByContributingId { get; } = new(StringComparer.Ordinal);
    }

    private sealed class SharedState(SharedState? symbolFacts = null)
    {
        internal Dictionary<(ImpactDirection Direction, string Owner), OwnerEdges> Owners { get; } = [];
        internal Dictionary<(ImpactDirection Direction, string Owner, string Kind), List<EdgeRecord>> Visible { get; } = [];
        internal Dictionary<(ImpactDirection Direction, string Owner, string Kind), List<EdgeRecord>> GeneratedExcluded { get; } = [];
        internal Dictionary<string, bool> GeneratedOnly { get; } = symbolFacts?.GeneratedOnly ?? new(StringComparer.Ordinal);
        internal Dictionary<string, bool> RecordBoilerplate { get; } = symbolFacts?.RecordBoilerplate ?? new(StringComparer.Ordinal);
        internal Dictionary<string, ScopedEvidenceCache> ScopedEvidence { get; } = new(StringComparer.Ordinal);
    }

    internal sealed record UncertaintyEvidence(
        IReadOnlyList<string> ScopeIds,
        IReadOnlyList<ScopedEvidenceEdge> Edges);

    private static readonly string[] OverridesKind = [nameof(EdgeKind.Overrides)];

    private readonly IEdgeStore _edgeStore;
    private readonly string _snapshotId;
    private readonly SharedState _state;
    private readonly IReadOnlySet<string>? _expansionKinds;
    private readonly DeclarationRequestCache _cache;

    internal TraversalGraph(IEdgeStore store, IDeclarationStore? declarations, string snapshotId, bool includeGenerated = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshotId);
        if (!includeGenerated && declarations == null)
            throw new InvalidOperationException("Excluding generated evidence requires a declaration store.");
        _edgeStore = store;
        _snapshotId = snapshotId;
        _cache = new DeclarationRequestCache(declarations, snapshotId, includeGenerated);
        _state = new SharedState();
        IncludeGenerated = includeGenerated;
        _expansionKinds = null;
    }

    internal TraversalGraph(ContextTierContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _edgeStore = context.EdgeStore;
        _snapshotId = context.SnapshotId;
        _cache = context.Cache;
        _state = new SharedState();
        IncludeGenerated = context.IncludeGenerated;
        _expansionKinds = null;
    }

    private TraversalGraph(TraversalGraph source, IReadOnlySet<string>? expansionKinds, SharedState? state = null)
    {
        _edgeStore = source._edgeStore;
        _snapshotId = source._snapshotId;
        _cache = source._cache;
        _state = state ?? source._state;
        IncludeGenerated = source.IncludeGenerated;
        _expansionKinds = expansionKinds == null ? null : new HashSet<string>(expansionKinds, StringComparer.Ordinal);
    }

    internal bool HasDeclarations => _cache.HasStore;

    internal DeclarationRequestCache RequestCache => _cache;

    internal void PrefetchSymbols(IEnumerable<string> symbolIds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _cache.PrepareSymbols(symbolIds, token);
    }

    internal void PrefetchAccessors(IEnumerable<string> symbolIds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _cache.PrepareAccessors(symbolIds, token);
    }

    internal IReadOnlySet<string> GetGeneratedOnlySymbols(IEnumerable<string> symbolIds, CancellationToken token)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        if (IncludeGenerated || ids.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);
        EnsureGeneratedOnly(ids, token);
        return ids.Where(id => _state.GeneratedOnly.GetValueOrDefault(id)).ToHashSet(StringComparer.Ordinal);
    }

    internal bool IncludeGenerated { get; }

    internal IEdgeStore EdgeStore => _edgeStore;

    internal string SnapshotId => _snapshotId;

    internal TraversalGraph WithExpansionKinds(IReadOnlySet<string>? kinds) => new(this, kinds);

    private TraversalGraph WithSeparateRows() => new(this, _expansionKinds, new SharedState(_state));

    internal (TraversalGraph Graph, long EdgesRead) ReadPartialLevel(IEnumerable<string> ownerIds, ImpactDirection direction,
        IEnumerable<string> kinds, long edgeLimit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(edgeLimit);
        var partial = WithSeparateRows();
        var read = partial.FetchWave(direction, ownerIds.Distinct(StringComparer.Ordinal).ToList(),
            kinds.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, SqliteBinaryComparer.Instance).ToList(),
            token, edgeLimit);
        return (partial, read);
    }

    internal Dictionary<string, List<EdgeRecord>> ReadIncoming(IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadEdges(ownerIds, ImpactDirection.Upstream, kinds, token);

    internal Dictionary<string, List<EdgeRecord>> ReadOutgoing(IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadEdges(ownerIds, ImpactDirection.Downstream, kinds, token);

    internal List<EdgeRecord> ReadIncoming(string ownerId, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadEdges(ownerId, ImpactDirection.Upstream, kinds, token);

    internal List<EdgeRecord> ReadOutgoing(string ownerId, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadEdges(ownerId, ImpactDirection.Downstream, kinds, token);

    internal List<EdgeRecord> ReadEdges(string ownerId, ImpactDirection direction, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadEdges([ownerId], direction, kinds, token)[ownerId];

    internal Dictionary<string, List<EdgeRecord>> ReadEdges(IEnumerable<string> ownerIds, ImpactDirection direction, IReadOnlyCollection<string>? kinds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, SqliteBinaryComparer.Instance).ToList();
        var result = owners.ToDictionary(static owner => owner, static _ => new List<EdgeRecord>(), StringComparer.Ordinal);
        if (owners.Count == 0 || kinds is { Count: 0 })
            return result;

        var requestedKinds = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, SqliteBinaryComparer.Instance).ToList();
        EnsureRaw(direction, owners, requestedKinds, token);
        EnsureVisible(direction, owners, requestedKinds, token);

        foreach (var owner in owners)
        {
            token.ThrowIfCancellationRequested();
            var state = _state.Owners.GetValueOrDefault((direction, owner));
            if (state == null)
                continue;
            var kindsForOwner = requestedKinds ?? state.Rows.Keys
                .Select(static key => key.Kind)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static kind => kind, SqliteBinaryComparer.Instance)
                .ToList();
            foreach (var kind in kindsForOwner)
                if (_state.Visible.TryGetValue((direction, owner, kind), out var rows))
                    result[owner].AddRange(rows);
        }

        return result;
    }

    internal Dictionary<string, List<EdgeRecord>> ReadRawEdges(IEnumerable<string> ownerIds, ImpactDirection direction, IReadOnlyCollection<string>? kinds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, SqliteBinaryComparer.Instance).ToList();
        var result = owners.ToDictionary(static owner => owner, static _ => new List<EdgeRecord>(), StringComparer.Ordinal);
        if (owners.Count == 0 || kinds is { Count: 0 })
            return result;

        var requestedKinds = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, SqliteBinaryComparer.Instance).ToList();
        EnsureRaw(direction, owners, requestedKinds, token);
        foreach (var owner in owners)
        {
            token.ThrowIfCancellationRequested();
            var state = _state.Owners.GetValueOrDefault((direction, owner));
            if (state == null)
                continue;
            var rows = state.Rows.Values.SelectMany(static list => list)
                .Where(edge => requestedKinds == null || requestedKinds.Contains(edge.Kind, StringComparer.Ordinal))
                .OrderBy(static edge => edge, Comparer<EdgeRecord>.Create((left, right) => CompareRelation(left, right, direction)))
                .ToList();
            result[owner].AddRange(rows);
        }
        return result;
    }

    internal UncertaintyEvidence ReadUncertaintyEvidence(string anchorId, IEnumerable<string> rootIds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var roots = rootIds.Distinct(StringComparer.Ordinal).ToList();
        if (!_state.ScopedEvidence.TryGetValue(anchorId, out var cache))
        {
            _state.ScopedEvidence[anchorId] = cache = LoadScopedEvidence(anchorId, roots, token);
        }
        else if (roots.Any(root => !cache.RootIds.Contains(root)))
        {
            var allRoots = cache.RootIds.Concat(roots).Distinct(StringComparer.Ordinal).ToList();
            _state.ScopedEvidence[anchorId] = cache = LoadScopedEvidence(anchorId, allRoots, token);
        }

        var currentScope = new HashSet<string>(StringComparer.Ordinal) { anchorId };
        foreach (var root in roots)
            currentScope.Add(root);
        foreach (var supporting in cache.SupportingIds)
            currentScope.Add(supporting);

        var scopeIds = currentScope.Order(StringComparer.Ordinal).ToList();
        var rows = new List<ScopedEvidenceEdge>();
        var seen = new HashSet<(string Source, string Target, string Kind)>();
        foreach (var scopeId in scopeIds)
        {
            token.ThrowIfCancellationRequested();
            if (!cache.ByContributingId.TryGetValue(scopeId, out var contributed))
                continue;
            foreach (var row in contributed)
                if (seen.Add((row.SourceSymbolId, row.TargetSymbolId, row.Kind)))
                    rows.Add(row);
        }
        return new UncertaintyEvidence(scopeIds, rows);
    }

    private ScopedEvidenceCache LoadScopedEvidence(string anchorId, List<string> roots, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var read = _edgeStore.ReadScopedEvidence(_snapshotId, anchorId, roots, IncludeGenerated, token);
        token.ThrowIfCancellationRequested();
        var cache = new ScopedEvidenceCache();
        foreach (var entry in read.Scope)
        {
            token.ThrowIfCancellationRequested();
            cache.ScopeIds.Add(entry.SymbolId);
            if (entry.IsRoot)
                cache.RootIds.Add(entry.SymbolId);
            if (entry.IsAnchorNeighbor)
                cache.SupportingIds.Add(entry.SymbolId);
        }
        cache.RootIds.Add(anchorId);
        cache.ScopeIds.Add(anchorId);
        foreach (var root in roots)
            cache.RootIds.Add(root);

        foreach (var row in read.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (!IncludeGenerated && row.IsCrossGenerated)
                continue;
            if (!IsQualifyingUncertaintyEdge(row))
                continue;
            AddScopedContribution(cache, row, token);
        }
        return cache;
    }

    private static bool IsQualifyingUncertaintyEdge(ScopedEvidenceEdge row)
    {
        if (row.Kind is nameof(EdgeKind.ReflectionNameCandidate) or nameof(EdgeKind.ReflectionTargetUnknown))
            return true;
        if ((row.Kind is nameof(EdgeKind.RoutesTo) or nameof(EdgeKind.Handles) or nameof(EdgeKind.Registers)) &&
            row.Provenance == Provenance.Convention)
            return true;
        if (row.Kind == nameof(EdgeKind.Registers) && row.Provenance == Provenance.RuntimeUnknown)
            return true;
        if (row.Kind == nameof(EdgeKind.MayDispatchTo) && row.Provenance != Provenance.CompilerProved)
            return true;
        return row.Kind == nameof(EdgeKind.Calls) && row.HasVisibleDispatchTarget;
    }

    private static bool IsIncidentUncertaintyEdge(ScopedEvidenceEdge row) =>
        row.Kind is nameof(EdgeKind.ReflectionNameCandidate) or nameof(EdgeKind.ReflectionTargetUnknown) ||
        ((row.Kind is nameof(EdgeKind.RoutesTo) or nameof(EdgeKind.Handles) or nameof(EdgeKind.Registers)) &&
         row.Provenance == Provenance.Convention) ||
        (row.Kind == nameof(EdgeKind.Registers) && row.Provenance == Provenance.RuntimeUnknown);

    private static void AddScopedContribution(ScopedEvidenceCache cache, ScopedEvidenceEdge row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsIncidentUncertaintyEdge(row))
        {
            AddScopedContribution(cache, row.SourceSymbolId, row);
            if (row.TargetSymbolId != row.SourceSymbolId)
                AddScopedContribution(cache, row.TargetSymbolId, row);
            return;
        }
        AddScopedContribution(cache, row.SourceSymbolId, row);
    }

    private static void AddScopedContribution(ScopedEvidenceCache cache, string scopeId, ScopedEvidenceEdge row)
    {
        if (!cache.ScopeIds.Contains(scopeId))
            return;
        if (!cache.ByContributingId.TryGetValue(scopeId, out var rows))
            cache.ByContributingId[scopeId] = rows = [];
        rows.Add(row);
    }

    internal Dictionary<string, List<EdgeRecord>> ReadRawOutgoing(IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadRawEdges(ownerIds, ImpactDirection.Downstream, kinds, token);

    private void EnsureRaw(ImpactDirection direction, List<string> owners, List<string>? kinds, CancellationToken token)
    {
        var groups = new Dictionary<string, (List<string> Owners, List<string>? Kinds)>(StringComparer.Ordinal);
        foreach (var owner in owners)
        {
            token.ThrowIfCancellationRequested();
            var state = _state.Owners.GetValueOrDefault((direction, owner));
            if (state?.AllKinds == true)
                continue;

            List<string>? missing;
            if (kinds == null)
                missing = null;
            else
            {
                missing = state == null ? kinds : kinds.Where(kind => !state.CompletedKinds.Contains(kind)).ToList();
                if (missing.Count == 0)
                    continue;
            }

            var key = missing == null ? "*" : string.Join('\u001f', missing);
            if (!groups.TryGetValue(key, out var group))
                groups[key] = group = ([], missing);
            group.Owners.Add(owner);
        }

        foreach (var (_, (groupOwners, missingKinds)) in groups)
        {
            token.ThrowIfCancellationRequested();
            FetchWave(direction, groupOwners, missingKinds, token);
        }
    }

    private long FetchWave(ImpactDirection direction, List<string> owners, List<string>? kinds, CancellationToken token,
        long edgeLimit = long.MaxValue)
    {
        var local = new Dictionary<string, List<EdgeRecord>>(StringComparer.Ordinal);
        long read = 0;

        void Collect(IReadOnlyList<EdgePageGroup> groups)
        {
            foreach (var group in groups)
            {
                if (read >= edgeLimit)
                    return;
                if (!local.TryGetValue(group.OwnerId, out var rows))
                    local[group.OwnerId] = rows = [];
                foreach (var edge in group.Edges)
                {
                    token.ThrowIfCancellationRequested();
                    if (read >= edgeLimit)
                        return;
                    rows.Add(edge);
                    read++;
                }
            }
        }

        var boundOwners = owners.OrderBy(static owner => owner, SqliteBinaryComparer.Instance).ToList();
        if (direction == ImpactDirection.Upstream)
        {
            IncomingEdgeContinuation? after = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = _edgeStore.ReadIncomingPage(_snapshotId, boundOwners, kinds, after, token);
                token.ThrowIfCancellationRequested();
                Collect(page.Groups);
                after = page.Next;
            } while (after != null && read < edgeLimit);
        }
        else
        {
            OutgoingEdgeContinuation? after = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = _edgeStore.ReadOutgoingPage(_snapshotId, boundOwners, kinds, after, token);
                token.ThrowIfCancellationRequested();
                Collect(page.Groups);
                after = page.Next;
            } while (after != null && read < edgeLimit);
        }

        token.ThrowIfCancellationRequested();
        foreach (var owner in boundOwners)
        {
            if (!_state.Owners.TryGetValue((direction, owner), out var state))
                _state.Owners[(direction, owner)] = state = new OwnerEdges();
            if (local.TryGetValue(owner, out var rows))
                foreach (var group in rows.GroupBy(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)))
                    state.Rows[group.Key] = group.ToList();
            if (kinds == null)
                state.AllKinds = true;
            else
                foreach (var kind in kinds)
                    state.CompletedKinds.Add(kind);
        }

        return read;
    }

    private void EnsureVisible(ImpactDirection direction, List<string> owners, List<string>? requestedKinds, CancellationToken token)
    {
        var pending = new Dictionary<(ImpactDirection Direction, string Owner, string Kind), List<EdgeRecord>>();
        foreach (var owner in owners)
        {
            token.ThrowIfCancellationRequested();
            var state = _state.Owners.GetValueOrDefault((direction, owner));
            if (state == null)
                continue;
            var kinds = requestedKinds ?? state.Rows.Keys
                .Select(static key => key.Kind)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static kind => kind, SqliteBinaryComparer.Instance)
                .ToList();
            foreach (var kind in kinds)
            {
                var key = (direction, owner, kind);
                if (_state.Visible.ContainsKey(key) || pending.ContainsKey(key))
                    continue;
                var ordered = state.Rows.Values.SelectMany(static list => list)
                    .Where(edge => edge.Kind == kind && RegistrationFacts.IsNeighbor(edge))
                    .OrderBy(static edge => edge, Comparer<EdgeRecord>.Create((left, right) => CompareRelation(left, right, direction)))
                    .ToList();
                pending[key] = ordered;
            }
        }

        if (pending.Count == 0)
            return;

        DropRecordBoilerplate(pending, direction, token);

        if (IncludeGenerated)
        {
            foreach (var (key, value) in pending)
                _state.Visible[key] = value;
            return;
        }

        var results = new Dictionary<(ImpactDirection Direction, string Owner, string Kind), List<EdgeRecord?>>();
        var neighbors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in pending)
        {
            results[key] = new List<EdgeRecord?>(value.Count);
            foreach (var edge in value)
                neighbors.Add(NeighborOf(edge, direction));
        }

        EnsureGeneratedOnly(neighbors, token);
        var needsReselect = new List<EdgeRecord>();
        var reselectTriples = new HashSet<(string Source, string Target, string Kind)>();
        foreach (var (key, value) in pending)
        {
            var result = results[key];
            foreach (var edge in value)
            {
                token.ThrowIfCancellationRequested();
                if (_state.GeneratedOnly[NeighborOf(edge, direction)])
                {
                    result.Add(null);
                    continue;
                }
                if (edge.SourceDocumentPath == null)
                {
                    result.Add(edge.IsCrossGenerated ? null : edge);
                    continue;
                }
                var payloadBearing = edge.TypeArgumentsJson != null || edge.ReceiverTypeConstraintsJson != null;
                if (edge.IsCrossGenerated || payloadBearing)
                {
                    result.Add(edge.IsCrossGenerated ? null : edge);
                    needsReselect.Add(edge);
                    reselectTriples.Add((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind));
                }
                else
                {
                    result.Add(edge);
                }
            }
        }

        if (needsReselect.Count > 0)
        {
            var byTriple = _edgeStore.GetEdgesAtSites(_snapshotId, needsReselect, includeGenerated: false);
            var reselected = new Dictionary<(string Source, string Target, string Kind), EdgeRecord>();
            foreach (var edge in needsReselect)
            {
                var triple = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
                if (reselected.ContainsKey(triple))
                    continue;
                if (byTriple.TryGetValue(triple, out var siteRecords) && siteRecords.Count > 0)
                    reselected[triple] = EdgeMerge.CollapseBatch(siteRecords)[0];
            }
            foreach (var (key, value) in pending)
            {
                var result = results[key];
                for (var index = 0; index < value.Count; index++)
                {
                    var edge = value[index];
                    var triple = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
                    if (!reselectTriples.Contains(triple) ||
                        _state.GeneratedOnly[NeighborOf(edge, direction)])
                        continue;
                    if (reselected.TryGetValue(triple, out var selected))
                        result[index] = selected;
                    else if (edge.IsCrossGenerated)
                        result[index] = null;
                }
            }
        }

        foreach (var (key, result) in results)
        {
            _state.Visible[key] = result.OfType<EdgeRecord>().ToList();
            var excluded = pending[key].Where((_, index) => result[index] == null).ToList();
            if (excluded.Count > 0)
                _state.GeneratedExcluded[key] = excluded;
        }
    }

    internal List<EdgeRecord> GeneratedExcludedEdges(string ownerId, ImpactDirection direction,
        IReadOnlySet<string> kinds, CancellationToken token)
    {
        var result = new List<EdgeRecord>();
        if (IncludeGenerated || _state.GeneratedExcluded.Count == 0)
            return result;

        foreach (var kind in kinds)
            result.AddRange(_state.GeneratedExcluded.GetValueOrDefault((direction, ownerId, kind), []));
        if (direction == ImpactDirection.Upstream && GetAccessorInfo(ownerId, token) is { } accessor)
            foreach (var kind in kinds)
                result.AddRange(_state.GeneratedExcluded.GetValueOrDefault((direction, accessor.AssociatedId, kind), [])
                    .Where(edge => ReachesAccessor(edge, accessor.Role, token)));
        return result;
    }

    private static int CompareRelation(EdgeRecord left, EdgeRecord right, ImpactDirection direction)
    {
        var comparison = direction == ImpactDirection.Upstream
            ? SqliteBinaryComparer.Instance.Compare(left.Kind, right.Kind)
            : SqliteBinaryComparer.Instance.Compare(left.TargetSymbolId, right.TargetSymbolId);
        if (comparison != 0)
            return comparison;
        if (direction == ImpactDirection.Upstream)
            return SqliteBinaryComparer.Instance.Compare(left.SourceSymbolId, right.SourceSymbolId);
        return SqliteBinaryComparer.Instance.Compare(left.Kind, right.Kind);
    }

    internal void PrepareIncomingInherits(IEnumerable<string> typeIds, CancellationToken token)
    {
        ReadEdges(typeIds, ImpactDirection.Upstream, [nameof(EdgeKind.Inherits)], token);
    }

    internal void PrepareDeclaringTypes(IEnumerable<string> memberIds, CancellationToken token)
    {
        ReadEdges(memberIds, ImpactDirection.Upstream, [nameof(EdgeKind.Declares)], token);
    }

    internal void PrepareLevel(IEnumerable<(string SymbolId, MemberAccess Access)> parents,
        ImpactDirection direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var accessById = new Dictionary<string, MemberAccess>(StringComparer.Ordinal);
        var parentOrder = new List<string>();
        foreach (var (symbolId, access) in parents)
        {
            if (!accessById.TryGetValue(symbolId, out var existing))
            {
                parentOrder.Add(symbolId);
                accessById[symbolId] = access;
            }
            else
            {
                accessById[symbolId] = existing | access;
            }
        }

        PrefetchSymbols(parentOrder, token);
        var accessorInfos = new Dictionary<string, (string Role, string AssociatedId, string AssociatedDocId, string Assembly)>();
        var accessorOwners = new List<string>();
        if (direction == ImpactDirection.Downstream)
        {
            foreach (var parentId in parentOrder)
                if (SymbolId.DocCommentIdOf(parentId) is [('P' or 'E'), ':', ..] &&
                    accessById[parentId] != MemberAccess.None)
                    accessorOwners.Add(parentId);
        }
        foreach (var parentId in parentOrder)
            if (GetAccessorInfo(parentId, token) is { } info)
            {
                accessorInfos[parentId] = info;
                accessorOwners.Add(info.AssociatedId);
            }
        if (accessorOwners.Count > 0)
            PrefetchAccessors(accessorOwners, token);

        var owners = new HashSet<string>(parentOrder, StringComparer.Ordinal);
        var directIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parentId in parentOrder)
        {
            if (accessorInfos.TryGetValue(parentId, out var accessor))
            {
                owners.Add(accessor.AssociatedId);
                directIds.Add(accessor.AssociatedId);
            }
            else if (direction == ImpactDirection.Downstream)
            {
                if (!accessorOwners.Contains(parentId, StringComparer.Ordinal))
                    continue;
                var access = accessById[parentId];
                foreach (var (accessorId, role) in GetAccessors(parentId, token))
                {
                    directIds.Add(accessorId);
                    if (MatchingAccess(access, role) != MemberAccess.None)
                        owners.Add(accessorId);
                }
            }
        }

        if (IncludeGenerated)
        {
            ReadEdges(owners, direction, _expansionKinds, token);
            return;
        }

        var rawByOwner = ReadRawEdges(owners, direction, _expansionKinds, token);
        var ensureIds = new HashSet<string>(directIds, StringComparer.Ordinal);
        foreach (var rows in rawByOwner.Values)
            foreach (var edge in rows)
            {
                token.ThrowIfCancellationRequested();
                if (RegistrationFacts.IsNeighbor(edge))
                    ensureIds.Add(NeighborOf(edge, direction));
            }
        EnsureGeneratedOnly(ensureIds, token);
        ReadEdges(owners, direction, _expansionKinds, token);
    }

    private static bool KeepsBoilerplateNeighbors(string kind) =>
        kind is nameof(EdgeKind.Declares) or nameof(EdgeKind.Contains);

    private void EnsureRecordBoilerplate(IEnumerable<string> symbolIds, CancellationToken token)
    {
        if (!_cache.HasStore)
            return;
        var candidates = symbolIds.Distinct(StringComparer.Ordinal)
            .Where(id => !_state.RecordBoilerplate.ContainsKey(id))
            .ToList();
        if (candidates.Count == 0)
            return;
        var boilerplate = _cache.GetSynthesizedRecordBoilerplate(candidates, token);
        foreach (var candidate in candidates)
            _state.RecordBoilerplate[candidate] = boilerplate.Contains(candidate);
    }

    private void DropRecordBoilerplate(
        Dictionary<(ImpactDirection Direction, string Owner, string Kind), List<EdgeRecord>> pending,
        ImpactDirection direction, CancellationToken token)
    {
        if (!_cache.HasStore)
            return;
        var neighbors = pending
            .Where(static pair => !KeepsBoilerplateNeighbors(pair.Key.Kind))
            .SelectMany(static pair => pair.Value)
            .Select(edge => NeighborOf(edge, direction))
            .ToList();
        EnsureRecordBoilerplate(neighbors, token);
        foreach (var key in pending.Keys.ToList())
        {
            if (KeepsBoilerplateNeighbors(key.Kind))
                continue;
            pending[key] = pending[key]
                .Where(edge => !_state.RecordBoilerplate.GetValueOrDefault(NeighborOf(edge, direction)))
                .ToList();
        }
    }

    internal void RemoveRecordBoilerplate(HashSet<string> symbolIds, CancellationToken token)
    {
        EnsureRecordBoilerplate(symbolIds, token);
        symbolIds.RemoveWhere(id => _state.RecordBoilerplate.GetValueOrDefault(id));
    }

    internal void RemoveGeneratedOnly(HashSet<string> symbolIds, CancellationToken token)
    {
        if (IncludeGenerated)
            return;
        EnsureGeneratedOnly(symbolIds, token);
        symbolIds.RemoveWhere(id => _state.GeneratedOnly[id]);
    }

    internal bool IsGeneratedOnly(string symbolId, CancellationToken token)
    {
        if (IncludeGenerated)
            return false;
        token.ThrowIfCancellationRequested();
        EnsureGeneratedOnly([symbolId], token);
        return _state.GeneratedOnly[symbolId];
    }

    private void EnsureGeneratedOnly(IEnumerable<string> symbolIds, CancellationToken token)
    {
        var candidates = new List<string>();
        foreach (var symbolId in symbolIds.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!_state.GeneratedOnly.ContainsKey(symbolId))
                candidates.Add(symbolId);
        }
        if (candidates.Count == 0)
            return;

        var generated = _cache.GetGeneratedOnlySourceSymbolIds(candidates, token);
        foreach (var candidate in candidates)
            _state.GeneratedOnly[candidate] = generated.Contains(candidate);
    }

    internal static string NeighborOf(EdgeRecord edge, ImpactDirection direction) =>
        direction switch
        {
            ImpactDirection.Downstream => edge.TargetSymbolId,
            ImpactDirection.Upstream => edge.SourceSymbolId,
            _ => throw new InvalidOperationException("Unknown impact direction")
        };

    internal List<(string SymbolId, string AccessorKind)> GetAccessors(string symbolId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _cache.GetAccessors(symbolId, token);
    }

    internal HashSet<string> GetAccessorRoles(string memberId, CancellationToken token)
    {
        PrepareAccessorRoles([memberId], token);
        var roles = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { memberId };
        var pending = new Stack<string>([memberId]);
        while (pending.TryPop(out var current))
        {
            foreach (var (_, role) in GetAccessors(current, token))
                roles.Add(role);
            foreach (var edge in ReadRawOutgoing([current], OverridesKind, token)[current])
                if (visited.Add(edge.TargetSymbolId))
                    pending.Push(edge.TargetSymbolId);
        }

        return roles;
    }

    private void PrepareAccessorRoles(IReadOnlyCollection<string> memberIds, CancellationToken token)
    {
        var visited = new HashSet<string>(memberIds, StringComparer.Ordinal);
        var level = visited.ToList();
        while (level.Count > 0)
        {
            PrefetchAccessors(level, token);
            level = ReadRawOutgoing(level, OverridesKind, token).Values
                .SelectMany(static edges => edges)
                .Select(static edge => edge.TargetSymbolId)
                .Where(visited.Add)
                .ToList();
        }
    }

    internal MemberAccess GetPossibleAccess(string memberId, CancellationToken token)
    {
        var roles = GetAccessorRoles(memberId, token);
        return roles.Count == 0
            ? MemberAccess.Read | MemberAccess.Write
            : roles.Aggregate(MemberAccess.None, static (access, role) => access | AccessOfRole(role));
    }

    internal (string Role, string AssociatedId, string AssociatedDocId, string Assembly)? GetAccessorInfo(
        string symbolId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasDeclarations || SymbolId.DocCommentIdOf(symbolId) is not ['M', ':', ..])
            return null;

        var metadata = GetMetadata(symbolId, token);
        var role = SymbolMetadata.GetString(metadata, SymbolMetadataKeys.AccessorKind);
        var associatedDocId = SymbolMetadata.GetString(metadata, SymbolMetadataKeys.AssociatedSymbol);
        if (role == null || associatedDocId == null || !SymbolId.TryParse(symbolId, out var parsed))
            return null;

        return (role, SymbolId.Compose(associatedDocId, parsed.AssemblyIdentity), associatedDocId, parsed.AssemblyIdentity);
    }

    internal bool IsSameMember(string sourceId,
        (string Role, string AssociatedId, string AssociatedDocId, string Assembly) accessor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SymbolId.TryParse(sourceId, out var source) || source.AssemblyIdentity != accessor.Assembly)
            return false;

        return source.DocCommentId == accessor.AssociatedDocId ||
               (source.DocCommentId is ['M', ':', ..] &&
                SymbolMetadata.GetString(GetMetadata(sourceId, token), SymbolMetadataKeys.AssociatedSymbol) == accessor.AssociatedDocId);
    }

    private JsonElement? GetMetadata(string symbolId, CancellationToken token)
    {
        return _cache.GetMetadata(symbolId, token);
    }

    internal bool IsFamilySource(string sourceId, string associatedId, CancellationToken token) =>
        sourceId == associatedId || GetAccessors(associatedId, token).Any(accessor => accessor.SymbolId == sourceId);

    internal List<string> GetDeclaringTypeIds(string memberSymbolId, CancellationToken token) =>
        [.. ReadEdges(memberSymbolId, ImpactDirection.Upstream, [nameof(EdgeKind.Declares)], token)
            .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
            .Select(edge => edge.SourceSymbolId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    internal bool IsInterfaceMember(string symbolId, CancellationToken token)
    {
        if (SymbolId.DocCommentIdOf(symbolId) is not [('M' or 'P' or 'E'), ':', ..])
            return false;

        return GetDeclaringTypeIds(symbolId, token).Any(owner =>
            SymbolId.DocCommentIdOf(owner) is ['T', ':', ..] &&
            SymbolMetadata.GetString(GetMetadata(owner, token), SymbolMetadataKeys.TypeKind) == "Interface");
    }

    internal IEnumerable<ReachabilityWalk.Expansion> Expand(string symbolId, ReachabilityWalk.State state,
        ImpactDirection direction, ReachabilityWalk.Policy policy, CancellationToken token)
    {
        if (direction != ImpactDirection.Upstream || state.PendingImplementationId.Length == 0 ||
            SymbolId.DocCommentIdOf(symbolId) is not [('P' or 'E'), ':', ..] ||
            GetAccessorInfo(state.PendingImplementationId, token) is not { } implementation ||
            !SymbolId.TryParse(symbolId, out var member))
            return ExpandMember(symbolId, state, direction, policy, token);

        foreach (var (accessor, kind) in GetAccessors(symbolId, token))
            if (kind == implementation.Role)
                return ExpandMember(accessor, state, direction, policy, token);

        return GetAccessorRoles(symbolId, token).Contains(implementation.Role)
            ? ExpandAssociatedMember(symbolId,
                (implementation.Role, symbolId, member.DocCommentId, member.AssemblyIdentity), policy, token)
            : ExpandMember(symbolId, state, direction, policy, token);
    }

    private IEnumerable<ReachabilityWalk.Expansion> ExpandMember(string symbolId, ReachabilityWalk.State state,
        ImpactDirection direction, ReachabilityWalk.Policy policy, CancellationToken token)
    {
        var accessorInfo = GetAccessorInfo(symbolId, token);
        if (direction == ImpactDirection.Downstream && state.Access != MemberAccess.None)
            _cache.PrepareAccessors([symbolId], token);
        else if (accessorInfo is { } prefetchInfo)
            _cache.PrepareAccessors([prefetchInfo.AssociatedId], token);
        var edges = ReadEdges(symbolId, direction, _expansionKinds, token);
        if (direction == ImpactDirection.Upstream && accessorInfo != null)
            _cache.PrepareSymbols(edges.Select(static edge => edge.SourceSymbolId), token);

        foreach (var edge in edges)
        {
            if (policy == ReachabilityWalk.Policy.CallerTier && direction == ImpactDirection.Upstream)
            {
                if (edge.SourceSymbolId == symbolId)
                    continue;
                if (accessorInfo is { } info && IsSameMember(edge.SourceSymbolId, info, token))
                    continue;
            }

            yield return new ReachabilityWalk.Expansion(edge);
        }

        if (!HasDeclarations)
            yield break;

        if (direction == ImpactDirection.Downstream && accessorInfo is { } implemented)
        {
            foreach (var edge in ReadAccessorDispatch(implemented, token))
                yield return new ReachabilityWalk.Expansion(edge);
        }
        else if (direction == ImpactDirection.Downstream && state.Access != MemberAccess.None)
        {
            foreach (var (accessor, role) in GetAccessors(symbolId, token))
            {
                if (IsGeneratedOnly(accessor, token))
                    continue;
                var access = MatchingAccess(state.Access, role);
                if (access == MemberAccess.None)
                    continue;

                foreach (var edge in ReadEdges(accessor, direction, _expansionKinds, token))
                    if (edge.TargetSymbolId != symbolId)
                        yield return new ReachabilityWalk.Expansion(edge, access);
            }
        }
        else if (direction == ImpactDirection.Upstream && accessorInfo is { } accessor)
        {
            foreach (var expansion in ExpandAssociatedMember(symbolId, accessor, policy, token))
                yield return expansion;
        }
    }

    private IEnumerable<ReachabilityWalk.Expansion> ExpandAssociatedMember(string symbolId,
        (string Role, string AssociatedId, string AssociatedDocId, string Assembly) accessor,
        ReachabilityWalk.Policy policy, CancellationToken token)
    {
        if (IsGeneratedOnly(accessor.AssociatedId, token))
            yield break;

        var accessorEdges = ReadEdges(accessor.AssociatedId, ImpactDirection.Upstream, _expansionKinds, token);
        _cache.PrepareSymbols(accessorEdges.Select(static edge => edge.SourceSymbolId), token);
        var dispatchSources = accessorEdges
            .Where(static edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))
            .Select(static edge => edge.SourceSymbolId)
            .ToList();
        if (dispatchSources.Count > 0)
            PrepareAccessorRoles(dispatchSources, token);
        foreach (var edge in accessorEdges)
        {
            var inherited = ReachesAccessor(edge, accessor.Role, token);
            if (policy == ReachabilityWalk.Policy.Impact)
            {
                if (edge.SourceSymbolId != symbolId && edge.SourceSymbolId != accessor.AssociatedId &&
                    inherited &&
                    !IsFamilySource(edge.SourceSymbolId, accessor.AssociatedId, token))
                    yield return new ReachabilityWalk.Expansion(edge);
            }
            else if (edge.SourceSymbolId != symbolId &&
                     inherited &&
                     !IsSameMember(edge.SourceSymbolId, accessor, token))
                yield return new ReachabilityWalk.Expansion(edge);
        }
    }

    private bool ReachesAccessor(EdgeRecord edge, string role, CancellationToken token) =>
        edge.Kind == nameof(EdgeKind.MayDispatchTo)
            ? GetAccessorRoles(edge.SourceSymbolId, token).Contains(role)
            : AccessorEdges.Inherits(role, edge.Kind);

    private IEnumerable<EdgeRecord> ReadAccessorDispatch(
        (string Role, string AssociatedId, string AssociatedDocId, string Assembly) accessor, CancellationToken token)
    {
        if (IsGeneratedOnly(accessor.AssociatedId, token))
            yield break;

        var mappings = ReadEdges(accessor.AssociatedId, ImpactDirection.Downstream, _expansionKinds, token)
            .Where(static edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))
            .ToList();
        if (mappings.Count == 0)
            yield break;

        _cache.PrepareAccessors([.. mappings.Select(static edge => edge.TargetSymbolId)], token);
        foreach (var edge in mappings)
            if (GetAccessors(edge.TargetSymbolId, token).Any(target => target.AccessorKind == accessor.Role))
                yield return edge;
    }

    internal static MemberAccess AccessOfRole(string role) =>
        MatchingAccess(MemberAccess.Read | MemberAccess.Write, role);

    private static MemberAccess MatchingAccess(MemberAccess access, string role)
    {
        if ((access & MemberAccess.Read) != 0 && AccessorEdges.Inherits(role, nameof(EdgeKind.Reads)))
            return MemberAccess.Read;
        if ((access & MemberAccess.Write) != 0 && AccessorEdges.Inherits(role, nameof(EdgeKind.Writes)))
            return MemberAccess.Write;
        return MemberAccess.None;
    }
}
