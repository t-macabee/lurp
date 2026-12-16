using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class ContextTierContext(IEdgeStore edgeStore, IDeclarationStore declarationStore, string snapshotId, SymbolId symbolId, int maxHops, bool includeGenerated, ProjectFacts? projectFacts = null, CancellationToken cancellationToken = default)
{
    private readonly Dictionary<(string SymbolId, bool IncludeGenerated), DeclarationLocation?> _locationCache = [];
    private readonly Dictionary<string, IndexedSymbolInfo?> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement?> _metadata = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>> _accessors = new(StringComparer.Ordinal);
    private bool? _hasUnmodeledRegistrations;

    internal IEdgeStore EdgeStore { get; } = edgeStore;
    internal IDeclarationStore DeclarationStore { get; } = declarationStore;
    internal string SnapshotId { get; } = snapshotId;
    internal SymbolId SymbolId { get; } = symbolId;
    internal int MaxHops { get; } = maxHops;
    internal bool IncludeGenerated { get; } = includeGenerated;
    internal CancellationToken CancellationToken { get; } = cancellationToken;
    internal ProjectFacts? ProjectFacts { get; } = projectFacts;

    /// <summary>
    ///     The spans of the anchor source that an assembled capsule delivers, read before the
    ///     budget pass. Null on a standalone tier page, which carries no anchor source.
    /// </summary>
    internal IReadOnlyList<DeclarationSourceSpan>? AnchorSourceSpans { get; init; }

    // Tier builders call this at each loop that reads the store, so a cancelled
    // request stops inside the assembly. The context is per request and never
    // shared, so holding the token here is safe.
    internal void ThrowIfCancellationRequested() => CancellationToken.ThrowIfCancellationRequested();

    // Member-level facts (Calls, Constructs, MayDispatchTo, TestedBy) are
    // persisted on member symbol IDs; a type anchor carries none of them. Tier
    // builders therefore query an effective scope: the anchor id plus, for a
    // type anchor, its directly declared members, or for a property or event
    // anchor, its accessors. Each id is queried independently and results
    // keep the originating edge's kind and provenance, so no type-level edges
    // are synthesized and member multiplicity is preserved.
    internal IReadOnlyList<string> EffectiveSymbolIds => field ??= ComputeEffectiveSymbolIds();

    internal ContextUpstreamProjection Upstream => field ??= new ContextUpstreamProjection(this);

    internal TraversalGraph TraversalGraph => field ??= new TraversalGraph(this);

    internal IndexedSymbolInfo? GetSymbolInfo(string id)
    {
        ThrowIfCancellationRequested();
        if (!_symbols.TryGetValue(id, out var info))
            _symbols[id] = info = DeclarationStore.GetSymbolInfo(id, SnapshotId);
        return info;
    }

    internal JsonElement? GetSymbolMetadata(string id)
    {
        if (!_metadata.TryGetValue(id, out var metadata))
            _metadata[id] = metadata = SymbolMetadata.Parse(GetSymbolInfo(id)?.MetadataJson, id);
        return metadata;
    }

    internal List<(string SymbolId, string AccessorKind)> GetAccessors(string id)
    {
        ThrowIfCancellationRequested();
        if (!_accessors.TryGetValue(id, out var accessors))
            _accessors[id] = accessors = DeclarationStore.GetAccessorsForSymbol(SnapshotId, id);
        return accessors;
    }

    internal static EdgeSite? BestSite(EdgeRecord edge)
    {
        EdgeSite? best = null;
        foreach (var site in edge.Sites)
            if (best == null || EdgeMerge.CompareSites(site, best) < 0)
                best = site;
        if (best != null)
            return best;
        if (edge.SourceDocumentPath != null && edge.SourceStartLine is { } startLine &&
            edge.SourceStartColumn is { } startColumn && edge.SourceEndLine is { } endLine &&
            edge.SourceEndColumn is { } endColumn)
            return new EdgeSite(edge.SourceDocumentPath, startLine, startColumn, endLine, endColumn);
        return null;
    }

    internal static int CompareSites(EdgeRecord left, EdgeRecord right)
    {
        var leftSite = BestSite(left);
        var rightSite = BestSite(right);
        if (leftSite == null)
            return rightSite == null ? 0 : 1;
        if (rightSite == null)
            return -1;
        return EdgeMerge.CompareSites(leftSite, rightSite);
    }

    internal static int CompareEdgesByNeighbor(EdgeRecord left, EdgeRecord right, bool neighborIsSource)
    {
        var comparison = StringComparer.Ordinal.Compare(
            neighborIsSource ? left.SourceSymbolId : left.TargetSymbolId,
            neighborIsSource ? right.SourceSymbolId : right.TargetSymbolId);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Kind, right.Kind);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Provenance, right.Provenance);
        if (comparison != 0) return comparison;
        comparison = CompareSites(left, right);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.SourceSymbolId, right.SourceSymbolId);
        if (comparison != 0) return comparison;
        return StringComparer.Ordinal.Compare(left.TargetSymbolId, right.TargetSymbolId);
    }

    internal static int CompareEdgesBySite(EdgeRecord left, EdgeRecord right)
    {
        var comparison = CompareSites(left, right);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.TargetSymbolId, right.TargetSymbolId);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Kind, right.Kind);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Provenance, right.Provenance);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.SourceSymbolId, right.SourceSymbolId);
        return comparison;
    }


    internal List<EdgeRecord> GetDispatchSourceEdges(string symbolId)
    {
        return [.. TraversalGraph.ReadIncoming(symbolId, [nameof(EdgeKind.MayDispatchTo)], CancellationToken)
            .Where(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))];
    }

    internal bool IsProvedInterfaceDispatch(EdgeRecord edge)
    {
        if (edge.Kind != nameof(EdgeKind.MayDispatchTo) || edge.Provenance != Provenance.CompilerProved ||
            edge.SourceSymbolId == edge.TargetSymbolId ||
            SymbolId.DocCommentIdOf(edge.SourceSymbolId) is not [('M' or 'P' or 'E'), ':', ..])
            return false;

        return TraversalGraph.GetDeclaringTypeIds(edge.SourceSymbolId, CancellationToken).Any(owner =>
            SymbolId.DocCommentIdOf(owner) is ['T', ':', ..] &&
            SymbolMetadata.GetString(GetSymbolMetadata(owner), SymbolMetadataKeys.TypeKind) == "Interface");
    }

    internal bool HasUnmodeledRegistrations()
    {
        if (_hasUnmodeledRegistrations.HasValue)
            return _hasUnmodeledRegistrations.Value;

        // Registration is a type-level fact, so a member anchor must also
        // consider its declaring type; otherwise an unmodeled registration on
        // the type lets a member anchor's tier report "empty" (the exact false
        // negative this method exists to prevent).
        var effective = EffectiveSymbolIds;
        var declaring = TraversalGraph.ReadIncoming(effective, [nameof(EdgeKind.Declares)], CancellationToken);
        var scope = effective
            .Concat(effective.SelectMany(id => declaring.GetValueOrDefault(id, []))
                .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
                .Select(edge => edge.SourceSymbolId))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var incoming = TraversalGraph.ReadIncoming(scope, null, CancellationToken);
        var sources = incoming.Values
            .SelectMany(static rows => rows)
            .Select(static edge => edge.SourceSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var outgoingOwners = scope.Concat(sources).Distinct(StringComparer.Ordinal).ToList();
        var outgoing = TraversalGraph.ReadOutgoing(outgoingOwners, [nameof(EdgeKind.Registers)], CancellationToken);

        foreach (var symbolId in scope)
        {
            foreach (var edge in incoming.GetValueOrDefault(symbolId, []))
            {
                var sourceOutgoing = outgoing.GetValueOrDefault(edge.SourceSymbolId, []);
                if (sourceOutgoing.Any(e => e.Kind == nameof(EdgeKind.Registers) && e.TargetSymbolId == GraphNodeIds.RuntimeUnknown))
                {
                    _hasUnmodeledRegistrations = true;
                    return true;
                }
            }

            var symbolOutgoing = outgoing.GetValueOrDefault(symbolId, []);
            if (symbolOutgoing.Any(e => e.Kind == nameof(EdgeKind.Registers) && e.TargetSymbolId == GraphNodeIds.RuntimeUnknown))
            {
                _hasUnmodeledRegistrations = true;
                return true;
            }
        }

        _hasUnmodeledRegistrations = false;
        return false;
    }

    private List<string> ComputeEffectiveSymbolIds() =>
        SeedResolver.ResolveSeeds(TraversalGraph, SymbolId.Value, ImpactDirection.Upstream, null, CancellationToken).ToList();

    internal CapsuleItem? BuildCapsuleItem(string symbolId, string edgeKind, string provenance, string? inclusionReason = null,
        string? relationship = null, bool? direct = null)
    {
        ThrowIfCancellationRequested();
        var info = GetSymbolInfo(symbolId);
        if (info == null)
            return symbolId.StartsWith(GraphNodeIds.RoutePrefix, StringComparison.Ordinal)
                ? new CapsuleItem(symbolId, "Route", symbolId, provenance, edgeKind,
                    inclusionReason: inclusionReason, relationship: relationship, direct: direct)
                : null;

        var source = DeclarationStore.GetSymbolSource(symbolId, SnapshotId, ViewKind.Declaration, IncludeGenerated);

        if (!IncludeGenerated && source == null)
        {
            var hasGeneratedOnly = DeclarationStore.GetSymbolSource(symbolId, SnapshotId, ViewKind.Declaration, true) != null;
            if (hasGeneratedOnly)
                return null;
        }

        var location = GetDeclarationLocation(symbolId);
        return new CapsuleItem(symbolId, info.Kind.ToString(),
            info.FullyQualifiedName ?? symbolId,
            provenance,
            edgeKind,
            source,
            location,
            inclusionReason,
            relationship,
            direct);
    }

    private DeclarationLocation? GetDeclarationLocation(string symbolId)
    {
        // The same symbol recurs across tiers (direct callers, second-degree
        // context, registered implementations, change sites); memoize per
        // symbol so the declaration-location lookup is not repeated per item.
        var key = (symbolId, IncludeGenerated);
        if (_locationCache.TryGetValue(key, out var location))
            return location;

        location = DeclarationStore.GetDeclarationLocations(symbolId, SnapshotId, IncludeGenerated).FirstOrDefault();
        _locationCache[key] = location;
        return location;
    }
}
