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
    IReadOnlyList<QuerySource>? sources,
    PageEnvelope page);

internal sealed record QueryAnchor(
    string symbol_id,
    string? fqn,
    string kind,
    string? project,
    string? signature,
    IReadOnlyList<QuerySpan> spans,
    int line_count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? external = null);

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

internal sealed record QuerySourceRange(
    int start_line,
    int end_line,
    bool delivered);

internal sealed record QuerySource(
    string id,
    string document,
    int start_line,
    int end_line,
    string text,
    IReadOnlyList<QuerySourceRange>? ranges);

internal sealed record QueryEvidenceEntry(
    string view,
    IReadOnlyList<string>? source_ids,
    string? reason,
    int? site);

internal sealed record QueryRow(
    string direction,
    string dispatch_route,
    string relation,
    string provenance,
    QueryRowSymbol symbol,
    [property: JsonIgnore] string RelationshipSourceId,
    [property: JsonIgnore] string RelationshipTargetId,
    int site_count,
    bool unlocated,
    IReadOnlyList<QueryRowSite> sites,
    IReadOnlyList<QueryEvidenceEntry> evidence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? shortened = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? relationship = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? direct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? inclusion_reason = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? relationship_source_id => UnlessSymbol(RelationshipSourceId);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? relationship_target_id => UnlessSymbol(RelationshipTargetId);

    private string? UnlessSymbol(string id) =>
        string.Equals(id, symbol.symbol_id, StringComparison.Ordinal) ? null : id;
}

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
    IReadOnlyList<string> GroupBy,
    string Evidence,
    string? EvidenceNameContains);

internal static class QueryPaging
{
    internal static QueryResponse BuildPage(
        GraphQueryEngine.SelectionResult selection,
        QueryPageRequest request,
        QueryCursor? cursor,
        QueryEvidence? evidence,
        Func<QueryResponse, int> measureBytes,
        int budget,
        CancellationToken token = default)
    {
        if (selection.Groups != null && request.GroupBy.Count > 0)
            return BuildGroupPage(selection, request, cursor, evidence, measureBytes, budget, token);
        return BuildRowPage(selection, request, cursor, evidence, measureBytes, budget, token);
    }

    private static bool NameMatches(QueryRow row, string? contains)
    {
        if (contains == null)
            return true;
        var simpleName = SymbolSearchNames.SimpleName(
            SymbolId.DocCommentIdOf(row.symbol.symbol_id),
            row.symbol.fqn ?? row.symbol.symbol_id);
        return simpleName.Contains(contains, StringComparison.OrdinalIgnoreCase);
    }

    private static int DistinctRelationships(IEnumerable<QueryRow> rows) => rows
        .Select(static row => (row.RelationshipSourceId, row.RelationshipTargetId, row.relation))
        .Distinct()
        .Count();

    private static int DistinctSymbols(IEnumerable<QueryRow> rows) => rows
        .Select(static row => row.symbol.symbol_id)
        .Distinct(StringComparer.Ordinal)
        .Count();

    private static int DistinctSites(IEnumerable<QueryRow> rows,
        IReadOnlyDictionary<(string Source, string Target, string Kind), IReadOnlyList<QueryRowSite>> sitesByRelationship)
    {
        var seen = new HashSet<(string Document, int Line, int Column, int EndLine, int EndColumn)>();
        foreach (var row in rows)
        {
            if (!sitesByRelationship.TryGetValue(
                    (row.RelationshipSourceId, row.RelationshipTargetId, row.relation), out var sites))
                continue;
            foreach (var site in sites)
                seen.Add((site.document, site.line, site.column, site.end_line, site.end_column));
        }
        return seen.Count;
    }

    private static QueryResponse BuildRowPage(
        GraphQueryEngine.SelectionResult selection,
        QueryPageRequest request,
        QueryCursor? cursor,
        QueryEvidence? evidence,
        Func<QueryResponse, int> measureBytes,
        int budget,
        CancellationToken token)
    {
        var ordered = selection.Rows;
        var skip = 0;
        if (cursor != null)
        {
            if (cursor.RowPosition != null || cursor.Position >= ordered.Count ||
                cursor.KeyHash != CursorUtils.KeyHash(KeyOf(ordered[cursor.Position])))
                throw QueryCursor.Mismatch();
            skip = cursor.ResumeLine != null ? cursor.Position : cursor.Position + 1;
        }

        var window = ordered.Skip(skip).Take(request.Limit).ToList();
        var listedInWindow = request.EvidenceNameContains == null
            ? window
            : window.Where(row => NameMatches(row, request.EvidenceNameContains)).ToList();
        QueryEvidencePrepared? prepared = null;
        if (evidence != null && listedInWindow.Count > 0)
            prepared = evidence.Prepare(listedInWindow, token);
        var allowedListed = prepared?.AllowedRowCount ?? listedInWindow.Count;
        var sourceCapCut = prepared?.SourceCapStop == true && allowedListed < listedInWindow.Count;
        var cap = window.Count;
        if (sourceCapCut)
        {
            var cutRow = listedInWindow[allowedListed];
            cap = window.IndexOf(cutRow);
        }

        var resumed = cursor?.ResumeLine != null;

        QueryResponse Compose(int shownCount, int? shortenFirstLines, bool dropFirstEvidence = false)
        {
            var pageBase = window.Take(shownCount).ToList();
            var table = new QuerySourceTable();
            var pageRows = new List<QueryRow>(pageBase.Count);
            var shortenedRows = new List<QueryRow>();
            bool droppedFirst = false;
            int? shortenedPosition = null;
            int? shortenPart = null;
            int? shortenLine = null;
            var listedIndex = 0;

            for (var index = 0; index < pageBase.Count; index++)
            {
                var row = pageBase[index];
                if (request.EvidenceNameContains != null && !NameMatches(row, request.EvidenceNameContains))
                    continue;
                var isFirst = listedIndex == 0;
                listedIndex++;
                if (isFirst && dropFirstEvidence)
                {
                    droppedFirst = true;
                    shortenedRows.Add(row);
                    pageRows.Add(row with { evidence = [], shortened = true });
                    continue;
                }
                if (evidence == null || prepared == null)
                {
                    pageRows.Add(row);
                    continue;
                }

                var isResumed = resumed && index == 0;
                int? resumePart = isResumed ? cursor!.ResumePartIndex : null;
                int? resumeLine = isResumed ? cursor!.ResumeLine : null;
                int? maxLines = isFirst && shortenFirstLines != null ? shortenFirstLines : null;
                var rendered = prepared.Render(row, table, resumePart, resumeLine, maxLines);
                if (rendered.Shortened)
                {
                    shortenedRows.Add(row);
                    if (isFirst)
                    {
                        shortenedPosition = skip + index;
                        shortenPart = rendered.ResumePartIndex;
                        shortenLine = rendered.ResumeLine;
                    }
                }

                pageRows.Add(row with
                {
                    evidence = rendered.Entries,
                    shortened = rendered.Shortened ? true : row.shortened
                });
            }

            var consumedCount = shortenedPosition ?? (pageBase.Count > 0
                ? skip + pageBase.Count
                : cursor == null ? 0 : cursor.Position + 1);
            var consumedRows = ordered.Take(consumedCount).ToList();
            var hasMore = consumedCount < ordered.Count;

            string? nextCursor = null;
            string? pageEnd = null;
            if (hasMore)
            {
                if (shortenedPosition is { } position)
                {
                    nextCursor = RowCursor(request.SnapshotId, request.Fingerprint, position,
                        ordered[position], shortenPart, shortenLine);
                    pageEnd = PageEnds.Size;
                }
                else if (pageBase.Count > 0)
                {
                    nextCursor = RowCursor(request.SnapshotId, request.Fingerprint, consumedCount - 1,
                        pageBase[^1]);
                    if (sourceCapCut && shownCount >= cap)
                        pageEnd = PageEnds.SourceCap;
                    else if (shownCount < window.Count || droppedFirst)
                        pageEnd = PageEnds.Size;
                    else
                        pageEnd = PageEnds.Limit;
                }
                else
                {
                    pageEnd = PageEnds.Size;
                }
            }

            var shownBase = resumed ? pageBase.Skip(1).ToList() : pageBase;
            var consumedSymbols = DistinctSymbols(consumedRows);
            var consumedRelationships = DistinctRelationships(consumedRows);
            var consumedSites = DistinctSites(consumedRows, selection.SitesByRelationship);
            var shownSymbols = DistinctSymbols(shownBase);
            var shownRelationships = DistinctRelationships(shownBase);
            var shownSites = DistinctSites(shownBase, selection.SitesByRelationship);
            var shortenedSymbols = shortenedRows.Select(static row => row.symbol.symbol_id)
                .Distinct(StringComparer.Ordinal).Count();

            var counts = new QueryCounts(
                new QueryCount(selection.MatchedSymbols, selection.ExcludedSymbols, shownSymbols,
                    shortenedSymbols, selection.MatchedSymbols - consumedSymbols, selection.Exact),
                new QueryCount(selection.MatchedRelationships, selection.ExcludedRelationships, shownRelationships,
                    shortenedRows.Count, selection.MatchedRelationships - consumedRelationships, selection.Exact),
                new QueryCount(selection.MatchedSites, selection.ExcludedSites, shownSites,
                    0, selection.MatchedSites - consumedSites, selection.SitesExact));
            var pageTotal = selection.Exact ? ordered.Count : (int?)null;
            var pageEnvelope = PageEnvelope.Keyset(pageRows.Count, pageTotal, nextCursor, pageEnd,
                consumedCount - pageRows.Count);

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
                evidence != null ? table.Sources : null,
                pageEnvelope);
        }

        bool Fits(QueryResponse response) => measureBytes(response) <= budget;

        var full = PageByteCap.LargestFitting(0, cap, count => Fits(Compose(count, null)));
        if (full is { } fullCount && fullCount > 0)
            return Compose(fullCount, null);

        var canShortenFirst = false;
        if (window.Count > 0 && evidence != null && prepared != null && cap > 0 &&
            evidence.Level == QueryEvidenceLevels.MemberBody)
        {
            var resumePart = resumed ? cursor!.ResumePartIndex : null;
            var resumeLine = resumed ? cursor!.ResumeLine : null;
            var totalLines = prepared.BodyLineCount(window[0], resumePart, resumeLine);
            if (totalLines > 0)
            {
                canShortenFirst = true;
                var lowLine = resumed ? 1 : 0;
                var highLine = totalLines - 1;
                if (highLine >= lowLine)
                {
                    var best = PageByteCap.LargestFitting(lowLine, highLine,
                        count => Fits(Compose(1, count)));
                    if (best is { } lines)
                        return Compose(1, lines);
                }
            }
        }

        if (window.Count > 0 && resumed)
            return Compose(1, null, dropFirstEvidence: evidence != null);
        if (window.Count > 0)
            return SmallerPage(Compose(1, null), canShortenFirst ? Compose(1, 0) : null, measureBytes);

        return Compose(0, null);
    }

    private static QueryResponse SmallerPage(QueryResponse whole, QueryResponse? shortened,
        Func<QueryResponse, int> measureBytes) =>
        shortened != null && measureBytes(shortened) < measureBytes(whole) ? shortened : whole;

    private static QueryResponse BuildGroupPage(
        GraphQueryEngine.SelectionResult selection,
        QueryPageRequest request,
        QueryCursor? cursor,
        QueryEvidence? evidence,
        Func<QueryResponse, int> measureBytes,
        int budget,
        CancellationToken token)
    {
        var ordered = selection.Groups!;
        var groupBy = request.GroupBy;
        var listRows = evidence != null && request.EvidenceNameContains != null;

        List<QueryRow> ListRows(QueryGroup group)
        {
            if (!listRows)
                return [];
            var key = KeyOf(group, groupBy);
            return selection.Rows.Where(row =>
                    KeySequenceComparer.Ordinal.Equals(KeyOf(row, groupBy), key) &&
                    NameMatches(row, request.EvidenceNameContains))
                .ToList();
        }

        var startGroup = 0;
        var startRowIndex = 0;
        string[]? resumedRowKey = null;
        int? resumedPart = null;
        int? resumedLine = null;
        if (cursor != null)
        {
            if (cursor.Position >= ordered.Count)
                throw QueryCursor.Mismatch();
            var groupKey = KeyOf(ordered[cursor.Position], groupBy);
            if (cursor.RowPosition is not { } rowPosition)
            {
                if (cursor.KeyHash != CursorUtils.KeyHash(groupKey))
                    throw QueryCursor.Mismatch();
                startGroup = cursor.Position + 1;
            }
            else
            {
                var rows = ListRows(ordered[cursor.Position]);
                if (rowPosition >= rows.Count ||
                    cursor.KeyHash != CursorUtils.KeyHash([.. groupKey, .. KeyOf(rows[rowPosition])]))
                    throw QueryCursor.Mismatch();
                startGroup = cursor.Position;
                startRowIndex = cursor.ResumeLine != null ? rowPosition : rowPosition + 1;
                if (cursor.ResumeLine != null)
                {
                    resumedRowKey = KeyOf(rows[rowPosition]);
                    resumedPart = cursor.ResumePartIndex;
                    resumedLine = cursor.ResumeLine;
                }
                else if (startRowIndex >= rows.Count)
                {
                    startGroup++;
                    startRowIndex = 0;
                }
            }
        }

        var continuesGroup = cursor?.RowPosition != null && startGroup == cursor.Position;
        var windowGroups = ordered.Skip(startGroup).Take(request.Limit).ToList();
        var listedRowsByGroup = new List<List<QueryRow>>(windowGroups.Count);
        for (var index = 0; index < windowGroups.Count; index++)
        {
            var rows = ListRows(windowGroups[index]);
            if (index == 0 && startRowIndex > 0)
                rows = rows.Skip(startRowIndex).ToList();
            listedRowsByGroup.Add(rows);
        }

        var flatRows = listedRowsByGroup.SelectMany(static rows => rows).ToList();
        QueryEvidencePrepared? prepared = null;
        if (evidence != null && flatRows.Count > 0)
            prepared = evidence.Prepare(flatRows, token);
        var allowedFlat = prepared?.AllowedRowCount ?? flatRows.Count;
        var sourceCapCut = prepared?.SourceCapStop == true && allowedFlat < flatRows.Count;
        var allowedPerGroup = new List<int>(listedRowsByGroup.Count);
        var offset = 0;
        foreach (var rows in listedRowsByGroup)
        {
            allowedPerGroup.Add(Math.Clamp(allowedFlat - offset, 0, rows.Count));
            offset += rows.Count;
        }

        var capCeiling = 0;
        while (capCeiling < windowGroups.Count &&
               allowedPerGroup[capCeiling] == listedRowsByGroup[capCeiling].Count)
            capCeiling++;

        int FirstRowIndex(int windowIndex) => windowIndex == 0 ? startRowIndex : 0;

        string GroupCursor(int position, int? rowPosition = null, QueryRow? row = null,
            int? resumePart = null, int? resumeLine = null)
        {
            var groupKey = KeyOf(ordered[position], groupBy);
            return new QueryCursor(request.SnapshotId, request.Fingerprint, position, rowPosition,
                CursorUtils.KeyHash(row == null ? groupKey : [.. groupKey, .. KeyOf(row)]),
                resumePart, resumeLine).Encode();
        }

        void CountGroups(IReadOnlyList<QueryGroup> groups, out int symbols, out int relationships, out int sites)
        {
            var keys = new HashSet<string[]>(groups.Select(group => KeyOf(group, groupBy)),
                KeySequenceComparer.Ordinal);
            var rows = selection.Rows.Where(row => keys.Contains(KeyOf(row, groupBy))).ToList();
            symbols = DistinctSymbols(rows);
            relationships = DistinctRelationships(rows);
            sites = DistinctSites(rows, selection.SitesByRelationship);
        }

        QueryResponse Compose(int fullGroups, int boundaryRows, int? shortenLines, out bool shortened,
            bool dropBoundaryEvidence = false)
        {
            var shortenedFlag = false;
            int? shortenPart = null;
            int? shortenLine = null;
            var table = new QuerySourceTable();
            var pageGroups = new List<QueryGroup>();
            var boundaryGroupRendered = new List<QueryRow>();
            QueryGroup? boundaryGroup = null;

            QueryRow RenderRow(QueryRow row, bool isBoundaryFirst, bool applyShorten)
            {
                if (evidence == null || prepared == null)
                    return row;
                var isResumed = resumedRowKey != null &&
                                KeySequenceComparer.Ordinal.Compare(KeyOf(row), resumedRowKey) == 0;
                int? resumePart = isResumed ? resumedPart : null;
                int? resumeLine = isResumed ? resumedLine : null;
                int? maxLines = applyShorten ? shortenLines : null;
                var rendered = prepared.Render(row, table, resumePart, resumeLine, maxLines);
                if (rendered.Shortened)
                {
                    shortenedFlag = true;
                    if (isBoundaryFirst)
                    {
                        shortenPart = rendered.ResumePartIndex;
                        shortenLine = rendered.ResumeLine;
                    }
                }
                return row with
                {
                    evidence = rendered.Entries,
                    shortened = rendered.Shortened ? true : row.shortened
                };
            }

            for (var index = 0; index < fullGroups; index++)
            {
                var group = windowGroups[index];
                var rows = listedRowsByGroup[index].Select(row => RenderRow(row, false, false)).ToList();
                pageGroups.Add(group with { rows = rows });
            }

            if (boundaryRows > 0 && fullGroups < windowGroups.Count)
            {
                var group = windowGroups[fullGroups];
                var sourceRows = listedRowsByGroup[fullGroups].Take(boundaryRows).ToList();
                if (dropBoundaryEvidence && sourceRows.Count > 0)
                {
                    boundaryGroupRendered.Add(sourceRows[0] with { evidence = [], shortened = true });
                }
                else
                {
                    for (var index = 0; index < sourceRows.Count; index++)
                        boundaryGroupRendered.Add(RenderRow(sourceRows[index], index == 0, index == 0 && shortenLines != null));
                }
                boundaryGroup = group with { rows = boundaryGroupRendered };
                pageGroups.Add(boundaryGroup);
            }

            var boundaryIncluded = boundaryRows > 0 && fullGroups < windowGroups.Count;
            var boundaryComplete = boundaryIncluded &&
                                   !shortenedFlag &&
                                   boundaryRows >= listedRowsByGroup[fullGroups].Count;
            var consumedCount = startGroup + fullGroups + (boundaryComplete ? 1 : 0);
            var consumedGroups = ordered.Take(Math.Min(ordered.Count, consumedCount)).ToList();
            var shownGroups = continuesGroup && pageGroups.Count > 0 ? pageGroups.Skip(1).ToList() : pageGroups;
            CountGroups(shownGroups, out var shownSymbols, out var shownRelationships, out var shownSites);
            CountGroups(consumedGroups, out var consumedSymbols, out var consumedRelationships, out var consumedSites);
            var shortenedSymbols = pageGroups
                .SelectMany(static group => group.rows)
                .Where(static row => row.shortened == true)
                .Select(static row => row.symbol.symbol_id)
                .Distinct(StringComparer.Ordinal)
                .Count();
            var shortenedRelationships = pageGroups
                .SelectMany(static group => group.rows)
                .Count(static row => row.shortened == true);

            string? nextCursor = null;
            string? pageEnd = null;

            shortened = shortenedFlag;
            if (shortened && boundaryRows > 0 && fullGroups < windowGroups.Count)
            {
                nextCursor = GroupCursor(startGroup + fullGroups, FirstRowIndex(fullGroups),
                    boundaryGroupRendered[0], shortenPart, shortenLine);
                pageEnd = PageEnds.Size;
            }
            else if (boundaryRows > 0 && fullGroups < windowGroups.Count)
            {
                var rowsTotal = listedRowsByGroup[fullGroups].Count;
                var allowed = allowedPerGroup[fullGroups];
                var moreRows = boundaryRows < rowsTotal;
                var moreGroups = fullGroups + 1 < windowGroups.Count || startGroup + fullGroups + 1 < ordered.Count;
                if (moreRows || moreGroups)
                {
                    pageEnd = boundaryRows == allowed && moreRows && sourceCapCut
                        ? PageEnds.SourceCap
                        : PageEnds.Size;
                    nextCursor = moreRows
                        ? GroupCursor(startGroup + fullGroups, FirstRowIndex(fullGroups) + boundaryRows - 1,
                            boundaryGroupRendered[^1])
                        : GroupCursor(startGroup + fullGroups);
                }
            }
            else
            {
                var consumedGroupIndex = startGroup + fullGroups;
                var hasMore = consumedGroupIndex < ordered.Count;
                if (hasMore)
                {
                    if (fullGroups == windowGroups.Count)
                        pageEnd = PageEnds.Limit;
                    else if (fullGroups < capCeiling)
                        pageEnd = PageEnds.Size;
                    else if (sourceCapCut && fullGroups < allowedPerGroup.Count && allowedPerGroup[fullGroups] == 0)
                        pageEnd = PageEnds.SourceCap;
                    else
                        pageEnd = PageEnds.Size;

                    if (fullGroups > 0)
                        nextCursor = GroupCursor(consumedGroupIndex - 1);
                }
            }

            var counts = new QueryCounts(
                new QueryCount(selection.MatchedSymbols, selection.ExcludedSymbols, shownSymbols,
                    shortenedSymbols, selection.MatchedSymbols - consumedSymbols, selection.Exact),
                new QueryCount(selection.MatchedRelationships, selection.ExcludedRelationships, shownRelationships,
                    shortenedRelationships, selection.MatchedRelationships - consumedRelationships, selection.Exact),
                new QueryCount(selection.MatchedSites, selection.ExcludedSites, shownSites,
                    0, selection.MatchedSites - consumedSites, selection.SitesExact));
            var pageTotal = selection.Exact ? ordered.Count : (int?)null;
            var pageEnvelope = PageEnvelope.Keyset(pageGroups.Count, pageTotal, nextCursor, pageEnd,
                consumedCount - pageGroups.Count);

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
                evidence != null ? table.Sources : null,
                pageEnvelope);
        }

        bool Fits(QueryResponse response) => measureBytes(response) <= budget;

        var fullFitting = PageByteCap.LargestFitting(0, capCeiling, count =>
            Fits(Compose(count, 0, null, out _)));
        var fullGroups = fullFitting ?? 0;
        if (fullFitting is { } exactFull && exactFull == windowGroups.Count)
            return Compose(exactFull, 0, null, out _);

        if (fullGroups < windowGroups.Count)
        {
            var boundaryMax = allowedPerGroup[fullGroups];
            var boundaryAll = listedRowsByGroup[fullGroups].Count;
            if (boundaryMax > 0)
            {
                var bestRows = PageByteCap.LargestFitting(1, boundaryMax, count =>
                    Fits(Compose(fullGroups, count, null, out _)));
                if (bestRows is { } rowsFit)
                    return Compose(fullGroups, rowsFit, null, out _);
            }

            var isResumed = resumedRowKey != null && boundaryAll > 0 &&
                            KeySequenceComparer.Ordinal.Equals(KeyOf(listedRowsByGroup[fullGroups][0]), resumedRowKey);
            var canShortenFirst = false;
            if (boundaryMax > 0 && boundaryAll > 0 && evidence != null && prepared != null &&
                evidence.Level == QueryEvidenceLevels.MemberBody)
            {
                var firstRow = listedRowsByGroup[fullGroups][0];
                var totalLines = prepared.BodyLineCount(firstRow,
                    isResumed ? resumedPart : null, isResumed ? resumedLine : null);
                if (totalLines > 0)
                {
                    canShortenFirst = true;
                    var lowLine = isResumed ? 1 : 0;
                    var highLine = totalLines - 1;
                    if (highLine >= lowLine)
                    {
                        var bestLines = PageByteCap.LargestFitting(lowLine, highLine, lines =>
                            Fits(Compose(fullGroups, 1, lines, out _)));
                        if (bestLines is { } linesFit)
                            return Compose(fullGroups, 1, linesFit, out _);
                    }
                }
            }

            if (boundaryMax > 0 && isResumed)
                return Compose(fullGroups, 1, null, out _, dropBoundaryEvidence: evidence != null);
            if (fullGroups == 0 && boundaryMax > 0)
                return SmallerPage(Compose(fullGroups, 1, null, out _),
                    canShortenFirst ? Compose(fullGroups, 1, 0, out _) : null, measureBytes);
        }

        if (fullGroups == 0 && windowGroups.Count > 0 && listedRowsByGroup[0].Count == 0)
            return Compose(1, 0, null, out _);
        if (fullGroups > 0)
            return Compose(fullGroups, 0, null, out _);
        var fallbackRows = fullGroups < windowGroups.Count && listedRowsByGroup[fullGroups].Count > 0 ? 1 : 0;
        return Compose(fullGroups, fallbackRows, null, out _);
    }

    internal static string RowCursor(string snapshotId, string fingerprint, int position, QueryRow row,
        int? resumePart = null, int? resumeLine = null) =>
        new QueryCursor(snapshotId, fingerprint, position, null, CursorUtils.KeyHash(KeyOf(row)),
            resumePart, resumeLine).Encode();

    private static string[] KeyOf(QueryGroup group, IReadOnlyList<string> groupBy) =>
        QueryGroupKeys.Key(group.direction, group.project, group.relation, group.dispatch_route, groupBy);

    private static string[] KeyOf(QueryRow row, IReadOnlyList<string> groupBy) =>
        QueryGroupKeys.Key(row.direction, row.symbol.project, row.relation, row.dispatch_route, groupBy);

    private static string[] KeyOf(QueryRow row) =>
    [
        row.direction,
        row.dispatch_route,
        row.relation,
        row.symbol.symbol_id,
        row.RelationshipSourceId,
        row.RelationshipTargetId
    ];

    internal static int? LargestFittingCount(int low, int high, Func<int, int> measure, int budget) =>
        PageByteCap.LargestFitting(low, high, count => measure(count) <= budget);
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

    internal static string[] Key(string direction, string? project, string? relation,
        string? dispatchRoute, IReadOnlyList<string> groupBy)
    {
        var values = new string[groupBy.Count + 1];
        values[0] = direction;
        for (var index = 0; index < groupBy.Count; index++)
        {
            values[index + 1] = groupBy[index] switch
            {
                Project => project ?? string.Empty,
                Relation => relation ?? string.Empty,
                DispatchRoute => dispatchRoute ?? string.Empty,
                _ => string.Empty
            };
        }
        return values;
    }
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
