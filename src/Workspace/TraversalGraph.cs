using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class TraversalGraph
{
    private readonly Func<string, ImpactDirection, List<EdgeRecord>> _edges;
    private readonly Func<string, List<(string SymbolId, string AccessorKind)>> _accessors;
    private readonly Func<string, JsonElement?> _metadata;
    private readonly Dictionary<(ImpactDirection Direction, string SymbolId), List<EdgeRecord>> _edgeCache = [];
    private readonly Dictionary<string, JsonElement?> _metadataCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>>? _accessorCache;
    private readonly Dictionary<string, bool> _generatedOnly = new(StringComparer.Ordinal);
    private readonly IDeclarationStore? _declarations;
    private readonly IEdgeStore? _edgeStore;
    private readonly string _snapshotId;

    internal TraversalGraph(IEdgeStore store, IDeclarationStore? declarations, string snapshotId, bool includeGenerated = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshotId);
        if (!includeGenerated && declarations == null)
            throw new InvalidOperationException("Excluding generated evidence requires a declaration store.");
        _accessorCache = new Dictionary<string, List<(string SymbolId, string AccessorKind)>>(StringComparer.Ordinal);
        _edges = (id, direction) => direction switch
        {
            ImpactDirection.Downstream => store.GetOutgoingEdges(snapshotId, id),
            ImpactDirection.Upstream => store.GetIncomingEdges(snapshotId, id),
            _ => throw new InvalidOperationException("Unknown impact direction")
        };
        _accessors = id => declarations?.GetAccessorsForSymbol(snapshotId, id) ?? [];
        _metadata = id => SymbolMetadata.Parse(declarations?.GetSymbolInfo(id, snapshotId)?.MetadataJson, id);
        HasDeclarations = declarations != null;
        IncludeGenerated = includeGenerated;
        _declarations = declarations;
        _edgeStore = store;
        _snapshotId = snapshotId;
    }

    internal TraversalGraph(ContextTierContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _edges = (id, direction) => direction switch
        {
            ImpactDirection.Downstream => context.GetOutgoingEdges(id),
            ImpactDirection.Upstream => context.GetIncomingEdges(id),
            _ => throw new InvalidOperationException("Unknown impact direction")
        };
        _accessors = context.GetAccessors;
        _metadata = context.GetSymbolMetadata;
        HasDeclarations = true;
        IncludeGenerated = context.IncludeGenerated;
        _declarations = context.DeclarationStore;
        _edgeStore = context.EdgeStore;
        _snapshotId = context.SnapshotId;
    }

    internal bool HasDeclarations { get; }

    internal bool IncludeGenerated { get; }

    internal List<EdgeRecord> GetEdges(string symbolId, ImpactDirection direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = (direction, symbolId);
        if (!_edgeCache.TryGetValue(key, out var edges))
        {
            var raw = _edges(symbolId, direction);
            _edgeCache[key] = edges = IncludeGenerated ? raw : FilterVisible(raw, direction, token);
        }
        return edges;
    }

    internal void PrepareLevel(IEnumerable<(string SymbolId, MemberAccess Access)> parents,
        ImpactDirection direction, CancellationToken token)
    {
        if (IncludeGenerated)
            return;
        token.ThrowIfCancellationRequested();
        var rawByKey = new Dictionary<(ImpactDirection Direction, string SymbolId), List<EdgeRecord>>();
        var visibleIds = new HashSet<string>(StringComparer.Ordinal);

        void Raw(string symbolId)
        {
            token.ThrowIfCancellationRequested();
            var key = (direction, symbolId);
            if (_edgeCache.ContainsKey(key) || rawByKey.ContainsKey(key))
                return;
            var raw = _edges(symbolId, direction);
            rawByKey[key] = raw;
            foreach (var edge in raw)
                visibleIds.Add(NeighborOf(edge, direction));
        }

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

        foreach (var parentId in parentOrder)
        {
            Raw(parentId);
            if (direction == ImpactDirection.Downstream)
            {
                if (SymbolId.DocCommentIdOf(parentId) is not [('P' or 'E'), ':', ..])
                    continue;
                var access = accessById[parentId];
                if (access == MemberAccess.None)
                    continue;
                foreach (var (accessorId, role) in GetAccessors(parentId, token))
                {
                    visibleIds.Add(accessorId);
                    if (MatchingAccess(access, role) != MemberAccess.None)
                        Raw(accessorId);
                }
            }
            else if (GetAccessorInfo(parentId, token) is { } accessor)
            {
                visibleIds.Add(accessor.AssociatedId);
                Raw(accessor.AssociatedId);
            }
        }

        EnsureGeneratedOnly(visibleIds, token);
        foreach (var (key, raw) in rawByKey)
        {
            token.ThrowIfCancellationRequested();
            _edgeCache[key] = FilterVisible(raw, direction, token);
        }
    }

    internal void RemoveGeneratedOnly(HashSet<string> symbolIds, CancellationToken token)
    {
        if (IncludeGenerated)
            return;
        EnsureGeneratedOnly(symbolIds, token);
        symbolIds.RemoveWhere(id => _generatedOnly[id]);
    }

    internal List<EdgeRecord> FilterVisibleEdges(List<EdgeRecord> raw, ImpactDirection direction, CancellationToken token) =>
        IncludeGenerated ? raw : FilterVisible(raw, direction, token);

    internal bool IsGeneratedOnly(string symbolId, CancellationToken token)
    {
        if (IncludeGenerated)
            return false;
        token.ThrowIfCancellationRequested();
        EnsureGeneratedOnly([symbolId], token);
        return _generatedOnly[symbolId];
    }

    private void EnsureGeneratedOnly(IEnumerable<string> symbolIds, CancellationToken token)
    {
        var candidates = new List<string>();
        foreach (var symbolId in symbolIds.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!_generatedOnly.ContainsKey(symbolId))
                candidates.Add(symbolId);
        }
        if (candidates.Count == 0)
            return;

        var generated = _declarations!.GetGeneratedOnlySourceSymbolIds(_snapshotId, candidates);
        foreach (var candidate in candidates)
            _generatedOnly[candidate] = generated.Contains(candidate);
    }

    private List<EdgeRecord> FilterVisible(List<EdgeRecord> raw, ImpactDirection direction, CancellationToken token)
    {
        if (raw.Count == 0)
            return raw;

        EnsureGeneratedOnly(raw.Select(edge => NeighborOf(edge, direction)), token);

        var result = new List<EdgeRecord?>(raw.Count);
        var needsReselect = new List<EdgeRecord>();
        foreach (var edge in raw)
        {
            token.ThrowIfCancellationRequested();
            if (_generatedOnly[NeighborOf(edge, direction)])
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

        if (needsReselect.Count > 0)
        {
            var byTriple = _edgeStore!.GetNonGeneratedEdgesAtSites(_snapshotId, needsReselect);
            var reselected = new Dictionary<(string Source, string Target, string Kind), EdgeRecord>();
            foreach (var edge in needsReselect)
            {
                var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
                if (reselected.ContainsKey(key))
                    continue;
                if (byTriple.TryGetValue(key, out var siteRecords) && siteRecords.Count > 0)
                    reselected[key] = EdgeMerge.CollapseBatch(siteRecords)[0];
            }
            for (var index = 0; index < raw.Count; index++)
            {
                if (result[index] != null)
                    continue;
                var edge = raw[index];
                if (edge.SourceDocumentPath != null && edge.IsCrossGenerated &&
                    !_generatedOnly[NeighborOf(edge, direction)] &&
                    reselected.TryGetValue((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), out var selected))
                    result[index] = selected;
            }
        }

        return [.. result.OfType<EdgeRecord>()];
    }

    private static string NeighborOf(EdgeRecord edge, ImpactDirection direction) =>
        direction switch
        {
            ImpactDirection.Downstream => edge.TargetSymbolId,
            ImpactDirection.Upstream => edge.SourceSymbolId,
            _ => throw new InvalidOperationException("Unknown impact direction")
        };

    internal List<EdgeRecord> GetOutgoingEdges(string symbolId, CancellationToken token) =>
        GetEdges(symbolId, ImpactDirection.Downstream, token);

    internal List<(string SymbolId, string AccessorKind)> GetAccessors(string symbolId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_accessorCache == null)
            return _accessors(symbolId);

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
        [.. GetEdges(memberSymbolId, ImpactDirection.Upstream, token)
            .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
            .Select(edge => edge.SourceSymbolId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    internal List<EdgeRecord> GetMayDispatchEdges(string symbolId, CancellationToken token) =>
        [.. GetEdges(symbolId, ImpactDirection.Downstream, token)
            .Where(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))];

    internal IEnumerable<ReachabilityWalk.Expansion> Expand(string symbolId, ReachabilityWalk.State state,
        ImpactDirection direction, ReachabilityWalk.Policy policy, CancellationToken token)
    {
        var accessorInfo = direction == ImpactDirection.Upstream ? GetAccessorInfo(symbolId, token) : null;

        foreach (var edge in GetEdges(symbolId, direction, token))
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

                foreach (var edge in GetEdges(accessor, direction, token))
                    if (edge.TargetSymbolId != symbolId)
                        yield return new ReachabilityWalk.Expansion(edge, access);
            }
        }
        else if (direction == ImpactDirection.Upstream && accessorInfo is { } accessor &&
                 !IsGeneratedOnly(accessor.AssociatedId, token))
        {
            foreach (var edge in GetEdges(accessor.AssociatedId, direction, token))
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
