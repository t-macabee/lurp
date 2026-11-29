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
///     The v2 impact response: reached symbols with witness paths, grouped by
///     first hop. Built once in <see cref="ImpactPaging.BuildSymbolsResponse" />
///     for both the CLI and the MCP tool; the MCP envelope adds only
///     <c>pinned</c> and the page-size echo (<c>limit</c>).
/// </summary>
internal sealed record ImpactResponse(
    string snapshot_id,
    object freshness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? pinned,
    string symbol_id,
    string direction,
    int max_depth,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? limit,
    int symbol_count_total,
    int frontier_count,
    int offset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? group_count_total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? groups_truncated,
    IReadOnlyList<ImpactSymbolGroup> groups,
    IReadOnlyList<SemanticCauseJson> semantic_causes,
    object? truncated,
    IReadOnlyList<ImpactSymbolJson> symbols);

internal sealed record ImpactSymbolJson(
    string symbol_id,
    int depth,
    long shortest_path_count,
    bool frontier,
    ImpactWitnessPathJson witness_path);

internal sealed record ImpactWitnessPathJson(int total_steps, IReadOnlyList<ImpactHopJson> hops);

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
    /// <summary>
    ///     Builds the v2 symbols response. One builder for the CLI and the MCP
    ///     tool: page the core's depth-then-symbol-ID order, group every reached
    ///     symbol by the first hop of its witness path (before the page cut), and
    ///     emit each page symbol's witness path. The caller owns serialization and
    ///     the freshness object, so the two envelopes differ only in
    ///     <c>pinned</c> and the <c>limit</c> echo.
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
        bool pinned = false,
        bool includeLimitEcho = false,
        int? groupLimit = null)
    {
        var allSymbols = reachability.Symbols;
        var page = allSymbols.Skip(offset).Take(limit).ToList();
        var pagePaths = page.Select(symbol => reachability.WitnessPath(symbol.SymbolId)).ToList();
        siteLoader.PopulateSites(pagePaths.SelectMany(static path => path));
        var remaining = Math.Max(0, allSymbols.Count - (offset + page.Count));
        object? truncated = remaining > 0
            ? new
            {
                reason = "limit",
                returned = page.Count,
                total = allSymbols.Count,
                remaining,
                cursor = new SequenceCursor(snapshotId, fingerprint, cursorKind, offset + page.Count).Encode()
            }
            : null;

        var groups = BuildFirstHopGroups(allSymbols, reachability, direction);
        return new ImpactResponse(
            snapshot_id: snapshotId,
            freshness: freshness,
            pinned: pinned ? true : null,
            symbol_id: symbolId,
            direction: direction == ImpactDirection.Downstream ? "downstream" : "upstream",
            max_depth: maxDepth,
            limit: includeLimitEcho ? limit : null,
            symbol_count_total: allSymbols.Count,
            frontier_count: allSymbols.Count(static symbol => symbol.IsFrontier),
            offset: offset,
            group_count_total: groupLimit.HasValue ? groups.Count : null,
            groups_truncated: groupLimit.HasValue ? groups.Count > groupLimit.Value : null,
            groups: groupLimit.HasValue ? (offset == 0 ? groups.Take(groupLimit.Value).ToList() : []) : groups,
            semantic_causes: semanticCauses.Select(SemanticCauseJson.From).ToList(),
            truncated: truncated,
            symbols: page.Zip(pagePaths, ToSymbolJson).ToList());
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
            // Every reached symbol has a non-empty witness path: the anchor is the
            // only symbol without a parent hop and it is not in Symbols.
            var firstHop = reachability.WitnessPath(symbol.SymbolId)[0];
            var key = (firstHop.SourceSymbolId, firstHop.TargetSymbolId, firstHop.EdgeKind);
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

    private static ImpactSymbolJson ToSymbolJson(ImpactReachedSymbol symbol, List<ImpactHop> witnessPath) =>
        new(symbol.SymbolId, symbol.Depth, symbol.ShortestPathCount, symbol.IsFrontier,
            new ImpactWitnessPathJson(witnessPath.Count, witnessPath.Select(ToHopJson).ToList()));

    private static ImpactHopJson ToHopJson(ImpactHop hop) =>
        new(hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind, hop.Provenance, hop.SourceDocument,
            hop.SourceLine, hop.SourceEndLine, hop.SiteCount, hop.Sites);

    /// <summary>
    ///     Total order for cursor stability: first hop, then length, then the full hop chain.
    ///     Paths that share a first hop sort together, so a page never interleaves groups.
    /// </summary>
    internal static string PathKey(ImpactPath path)
    {
        if (path.Hops.Count == 0)
            return string.Empty;

        var first = path.Hops[0];
        var chain = string.Join('>', path.Hops.Select(static hop => $"{hop.SourceSymbolId}-{hop.EdgeKind}->{hop.TargetSymbolId}"));
        return $"{first.SourceSymbolId}\u0001{first.TargetSymbolId}\u0001{first.EdgeKind}\u0001{path.TotalSteps:D4}\u0001{chain}";
    }
}
