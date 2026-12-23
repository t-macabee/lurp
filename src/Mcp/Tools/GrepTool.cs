using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class GrepTool
{
    private readonly McpSessionContext _session;

    public GrepTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_grep", Title = "Lurp Grep", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(GrepResponse))]
    [Description("Literal/exact-text search over source content in the pinned snapshot. Returns per-occurrence results with 1-based start_line/end_line and 0-based start_column/end_column plus the full line_text. Use this instead of lurp_search when you need the exact line where a string appears. Supports pagination via cursor and case-insensitive search via ignore_case. page carries the pagination envelope, with page.total as the total match count.")]
    public CallToolResult LurpGrep(
        [McpRequired, Description("Literal text to find.")] string? query = null,
        [Description("Most matches per page (default 50, max 500).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor.")] string? cursor = null,
        [Description("Make the search case-insensitive (default false).")] bool? ignore_case = null,
        [Description("Include source-generated documents.")] bool? include_generated = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            if (string.IsNullOrEmpty(query))
                throw new McpProtocolException("query is required.", McpErrorCode.InvalidParams);

            var limitVal = McpLimits.RequirePositiveAtMost(limit, Lurp.Handlers.GrepHandler.DefaultLimit, McpLimits.MaxLimit, "limit");

            var ignoreCase = ignore_case ?? false;
            var includeGenerated = include_generated ?? false;

            var cursorObj = McpSessionContext.DecodeCursor(cursor, TextSearchCursor.TryDecode);

            TextSearchPage page;
            try
            {
                page = store.SearchTextPage(query, snapshotId, limitVal, includeGenerated, ignoreCase, cursorObj);
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var results = page.Items.Select(r => new GrepMatch(
                r.DocumentPath, r.StartLine, r.StartColumn, r.EndLine, r.EndColumn, r.LineText)).ToList();
            var fingerprint = TextSearchCursor.ComputeFingerprint(query, includeGenerated, ignoreCase);
            string? CursorAfter(int kept) => kept < page.Items.Count
                ? new TextSearchCursor(snapshotId, fingerprint, page.Items[kept - 1].DocumentPath, page.Items[kept - 1].StartOffset)
                {
                    Consumed = page.ConsumedBefore + kept
                }.Encode()
                : page.NextCursor;

            GrepResponse Compose(int kept)
            {
                var next = CursorAfter(kept);
                var pageEnd = next is null ? null : kept < page.Items.Count ? PageEnds.Size : PageEnds.Limit;
                return new GrepResponse(snapshotId, freshness, pinned: true, query, ignoreCase,
                    results.Take(kept).ToList(), PageEnvelope.Keyset(kept, page.TotalCount, next, pageEnd, page.ConsumedBefore));
            }

            return McpToolResult.Paged(page.Items.Count, Compose, budget);
        }, cancellationToken);
    }
}

internal sealed record GrepResponse(
    string snapshot_id, object freshness, bool pinned, string query, bool ignore_case,
    IReadOnlyList<GrepMatch> results, PageEnvelope page);

internal sealed record GrepMatch(
    string document_path, int start_line, int start_column, int end_line, int end_column, string line_text);
