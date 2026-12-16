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

    private sealed class SharedState
    {
        internal Dictionary<(ImpactDirection Direction, string Owner), OwnerEdges> Owners { get; } = [];
        internal Dictionary<(ImpactDirection Direction, string Owner, string Kind), List<EdgeRecord>> Visible { get; } = [];
        internal Dictionary<string, bool> GeneratedOnly { get; } = new(StringComparer.Ordinal);
    }

    private readonly Func<string, List<(string SymbolId, string AccessorKind)>> _accessors;
    private readonly Func<string, JsonElement?> _metadata;
    private readonly Dictionary<string, JsonElement?> _metadataCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>> _accessorCache = new(StringComparer.Ordinal);
    private readonly IDeclarationStore? _declarations;
    private readonly IEdgeStore _edgeStore;
    private readonly string _snapshotId;
    private readonly SharedState _state;
    private readonly IReadOnlySet<string>? _expansionKinds;

    internal TraversalGraph(IEdgeStore store, IDeclarationStore? declarations, string snapshotId, bool includeGenerated = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshotId);
        if (!includeGenerated && declarations == null)
            throw new InvalidOperationException("Excluding generated evidence requires a declaration store.");
        _edgeStore = store;
        _declarations = declarations;
        _snapshotId = snapshotId;
        _accessors = id => declarations?.GetAccessorsForSymbol(snapshotId, id) ?? [];
        _metadata = id => SymbolMetadata.Parse(declarations?.GetSymbolInfo(id, snapshotId)?.MetadataJson, id);
        _state = new SharedState();
        HasDeclarations = declarations != null;
        IncludeGenerated = includeGenerated;
        _expansionKinds = null;
    }

    internal TraversalGraph(ContextTierContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _edgeStore = context.EdgeStore;
        _declarations = context.DeclarationStore;
        _snapshotId = context.SnapshotId;
        _accessors = context.GetAccessors;
        _metadata = context.GetSymbolMetadata;
        _state = new SharedState();
        HasDeclarations = true;
        IncludeGenerated = context.IncludeGenerated;
        _expansionKinds = null;
    }

    private TraversalGraph(TraversalGraph source, IReadOnlySet<string>? expansionKinds)
    {
        _edgeStore = source._edgeStore;
        _declarations = source._declarations;
        _snapshotId = source._snapshotId;
        _accessors = source._accessors;
        _metadata = source._metadata;
        _metadataCache = source._metadataCache;
        _accessorCache = source._accessorCache;
        _state = source._state;
        HasDeclarations = source.HasDeclarations;
        IncludeGenerated = source.IncludeGenerated;
        _expansionKinds = expansionKinds == null ? null : new HashSet<string>(expansionKinds, StringComparer.Ordinal);
    }

    internal bool HasDeclarations { get; }

    internal bool IncludeGenerated { get; }

    internal IEdgeStore EdgeStore => _edgeStore;

    internal string SnapshotId => _snapshotId;

    internal TraversalGraph WithExpansionKinds(IReadOnlySet<string>? kinds) => new(this, kinds);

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

    internal Dictionary<string, List<EdgeRecord>> ReadRawIncoming(IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadRawEdges(ownerIds, ImpactDirection.Upstream, kinds, token);

    internal Dictionary<string, List<EdgeRecord>> ReadRawOutgoing(IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadRawEdges(ownerIds, ImpactDirection.Downstream, kinds, token);

    internal List<EdgeRecord> ReadRawIncoming(string ownerId, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadRawEdges([ownerId], ImpactDirection.Upstream, kinds, token)[ownerId];

    internal List<EdgeRecord> ReadRawOutgoing(string ownerId, IReadOnlyCollection<string>? kinds, CancellationToken token) =>
        ReadRawEdges([ownerId], ImpactDirection.Downstream, kinds, token)[ownerId];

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

    private void FetchWave(ImpactDirection direction, List<string> owners, List<string>? kinds, CancellationToken token)
    {
        var local = new Dictionary<string, List<EdgeRecord>>(StringComparer.Ordinal);
        var boundOwners = owners.OrderBy(static owner => owner, SqliteBinaryComparer.Instance).ToList();
        if (direction == ImpactDirection.Upstream)
        {
            IncomingEdgeContinuation? after = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = _edgeStore.ReadIncomingPage(_snapshotId, boundOwners, kinds, after, token);
                token.ThrowIfCancellationRequested();
                foreach (var group in page.Groups)
                {
                    if (!local.TryGetValue(group.OwnerId, out var rows))
                        local[group.OwnerId] = rows = [];
                    foreach (var edge in group.Edges)
                    {
                        token.ThrowIfCancellationRequested();
                        rows.Add(edge);
                    }
                }
                after = page.Next;
            } while (after != null);
        }
        else
        {
            OutgoingEdgeContinuation? after = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = _edgeStore.ReadOutgoingPage(_snapshotId, boundOwners, kinds, after, token);
                token.ThrowIfCancellationRequested();
                foreach (var group in page.Groups)
                {
                    if (!local.TryGetValue(group.OwnerId, out var rows))
                        local[group.OwnerId] = rows = [];
                    foreach (var edge in group.Edges)
                    {
                        token.ThrowIfCancellationRequested();
                        rows.Add(edge);
                    }
                }
                after = page.Next;
            } while (after != null);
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
                    .Where(edge => edge.Kind == kind)
                    .OrderBy(static edge => edge, Comparer<EdgeRecord>.Create((left, right) => CompareRelation(left, right, direction)))
                    .ToList();
                pending[key] = ordered;
            }
        }

        if (pending.Count == 0)
            return;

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
                if (edge.IsCrossGenerated)
                {
                    result.Add(null);
                    needsReselect.Add(edge);
                }
                else
                {
                    result.Add(edge);
                }
            }
        }

        if (needsReselect.Count > 0)
        {
            var byTriple = _edgeStore.GetNonGeneratedEdgesAtSites(_snapshotId, needsReselect);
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
                    if (result[index] != null)
                        continue;
                    var edge = value[index];
                    if (edge.SourceDocumentPath != null && edge.IsCrossGenerated &&
                        !_state.GeneratedOnly[NeighborOf(edge, direction)] &&
                        reselected.TryGetValue((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), out var selected))
                        result[index] = selected;
                }
            }
        }

        foreach (var (key, result) in results)
            _state.Visible[key] = result.OfType<EdgeRecord>().ToList();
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

    internal void PrepareAssignability(IEnumerable<string> typeIds, CancellationToken token)
    {
        ReadEdges(typeIds, ImpactDirection.Downstream, [nameof(EdgeKind.Implements), nameof(EdgeKind.Inherits)], token);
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

        var owners = new HashSet<string>(parentOrder, StringComparer.Ordinal);
        var directIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parentId in parentOrder)
        {
            if (direction == ImpactDirection.Downstream)
            {
                if (SymbolId.DocCommentIdOf(parentId) is not [('P' or 'E'), ':', ..])
                    continue;
                var access = accessById[parentId];
                if (access == MemberAccess.None)
                    continue;
                foreach (var (accessorId, role) in GetAccessors(parentId, token))
                {
                    directIds.Add(accessorId);
                    if (MatchingAccess(access, role) != MemberAccess.None)
                        owners.Add(accessorId);
                }
            }
            else if (GetAccessorInfo(parentId, token) is { } accessor)
            {
                owners.Add(accessor.AssociatedId);
                directIds.Add(accessor.AssociatedId);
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
                ensureIds.Add(NeighborOf(edge, direction));
            }
        EnsureGeneratedOnly(ensureIds, token);
        ReadEdges(owners, direction, _expansionKinds, token);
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

        var generated = _declarations!.GetGeneratedOnlySourceSymbolIds(_snapshotId, candidates);
        foreach (var candidate in candidates)
            _state.GeneratedOnly[candidate] = generated.Contains(candidate);
    }

    private static string NeighborOf(EdgeRecord edge, ImpactDirection direction) =>
        direction switch
        {
            ImpactDirection.Downstream => edge.TargetSymbolId,
            ImpactDirection.Upstream => edge.SourceSymbolId,
            _ => throw new InvalidOperationException("Unknown impact direction")
        };

    internal List<(string SymbolId, string AccessorKind)> GetAccessors(string symbolId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_accessorCache.TryGetValue(symbolId, out var accessors))
            _accessorCache[symbolId] = accessors = _accessors(symbolId);
        return accessors;
    }

    internal (string Role, string AssociatedId, string AssociatedDocId, string Assembly)? GetAccessorInfo(
        string symbolId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasDeclarations || SymbolId.DocCommentIdOf(symbolId) is not ['M', ':', ..])
            return null;

        var metadata = GetMetadata(symbolId);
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
                SymbolMetadata.GetString(GetMetadata(sourceId), SymbolMetadataKeys.AssociatedSymbol) == accessor.AssociatedDocId);
    }

    private JsonElement? GetMetadata(string symbolId)
    {
        if (!_metadataCache.TryGetValue(symbolId, out var metadata))
            _metadataCache[symbolId] = metadata = _metadata(symbolId);
        return metadata;
    }

    internal bool IsFamilySource(string sourceId, string associatedId, CancellationToken token) =>
        sourceId == associatedId || GetAccessors(associatedId, token).Any(accessor => accessor.SymbolId == sourceId);

    internal List<string> GetDeclaringTypeIds(string memberSymbolId, CancellationToken token) =>
        [.. ReadEdges(memberSymbolId, ImpactDirection.Upstream, [nameof(EdgeKind.Declares)], token)
            .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
            .Select(edge => edge.SourceSymbolId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    internal List<EdgeRecord> GetMayDispatchEdges(string symbolId, CancellationToken token) =>
        ReadEdges(symbolId, ImpactDirection.Downstream, [nameof(EdgeKind.MayDispatchTo)], token);

    internal IEnumerable<ReachabilityWalk.Expansion> Expand(string symbolId, ReachabilityWalk.State state,
        ImpactDirection direction, ReachabilityWalk.Policy policy, CancellationToken token)
    {
        var accessorInfo = direction == ImpactDirection.Upstream ? GetAccessorInfo(symbolId, token) : null;

        foreach (var edge in ReadEdges(symbolId, direction, _expansionKinds, token))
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

        if (direction == ImpactDirection.Downstream && state.Access != MemberAccess.None)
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
        else if (direction == ImpactDirection.Upstream && accessorInfo is { } accessor &&
                 !IsGeneratedOnly(accessor.AssociatedId, token))
        {
            foreach (var edge in ReadEdges(accessor.AssociatedId, direction, _expansionKinds, token))
            {
                if (policy == ReachabilityWalk.Policy.Impact)
                {
                    if (edge.SourceSymbolId != symbolId && edge.SourceSymbolId != accessor.AssociatedId &&
                        AccessorEdges.Inherits(accessor.Role, edge.Kind) &&
                        !IsFamilySource(edge.SourceSymbolId, accessor.AssociatedId, token))
                        yield return new ReachabilityWalk.Expansion(edge);
                }
                else if (edge.SourceSymbolId != symbolId &&
                         AccessorEdges.Inherits(accessor.Role, edge.Kind) &&
                         !IsSameMember(edge.SourceSymbolId, accessor, token))
                    yield return new ReachabilityWalk.Expansion(edge);
            }
        }
    }

    private static MemberAccess MatchingAccess(MemberAccess access, string role)
    {
        if ((access & MemberAccess.Read) != 0 && AccessorEdges.Inherits(role, nameof(EdgeKind.Reads)))
            return MemberAccess.Read;
        if ((access & MemberAccess.Write) != 0 && AccessorEdges.Inherits(role, nameof(EdgeKind.Writes)))
            return MemberAccess.Write;
        return MemberAccess.None;
    }

    internal static bool IsAccess(EdgeRecord edge) =>
        edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Constructs) or nameof(EdgeKind.MethodGroupRef) or
            nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes);
}
