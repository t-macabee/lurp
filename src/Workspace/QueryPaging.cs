using System.Text.Json.Serialization;

namespace Lurp.Workspace;

internal sealed record QueryResponse(
    string snapshot_id,
    object freshness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? pinned,
    QueryAnchor anchor,
    IReadOnlyList<QueryFacet>? facets,
    QueryUnresolved unresolved,
    IReadOnlyList<QueryUnmodeled> unmodeled,
    QueryScan scan,
    QueryCounts? counts,
    IReadOnlyList<QueryRow>? rows,
    string? next_cursor,
    string? page_end);

internal sealed record QueryAnchor(
    string symbol_id,
    string? fqn,
    string kind,
    string? project,
    string? signature,
    IReadOnlyList<QuerySpan> spans,
    int line_count);

internal sealed record QuerySpan(string document, int start_line, int end_line);

internal sealed record QueryFacet(
    string direction,
    string relation,
    int symbols,
    int relationships,
    int sites,
    bool exact,
    bool sites_exact);

internal sealed record QueryUnresolved(
    int sites,
    int relationships,
    int unlocated,
    bool exact,
    IReadOnlyList<QueryUnresolvedGroup> by);

internal sealed record QueryUnresolvedGroup(string subject, string? form, int sites);

internal sealed record QueryUnmodeled(
    string source,
    string scope,
    int sites,
    bool exact,
    IReadOnlyList<string>? reasons);

internal sealed record QueryScan(string? stop_reason, long examined_edges, long pending_edges, int nodes);

internal sealed record QueryCount(
    int matched,
    int excluded,
    int shown,
    int shortened,
    int remaining,
    bool exact);

internal sealed record QueryCounts(
    QueryCount symbols,
    QueryCount relationships,
    QueryCount sites);

internal sealed record QueryRowSymbol(
    string symbol_id,
    string? fqn,
    string? kind,
    string? project,
    string? signature);

internal sealed record QueryRowSite(
    string document,
    int line,
    int column,
    int end_line,
    int end_column);

internal sealed record QueryRow(
    string direction,
    string dispatch_route,
    string relation,
    string provenance,
    QueryRowSymbol symbol,
    string relationship_source_id,
    string relationship_target_id,
    int site_count,
    bool unlocated,
    IReadOnlyList<QueryRowSite> sites,
    IReadOnlyList<object> evidence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? shortened = null);

internal static class QueryDirections
{
    internal const string Incoming = "incoming";
    internal const string Outgoing = "outgoing";
    internal const string Both = "both";
}

internal static class QueryRoutes
{
    internal const string Direct = "direct";
    internal const string ViaContract = "via_contract";
    internal const string ViaOverride = "via_override";
    internal const string ViaFramework = "via_framework";

    internal static string Choose(IEnumerable<string> routes)
    {
        var best = Direct;
        var bestRank = 4;
        foreach (var route in routes)
        {
            var rank = route switch
            {
                ViaContract => 0,
                ViaOverride => 1,
                ViaFramework => 2,
                _ => 3
            };
            if (rank < bestRank)
            {
                best = route;
                bestRank = rank;
            }
        }

        return best;
    }
}

internal static class QueryStopReasons
{
    internal const string EdgeCap = "edge_cap";
    internal const string NodeCap = "node_cap";
}
