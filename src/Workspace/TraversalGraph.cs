using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class TraversalGraph
{
    private readonly Func<string, ImpactDirection, List<EdgeRecord>> _edges;
    private readonly Func<string, List<(string SymbolId, string AccessorKind)>> _accessors;
    private readonly Func<string, JsonElement?> _metadata;
    private readonly Dictionary<(ImpactDirection Direction, string SymbolId), List<EdgeRecord>>? _edgeCache;
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>>? _accessorCache;

    internal TraversalGraph(IEdgeStore store, IDeclarationStore? declarations, string snapshotId)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshotId);
        _edgeCache = [];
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
    }

    internal bool HasDeclarations { get; }

    internal List<EdgeRecord> GetEdges(string symbolId, ImpactDirection direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_edgeCache == null)
            return _edges(symbolId, direction);

        var key = (direction, symbolId);
        if (!_edgeCache.TryGetValue(key, out var edges))
            _edgeCache[key] = edges = _edges(symbolId, direction);
        return edges;
    }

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

        var metadata = _metadata(symbolId);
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
                SymbolMetadata.GetString(_metadata(sourceId), SymbolMetadataKeys.AssociatedSymbol) == accessor.AssociatedDocId);
    }

    internal bool IsFamilySource(string sourceId, string associatedId, CancellationToken token) =>
        sourceId == associatedId || GetAccessors(associatedId, token).Any(accessor => accessor.SymbolId == sourceId);

    internal IEnumerable<ReachabilityWalk.Expansion> Expand(string symbolId, ReachabilityWalk.State state,
        ImpactDirection direction, ReachabilityWalk.Policy policy, CancellationToken token)
    {
        var accessorInfo = direction == ImpactDirection.Upstream ? GetAccessorInfo(symbolId, token) : null;
        var markedByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        bool MarkerAllows(string targetId, EdgeRecord edge)
        {
            if (!state.IsDispatchSource || !IsAccess(edge) || edge.Kind == nameof(EdgeKind.MethodGroupRef))
                return true;

            if (!markedByTarget.TryGetValue(targetId, out var marked))
            {
                marked = new HashSet<string>(StringComparer.Ordinal);
                foreach (var candidate in GetEdges(targetId, ImpactDirection.Upstream, token))
                    if (candidate.Kind == nameof(EdgeKind.StaticallyCalls))
                        marked.Add(candidate.SourceSymbolId);
                markedByTarget[targetId] = marked;
            }

            return marked.Contains(edge.SourceSymbolId);
        }

        foreach (var edge in GetEdges(symbolId, direction, token))
        {
            if (policy == ReachabilityWalk.Policy.CallerTier && direction == ImpactDirection.Upstream)
            {
                if (edge.SourceSymbolId == symbolId)
                    continue;
                if (accessorInfo is { } info && IsSameMember(edge.SourceSymbolId, info, token))
                    continue;
                if (!MarkerAllows(symbolId, edge))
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
                var access = MatchingAccess(state.Access, role);
                if (access == MemberAccess.None)
                    continue;

                foreach (var edge in GetEdges(accessor, direction, token))
                    if (edge.TargetSymbolId != symbolId)
                        yield return new ReachabilityWalk.Expansion(edge, access);
            }
        }
        else if (direction == ImpactDirection.Upstream && accessorInfo is { } accessor)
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
                else if (edge.SourceSymbolId != symbolId && IsAccess(edge) &&
                         AccessorEdges.Inherits(accessor.Role, edge.Kind) &&
                         !IsSameMember(edge.SourceSymbolId, accessor, token) && MarkerAllows(accessor.AssociatedId, edge))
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
