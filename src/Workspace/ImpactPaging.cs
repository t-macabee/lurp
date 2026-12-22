using System.Text.Json.Serialization;

namespace Lurp.Workspace;

internal sealed record ImpactSymbolGroup(
    string first_hop_source_symbol_id,
    string first_hop_target_symbol_id,
    string edge_kind,
    string provenance,
    int symbol_count,
    int max_depth);

/// <summary>
///     The impact response: reached symbols with witness paths, grouped by first hop.
///     Built once in <see cref="ImpactPaging.BuildSymbolsResponse" /> for both the CLI
///     and the MCP tool; the MCP envelope adds only <c>pinned</c> and the page-size echo
///     (<c>limit</c>). <c>hops</c> holds each hop of the page once; a symbol's
///     <c>witness_path.hop_indexes</c> names its hops in path order.
/// </summary>
internal sealed record ImpactResponse(
    string snapshot_id,
    object freshness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? pinned,
    string symbol_id,
    string direction,
    int max_depth,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? limit,
    int frontier_count,
    int? group_count_total,
    bool? groups_truncated,
    IReadOnlyList<ImpactSymbolGroup>? groups,
    IReadOnlyList<SemanticCauseJson> semantic_causes,
    bool semantic_causes_truncated,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? implementers_total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ImpactImplementerJson>? implementers,
    PageEnvelope page,
    IReadOnlyList<ImpactHopJson> hops,
    IReadOnlyList<ImpactSymbolJson> symbols);

internal sealed record ImpactImplementerJson(
    string symbol_id,
    string provenance,
    string? document,
    int? line);

internal sealed record ImpactSymbolJson(
    string symbol_id,
    int depth,
    long shortest_path_count,
    bool frontier,
    ImpactWitnessPathJson witness_path);

internal sealed record ImpactWitnessPathJson(int total_steps, IReadOnlyList<int> hop_indexes);

internal sealed record ImpactHopJson(
    string source_symbol_id,
    string target_symbol_id,
    string edge_kind,
    string provenance,
    string? source_document,
    int? source_line,
    int? source_end_line,
    int site_count,
    IReadOnlyList<ImpactHopSite> sites);

internal static class ImpactPaging
{
    /// <summary>The most first-hop groups that the first page carries.</summary>
    public const int MaxFirstPageGroups = 50;

    /// <summary>
    ///     Builds the impact response. One builder for the CLI and the MCP tool: page the
    ///     core's depth-then-symbol-ID order, group every reached symbol by the first hop
    ///     of its witness path (before the page cut), and emit each page symbol's witness
    ///     path through the page's hop table. The caller owns serialization and the
    ///     freshness object, so the two envelopes differ only in <c>pinned</c> and the
    ///     <c>limit</c> echo.
    ///     <para>
    ///     <paramref name="measureBytes" /> returns the bytes that the caller's surface emits
    ///     for a response. The page ends at <paramref name="limit" /> symbols or at the last
    ///     symbol that keeps the page within <see cref="PageByteCap.MaxBytes" />, whichever
    ///     comes first. When not even one symbol fits, the page keeps one symbol and trims,
    ///     in this order, the implementers, the first-page groups, the semantic causes and
    ///     the sites of each hop, until it fits.
    ///     </para>
    /// </summary>
    public static ImpactResponse BuildSymbolsResponse(
        string snapshotId,
        object freshness,
        string symbolId,
        ImpactDirection direction,
        int maxDepth,
        ImpactReachabilityResult reachability,
        ImpactReachability siteLoader,
        IReadOnlyList<SemanticChange> semanticCauses,
        int offset,
        int limit,
        string fingerprint,
        string cursorKind,
        Func<ImpactResponse, int> measureBytes,
        bool pinned = false,
        bool includeLimitEcho = false,
        bool includeGroups = false,
        int budget = PageByteCap.MaxBytes,
        IReadOnlyList<ImpactImplementerJson>? implementers = null)
    {
        var allSymbols = reachability.Symbols;
        var window = allSymbols.Skip(offset).Take(limit).ToList();
        var windowPaths = window.Select(symbol => reachability.WitnessPath(symbol.SymbolId)).ToList();
        siteLoader.PopulateSites(windowPaths.SelectMany(static path => path));

        int? groupCountTotal = null;
        List<ImpactSymbolGroup> firstPageGroups = [];
        if (includeGroups)
        {
            if (offset == 0)
            {
                var allGroups = BuildFirstHopGroups(allSymbols, reachability, direction);
                groupCountTotal = allGroups.Count;
                firstPageGroups = allGroups.Take(MaxFirstPageGroups).ToList();
            }
            else
            {
                groupCountTotal = CountFirstHopGroups(allSymbols, reachability);
                firstPageGroups = [];
            }
        }
        var causes = semanticCauses.Select(SemanticCauseJson.From).ToList();
        var frontierCount = allSymbols.Count(static symbol => symbol.IsFrontier);

        ImpactResponse Compose(int symbolCount, int implementerCount, int groupCount, int causeCount, int siteCap)
        {
            var remaining = Math.Max(0, allSymbols.Count - (offset + symbolCount));
            var cursor = remaining > 0
                ? new SequenceCursor(snapshotId, fingerprint, cursorKind, offset + symbolCount).Encode()
                : null;
            var pageEnd = remaining > 0
                ? symbolCount < window.Count ? PageEnds.Size : PageEnds.Limit
                : null;

            var (hops, symbols) = BuildHopTable(window.Take(symbolCount), windowPaths, siteCap);
            return new ImpactResponse(
                snapshot_id: snapshotId,
                freshness: freshness,
                pinned: pinned ? true : null,
                symbol_id: symbolId,
                direction: direction == ImpactDirection.Downstream ? "downstream" : "upstream",
                max_depth: maxDepth,
                limit: includeLimitEcho ? limit : null,
                frontier_count: frontierCount,
                group_count_total: groupCountTotal,
                // A later page carries no groups; the flag still describes the first page.
                groups_truncated: groupCountTotal is { } total ? total > (offset == 0 ? groupCount : MaxFirstPageGroups) : null,
                groups: includeGroups ? firstPageGroups.Take(groupCount).ToList() : null,
                semantic_causes: causes.Take(causeCount).ToList(),
                semantic_causes_truncated: causeCount < causes.Count,
                implementers_total: implementers?.Count,
                implementers: implementers?.Take(implementerCount).ToList(),
                page: PageEnvelope.Offset(symbolCount, allSymbols.Count, offset, cursor, pageEnd),
                hops: hops,
                symbols: symbols);
        }

        bool Fits(ImpactResponse response) => measureBytes(response) <= budget;

        var minimum = Math.Min(1, window.Count);
        var fullGroups = firstPageGroups.Count;
        var fullImplementers = implementers?.Count ?? 0;
        var count = PageByteCap.LargestFitting(minimum, window.Count,
            n => Fits(Compose(n, fullImplementers, fullGroups, causes.Count, ImpactHop.MaxSitesPerHop)));
        if (count is { } fitting)
            return Compose(fitting, fullImplementers, fullGroups, causes.Count, ImpactHop.MaxSitesPerHop);

        // Not even one symbol fits with the full metadata: keep one symbol and trim the
        // metadata. A page that still does not fit without implementers, groups, causes and
        // sites is delivered as it is, because no smaller page can make progress.
        if (fullImplementers > 0)
        {
            var fittingImplementers = PageByteCap.LargestFitting(0, fullImplementers,
                i => Fits(Compose(minimum, i, fullGroups, causes.Count, ImpactHop.MaxSitesPerHop)));
            if (fittingImplementers is { } implementerCount)
                return Compose(minimum, implementerCount, fullGroups, causes.Count, ImpactHop.MaxSitesPerHop);
        }

        if (includeGroups)
        {
            var groups = PageByteCap.LargestFitting(0, fullGroups,
                g => Fits(Compose(minimum, 0, g, causes.Count, ImpactHop.MaxSitesPerHop)));
            if (groups is { } groupCount)
                return Compose(minimum, 0, groupCount, causes.Count, ImpactHop.MaxSitesPerHop);
        }

        var causeCount = PageByteCap.LargestFitting(0, causes.Count,
            c => Fits(Compose(minimum, 0, 0, c, ImpactHop.MaxSitesPerHop)));
        if (causeCount is { } fittingCauses)
            return Compose(minimum, 0, 0, fittingCauses, ImpactHop.MaxSitesPerHop);

        var siteCap = PageByteCap.LargestFitting(0, ImpactHop.MaxSitesPerHop,
            s => Fits(Compose(minimum, 0, 0, 0, s))) ?? 0;
        return Compose(minimum, 0, 0, 0, siteCap);
    }

    public static IReadOnlyList<ImpactImplementerJson>? FirstPageImplementers(
        GraphQueryEngine engine, string symbolId, ImpactDirection direction, int offset, CancellationToken token) =>
        direction == ImpactDirection.Upstream && offset == 0 ? engine.ReadImplementers(symbolId, token) : null;

    /// <summary>
    ///     Lists each hop of the page's witness paths once, keyed by
    ///     <c>(source, target, kind)</c>, in order of first use. The store keeps one
    ///     relation per key, so every hop with a key carries the same location and
    ///     sites. Each symbol names its path through indexes into that list.
    /// </summary>
    private static (List<ImpactHopJson> Hops, List<ImpactSymbolJson> Symbols) BuildHopTable(
        IEnumerable<ImpactReachedSymbol> symbols, List<List<ImpactHop>> paths, int siteCap)
    {
        var hops = new List<ImpactHopJson>();
        var indexByKey = new Dictionary<(string Source, string Target, string Kind), int>();
        var result = new List<ImpactSymbolJson>();
        var position = 0;
        foreach (var symbol in symbols)
        {
            var path = paths[position++];
            var indexes = new List<int>(path.Count);
            foreach (var hop in path)
            {
                var key = (hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind);
                if (!indexByKey.TryGetValue(key, out var index))
                {
                    index = hops.Count;
                    indexByKey[key] = index;
                    hops.Add(ToHopJson(hop, siteCap));
                }

                indexes.Add(index);
            }

            result.Add(new ImpactSymbolJson(symbol.SymbolId, symbol.Depth, symbol.ShortestPathCount, symbol.IsFrontier,
                new ImpactWitnessPathJson(path.Count, indexes)));
        }

        return (hops, result);
    }

    private static EdgeRecord FirstHopEdge(ImpactReachabilityResult reachability, string symbolId)
    {
        EdgeRecord? firstHop = null;
        foreach (var edge in reachability.WitnessEdges(symbolId))
            firstHop = edge;
        return firstHop ?? throw new InvalidOperationException("Reached symbol has no witness path.");
    }

    /// <summary>
    ///     Groups by the first hop of each symbol's witness path over ALL reached
    ///     symbols, before the page cut. The deterministic core order makes the
    ///     first hop of a symbol stable, so the group key is stable too.
    /// </summary>
    private static List<ImpactSymbolGroup> BuildFirstHopGroups(IReadOnlyList<ImpactReachedSymbol> symbols,
        ImpactReachabilityResult reachability, ImpactDirection direction)
    {
        var byFirstHop = new Dictionary<(string Source, string Target, string Kind), (string Provenance, int Count, int MaxDepth)>();
        foreach (var symbol in symbols)
        {
            var firstHop = FirstHopEdge(reachability, symbol.SymbolId);
            var key = (firstHop.SourceSymbolId, firstHop.TargetSymbolId, firstHop.Kind);
            if (byFirstHop.TryGetValue(key, out var aggregate))
                byFirstHop[key] = (aggregate.Provenance, aggregate.Count + 1, Math.Max(aggregate.MaxDepth, symbol.Depth));
            else
                byFirstHop[key] = (firstHop.Provenance, 1, symbol.Depth);
        }

        return byFirstHop
            .Select(pair => new ImpactSymbolGroup(
                first_hop_source_symbol_id: pair.Key.Source,
                first_hop_target_symbol_id: pair.Key.Target,
                edge_kind: pair.Key.Kind,
                provenance: pair.Value.Provenance,
                symbol_count: pair.Value.Count,
                max_depth: pair.Value.MaxDepth))
            .OrderByDescending(static group => group.symbol_count)
            .ThenBy(group => direction == ImpactDirection.Downstream
                ? group.first_hop_target_symbol_id
                : group.first_hop_source_symbol_id, StringComparer.Ordinal)
            .ThenBy(group => direction == ImpactDirection.Downstream ? group.first_hop_source_symbol_id : group.first_hop_target_symbol_id, StringComparer.Ordinal)
            .ThenBy(group => group.edge_kind, StringComparer.Ordinal)
            .ToList();
    }

    private static int CountFirstHopGroups(IReadOnlyList<ImpactReachedSymbol> symbols,
        ImpactReachabilityResult reachability)
    {
        var triples = new HashSet<(string Source, string Target, string Kind)>();
        foreach (var symbol in symbols)
        {
            var firstHop = FirstHopEdge(reachability, symbol.SymbolId);
            triples.Add((firstHop.SourceSymbolId, firstHop.TargetSymbolId, firstHop.Kind));
        }
        return triples.Count;
    }

    private static ImpactHopJson ToHopJson(ImpactHop hop, int siteCap) =>
        new(hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind, hop.Provenance, hop.SourceDocument,
            hop.SourceLine, hop.SourceEndLine, hop.SiteCount,
            hop.Sites.Count <= siteCap ? hop.Sites : hop.Sites.Take(siteCap).ToList());
}
