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
    IReadOnlyList<QueryGroup>? groups,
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

internal sealed record QueryGroup(
    string direction,
    string? project,
    string? relation,
    string? dispatch_route,
    int symbols,
    int relationships,
    int sites,
    bool exact,
    bool sites_exact,
    IReadOnlyList<QueryRow> rows);

internal sealed record QueryPageRequest(
    string SnapshotId,
    string Fingerprint,
    QueryAnchor Anchor,
    object Freshness,
    QueryUnresolved Unresolved,
    IReadOnlyList<QueryUnmodeled> Unmodeled,
    int Limit,
    IReadOnlyList<string> GroupBy);

internal static class QueryPaging
{
    internal static QueryResponse BuildPage(
        GraphQueryEngine.SelectionResult selection,
        QueryPageRequest request,
        QueryCursor? cursor,
        Func<QueryResponse, int> measureBytes,
        int budget)
    {
        if (selection.Groups != null && request.GroupBy.Count > 0)
            return BuildGroupPage(selection, request, cursor, measureBytes, budget);
        var ordered = selection.Rows;
        var skip = 0;
        if (cursor != null)
        {
            while (skip < ordered.Count && Skipped(ordered[skip], cursor))
                skip++;
        }

        var window = ordered.Skip(skip).Take(request.Limit).ToList();

        int DistinctRelationships(IEnumerable<QueryRow> rows) => rows
            .Select(static row => (row.relationship_source_id, row.relationship_target_id, row.relation))
            .Distinct()
            .Count();

        int DistinctSymbols(IEnumerable<QueryRow> rows) => rows
            .Select(static row => row.symbol.symbol_id)
            .Distinct(StringComparer.Ordinal)
            .Count();

        int DistinctSites(IEnumerable<QueryRow> rows)
        {
            var seen = new HashSet<(string Document, int Line, int Column, int EndLine, int EndColumn)>();
            foreach (var row in rows)
                foreach (var site in row.sites)
                    seen.Add((site.document, site.line, site.column, site.end_line, site.end_column));
            return seen.Count;
        }

        QueryResponse Compose(int shownCount)
        {
            var pageRows = window.Take(shownCount).ToList();
            var consumedCount = skip + shownCount;
            var consumedRows = ordered.Take(consumedCount).ToList();
            var consumedSymbols = DistinctSymbols(consumedRows);
            var consumedRelationships = DistinctRelationships(consumedRows);
            var consumedSites = DistinctSites(consumedRows);
            var shownSymbols = DistinctSymbols(pageRows);
            var shownRelationships = DistinctRelationships(pageRows);
            var shownSites = DistinctSites(pageRows);
            var hasMore = consumedCount < ordered.Count;
            string? nextCursor = null;
            string? pageEnd = null;
            if (hasMore)
            {
                if (shownCount > 0)
                    nextCursor = new QueryCursor(request.SnapshotId, request.Fingerprint, KeyOf(pageRows[^1]), null, null).Encode();
                pageEnd = shownCount < window.Count ? PageEnds.Size : PageEnds.Limit;
            }

            var counts = new QueryCounts(
                new QueryCount(selection.MatchedSymbols, selection.ExcludedSymbols, shownSymbols, 0,
                    selection.MatchedSymbols - consumedSymbols, selection.Exact),
                new QueryCount(selection.MatchedRelationships, selection.ExcludedRelationships, shownRelationships, 0,
                    selection.MatchedRelationships - consumedRelationships, selection.Exact),
                new QueryCount(selection.MatchedSites, selection.ExcludedSites, shownSites, 0,
                    selection.MatchedSites - consumedSites, selection.SitesExact));

            return new QueryResponse(
                request.SnapshotId,
                request.Freshness,
                null,
                request.Anchor,
                null,
                request.Unresolved,
                request.Unmodeled,
                selection.Scan,
                counts,
                null,
                pageRows,
                nextCursor,
                pageEnd);
        }

        bool Fits(QueryResponse response) => measureBytes(response) <= budget;

        var shown = PageByteCap.LargestFitting(0, window.Count, count => Fits(Compose(count)));
        return Compose(shown ?? 0);
    }

    private static QueryResponse BuildGroupPage(
        GraphQueryEngine.SelectionResult selection,
        QueryPageRequest request,
        QueryCursor? cursor,
        Func<QueryResponse, int> measureBytes,
        int budget)
    {
        var ordered = selection.Groups!;
        var skip = 0;
        if (cursor != null)
        {
            while (skip < ordered.Count && SkippedGroup(ordered[skip], cursor, request.GroupBy))
                skip++;
        }

        var window = ordered.Skip(skip).Take(request.Limit).ToList();

        void CountGroups(IReadOnlyList<QueryGroup> groups, out int symbols, out int relationships, out int sites)
        {
            var keys = new HashSet<string[]>(groups.Select(group => KeyOf(group, request.GroupBy)),
                KeySequenceComparer.Ordinal);
            var rows = selection.Rows.Where(row => keys.Contains(KeyOf(row, request.GroupBy))).ToList();
            symbols = rows.Select(static row => row.symbol.symbol_id).Distinct(StringComparer.Ordinal).Count();
            relationships = rows
                .Select(static row => (row.relationship_source_id, row.relationship_target_id, row.relation))
                .Distinct()
                .Count();
            var seen = new HashSet<(string Document, int Line, int Column, int EndLine, int EndColumn)>();
            foreach (var row in rows)
                foreach (var site in row.sites)
                    seen.Add((site.document, site.line, site.column, site.end_line, site.end_column));
            sites = seen.Count;
        }

        QueryResponse Compose(int shownCount)
        {
            var pageGroups = window.Take(shownCount).ToList();
            var consumedCount = skip + shownCount;
            var consumedGroups = ordered.Take(consumedCount).ToList();
            CountGroups(pageGroups, out var shownSymbols, out var shownRelationships, out var shownSites);
            CountGroups(consumedGroups, out var consumedSymbols, out var consumedRelationships, out var consumedSites);
            var hasMore = consumedCount < ordered.Count;
            string? nextCursor = null;
            string? pageEnd = null;
            if (hasMore)
            {
                if (shownCount > 0)
                    nextCursor = new QueryCursor(request.SnapshotId, request.Fingerprint,
                        KeyOf(pageGroups[^1], request.GroupBy), null, null).Encode();
                pageEnd = shownCount < window.Count ? PageEnds.Size : PageEnds.Limit;
            }

            var counts = new QueryCounts(
                new QueryCount(selection.MatchedSymbols, selection.ExcludedSymbols, shownSymbols, 0,
                    selection.MatchedSymbols - consumedSymbols, selection.Exact),
                new QueryCount(selection.MatchedRelationships, selection.ExcludedRelationships, shownRelationships, 0,
                    selection.MatchedRelationships - consumedRelationships, selection.Exact),
                new QueryCount(selection.MatchedSites, selection.ExcludedSites, shownSites, 0,
                    selection.MatchedSites - consumedSites, selection.SitesExact));

            return new QueryResponse(
                request.SnapshotId,
                request.Freshness,
                null,
                request.Anchor,
                null,
                request.Unresolved,
                request.Unmodeled,
                selection.Scan,
                counts,
                pageGroups,
                null,
                nextCursor,
                pageEnd);
        }

        bool Fits(QueryResponse response) => measureBytes(response) <= budget;

        var shown = PageByteCap.LargestFitting(0, window.Count, count => Fits(Compose(count)));
        return Compose(shown ?? 0);
    }

    private static bool Skipped(QueryRow row, QueryCursor cursor)
    {
        var comparison = CompareKey(KeyOf(row), cursor.LastKey);
        return cursor.ResumeLine != null ? comparison < 0 : comparison <= 0;
    }

    private static bool SkippedGroup(QueryGroup group, QueryCursor cursor, IReadOnlyList<string> groupBy)
    {
        var comparison = CompareKey(KeyOf(group, groupBy), cursor.LastKey);
        return cursor.ResumeLine != null ? comparison < 0 : comparison <= 0;
    }

    private static string[] KeyOf(QueryGroup group, IReadOnlyList<string> groupBy)
    {
        var values = new List<string>(groupBy.Count + 1) { group.direction };
        foreach (var key in groupBy)
        {
            values.Add(key switch
            {
                QueryGroupKeys.Project => group.project ?? string.Empty,
                QueryGroupKeys.Relation => group.relation ?? string.Empty,
                QueryGroupKeys.DispatchRoute => group.dispatch_route ?? string.Empty,
                _ => string.Empty
            });
        }
        return values.ToArray();
    }

    private static string[] KeyOf(QueryRow row, IReadOnlyList<string> groupBy)
    {
        var values = new List<string>(groupBy.Count + 1) { row.direction };
        foreach (var key in groupBy)
        {
            values.Add(key switch
            {
                QueryGroupKeys.Project => row.symbol.project ?? string.Empty,
                QueryGroupKeys.Relation => row.relation,
                QueryGroupKeys.DispatchRoute => row.dispatch_route,
                _ => string.Empty
            });
        }
        return values.ToArray();
    }

    private static string[] KeyOf(QueryRow row) =>
    [
        row.direction,
        row.dispatch_route,
        row.relation,
        row.symbol.symbol_id,
        row.relationship_source_id,
        row.relationship_target_id
    ];

    private static int CompareKey(string[] left, string[] right)
    {
        var count = Math.Min(left.Length, right.Length);
        for (var index = 0; index < count; index++)
        {
            var comparison = StringComparer.Ordinal.Compare(left[index], right[index]);
            if (comparison != 0)
                return comparison;
        }

        return left.Length.CompareTo(right.Length);
    }
}

internal sealed class KeySequenceComparer : IEqualityComparer<string[]>, IComparer<string[]>
{
    internal static readonly KeySequenceComparer Ordinal = new();

    public bool Equals(string[]? left, string[]? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left == null || right == null)
            return false;
        return Compare(left, right) == 0;
    }

    public int GetHashCode(string[] value)
    {
        var hash = new HashCode();
        foreach (var part in value)
            hash.Add(part, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public int Compare(string[]? left, string[]? right)
    {
        if (ReferenceEquals(left, right))
            return 0;
        if (left == null)
            return -1;
        if (right == null)
            return 1;
        var count = Math.Min(left.Length, right.Length);
        for (var index = 0; index < count; index++)
        {
            var comparison = StringComparer.Ordinal.Compare(left[index], right[index]);
            if (comparison != 0)
                return comparison;
        }
        return left.Length.CompareTo(right.Length);
    }
}

internal static class QueryGroupKeys
{
    internal const string Project = "project";
    internal const string Relation = "relation";
    internal const string DispatchRoute = "dispatch_route";

    internal static readonly string[] Values = [Project, Relation, DispatchRoute];
}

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
