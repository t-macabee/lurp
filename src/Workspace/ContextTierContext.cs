using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class ContextTierContext(IEdgeStore edgeStore, IDeclarationStore declarationStore, string snapshotId, SymbolId symbolId, int maxHops, bool includeGenerated, ProjectFacts? projectFacts = null, CancellationToken cancellationToken = default)
{
    private bool? _hasUnmodeledRegistrations;

    internal DeclarationRequestCache Cache { get; } = new(declarationStore, snapshotId, includeGenerated);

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
    internal IReadOnlyList<DeclarationSourceSpan>? AnchorSourceSpans { get; set; }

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

    internal void PrefetchSymbols(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        Cache.PrepareSymbols(ids, CancellationToken);
    }

    internal void PrefetchAccessors(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        Cache.PrepareAccessors(ids, CancellationToken);
    }

    internal void PrefetchParts(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        Cache.PrepareParts(ids, CancellationToken);
    }

    internal void PrefetchDocuments(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        Cache.PrepareDocuments(ids, CancellationToken);
    }

    internal void PrefetchDeclarationFacts(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        Cache.PrepareDeclarationFacts(ids, CancellationToken);
    }

    internal IndexedSymbolInfo? GetSymbolInfo(string id)
    {
        ThrowIfCancellationRequested();
        return Cache.GetSymbolInfo(id, CancellationToken);
    }

    internal JsonElement? GetSymbolMetadata(string id)
    {
        ThrowIfCancellationRequested();
        return Cache.GetMetadata(id, CancellationToken);
    }

    internal List<(string SymbolId, string AccessorKind)> GetAccessors(string id)
    {
        ThrowIfCancellationRequested();
        return Cache.GetAccessors(id, CancellationToken);
    }

    internal Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        var distinct = ids.Distinct(StringComparer.Ordinal).ToList();
        Cache.PrepareAccessors(distinct, CancellationToken);
        return distinct.ToDictionary(id => id, id => Cache.GetAccessors(id, CancellationToken), StringComparer.Ordinal);
    }

    internal Dictionary<string, List<DeclarationSourceSpan>> GetDeclarationSourceSpans(IEnumerable<string> ids)
    {
        ThrowIfCancellationRequested();
        return Cache.GetSourceSpans(ids, CancellationToken);
    }

    internal string? GetDeclarationSource(string id)
    {
        ThrowIfCancellationRequested();
        return Cache.GetSource(id, CancellationToken);
    }

    internal List<DeclarationLocation> GetDeclarationLocations(string id)
    {
        ThrowIfCancellationRequested();
        return Cache.GetLocations(id, CancellationToken);
    }

    internal List<ContextTierCandidate> ListEligibleCandidates(IContextTierBuilder builder) =>
        ListEligibleCandidates(builder.EnumerateCandidates());

    internal List<ContextTierCandidate> ListEligibleCandidates(IEnumerable<ContextTierCandidate> candidates)
    {
        ThrowIfCancellationRequested();
        var raw = candidates.ToList();
        ThrowIfCancellationRequested();
        return FilterEligible(raw);
    }

    internal IEnumerable<ContextTierCandidate> EnumerateEligibleCandidates(IContextTierBuilder builder, int chunkSize)
    {
        using var enumerator = builder.EnumerateCandidates().GetEnumerator();
        var buffer = new List<ContextTierCandidate>(chunkSize);
        var exhausted = false;
        while (!exhausted)
        {
            ThrowIfCancellationRequested();
            buffer.Clear();
            while (buffer.Count < chunkSize)
            {
                ThrowIfCancellationRequested();
                if (!enumerator.MoveNext())
                {
                    exhausted = true;
                    break;
                }
                buffer.Add(enumerator.Current);
            }
            if (buffer.Count == 0)
                yield break;
            var eligible = FilterEligible(buffer);
            foreach (var candidate in eligible)
            {
                ThrowIfCancellationRequested();
                yield return candidate;
            }
        }
    }

    internal bool HasEligibleCandidate(IContextTierBuilder builder)
    {
        ThrowIfCancellationRequested();
        using var enumerator = builder.EnumerateCandidates().GetEnumerator();
        var chunkSize = 1;
        while (true)
        {
            ThrowIfCancellationRequested();
            var buffer = new List<ContextTierCandidate>(chunkSize);
            var exhausted = false;
            while (buffer.Count < chunkSize)
            {
                ThrowIfCancellationRequested();
                if (!enumerator.MoveNext())
                {
                    exhausted = true;
                    break;
                }
                buffer.Add(enumerator.Current);
            }
            if (buffer.Count == 0)
                return false;
            if (FilterEligible(buffer).Count > 0)
                return true;
            if (exhausted)
                return false;
            chunkSize = Math.Min(chunkSize * 2, 64);
        }
    }

    internal List<CapsuleItem> MaterializeCandidates(IReadOnlyList<ContextTierCandidate> candidates)
    {
        ThrowIfCancellationRequested();
        if (candidates.Count == 0)
            return [];
        PrefetchSymbols(candidates.Select(static candidate => candidate.SymbolId));
        PrefetchCandidateFacts(candidates);
        var items = new List<CapsuleItem>(candidates.Count);
        foreach (var candidate in candidates)
        {
            ThrowIfCancellationRequested();
            if (MaterializeCandidate(candidate) is { } item)
                items.Add(item);
        }
        return items;
    }

    private void PrefetchCandidateFacts(IReadOnlyList<ContextTierCandidate> candidates)
    {
        var ids = candidates
            .Select(static candidate => candidate.SymbolId)
            .Where(id => Cache.GetLoadedSymbolInfo(id) != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0)
            return;
        Cache.PrepareParts(ids, CancellationToken);
        var versions = new List<string>();
        foreach (var id in ids)
            foreach (var part in Cache.GetParts(id, CancellationToken))
                versions.Add(part.DocumentVersionId);
        if (versions.Count > 0)
            Cache.PrepareDocuments(versions, CancellationToken);
    }

    private List<ContextTierCandidate> FilterEligible(List<ContextTierCandidate> raw)
    {
        if (raw.Count == 0)
            return [];
        ThrowIfCancellationRequested();
        var ids = raw.Select(static candidate => candidate.SymbolId).Distinct(StringComparer.Ordinal).ToList();
        PrefetchSymbols(ids);
        var generatedOnly = IncludeGenerated
            ? new HashSet<string>(StringComparer.Ordinal)
            : TraversalGraph.GetGeneratedOnlySymbols(ids, CancellationToken);
        var eligible = new List<ContextTierCandidate>(raw.Count);
        foreach (var candidate in raw)
        {
            ThrowIfCancellationRequested();
            var info = Cache.GetLoadedSymbolInfo(candidate.SymbolId);
            if (info == null)
            {
                if (candidate.SymbolId.StartsWith(GraphNodeIds.RoutePrefix, StringComparison.Ordinal) ||
                    candidate.ExternalContract && ExternalContractInfo(candidate.SymbolId) != null)
                    eligible.Add(candidate);
                continue;
            }
            if (generatedOnly.Contains(candidate.SymbolId))
                continue;
            eligible.Add(candidate);
        }
        return eligible;
    }

    private CapsuleItem? MaterializeCandidate(ContextTierCandidate candidate)
    {
        var info = Cache.GetLoadedSymbolInfo(candidate.SymbolId);
        if (info == null)
        {
            if (candidate.SymbolId.StartsWith(GraphNodeIds.RoutePrefix, StringComparison.Ordinal))
                return new CapsuleItem(candidate.SymbolId, "Route", candidate.SymbolId, candidate.Provenance,
                    candidate.EdgeKind, inclusionReason: candidate.InclusionReason,
                    relationship: candidate.Relationship, direct: candidate.Direct);
            if (candidate.ExternalContract && ExternalContractInfo(candidate.SymbolId) is { } external)
                return new CapsuleItem(candidate.SymbolId, external.Kind, external.FullyQualifiedName,
                    candidate.Provenance, candidate.EdgeKind, inclusionReason: candidate.InclusionReason,
                    relationship: candidate.Relationship, direct: candidate.Direct);
            return null;
        }

        var source = Cache.GetSource(candidate.SymbolId, CancellationToken);
        var location = Cache.GetLocations(candidate.SymbolId, CancellationToken).FirstOrDefault();
        return new CapsuleItem(candidate.SymbolId, info.Kind.ToString(), info.FullyQualifiedName ?? candidate.SymbolId,
            candidate.Provenance, candidate.EdgeKind, source, location, candidate.InclusionReason,
            candidate.Relationship, candidate.Direct);
    }

    private static (string Kind, string FullyQualifiedName)? ExternalContractInfo(string symbolId)
    {
        var parsed = SymbolId.Parse(symbolId);
        var kind = ExternalSymbolKind(parsed.DocCommentId);
        if (kind == null)
            return null;
        var fqn = parsed.DocCommentId[(parsed.DocCommentId.IndexOf(':') + 1)..];
        return (kind, fqn);
    }

    private static string? ExternalSymbolKind(string docCommentId)
    {
        if (docCommentId.Length < 2 || docCommentId[1] != ':')
            return null;
        return docCommentId[0] switch
        {
            'T' => nameof(IndexedSymbolKind.Type),
            'M' => nameof(IndexedSymbolKind.Method),
            'P' => nameof(IndexedSymbolKind.Property),
            'F' => nameof(IndexedSymbolKind.Field),
            'E' => nameof(IndexedSymbolKind.Event),
            'N' => nameof(IndexedSymbolKind.Namespace),
            _ => null
        };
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
}
