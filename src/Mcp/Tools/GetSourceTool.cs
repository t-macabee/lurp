using System.ComponentModel;
using System.Text.Json;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class GetSourceTool
{
    private readonly McpSessionContext _session;

    public GetSourceTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_get_source", Title = "Lurp Get Source", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(GetSourceResponse))]
    [Description("Fetch source text for a document in the pinned snapshot. Supports line windowing: start_line/end_line are 1-based inclusive; context_lines expands symmetrically and is at most 475. When no window is given the whole file is returned; a reply over max_bytes is cut at the last whole line within the budget with truncated=true and end_line naming the last line returned. The text is the stored document text: a byte order mark in the file is not part of it. Pass outline=true to include the declaration outline in the same response; an outline that does not fit beside the source is cut with outline_page.page_end=size, and lurp_outline continues it from outline_page.next_cursor; compiler-generated members (record Equals, ToString and similar) are not listed.")]
    public CallToolResult LurpGetSource(
        [McpRequired, Description("Document path relative to the directory containing the solution, with forward slashes.")] string? document = null,
        [Description("1-based start line (inclusive).")] int? start_line = null,
        [Description("1-based end line (inclusive).")] int? end_line = null,
        [Description("Lines of context around the window (default 3, max 475).")] int? context_lines = null,
        string? snapshot_id = null,
        bool? outline = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            var normalized = HandlerBootstrap.NormalizeDocumentPath(document);
            if (string.IsNullOrEmpty(normalized))
                throw new McpProtocolException("document is required.", McpErrorCode.InvalidParams);

            if (start_line.HasValue && start_line.Value < 1)
                throw new McpProtocolException("start_line must be a positive integer (>=1).", McpErrorCode.InvalidParams);
            if (end_line.HasValue && end_line.Value < 1)
                throw new McpProtocolException("end_line must be a positive integer (>=1).", McpErrorCode.InvalidParams);
            if (context_lines.HasValue && context_lines.Value < 0)
                throw new McpProtocolException("context_lines must be a non-negative integer.", McpErrorCode.InvalidParams);
            McpLimits.RequireAtMost(context_lines, McpLimits.MaxContextLines, "context_lines");
            if (context_lines.HasValue && start_line == null && end_line == null)
                throw new McpProtocolException("context_lines requires start_line or end_line.", McpErrorCode.InvalidParams);
            if (start_line.HasValue && end_line.HasValue && start_line.Value > end_line.Value)
                throw new McpProtocolException("start_line must be <= end_line.", McpErrorCode.InvalidParams);

            SourceSlice? slice;
            try
            {
                slice = store.GetSourceSlice(normalized, snapshotId, start_line, end_line, context_lines);
            }
            catch (SourceLineOutOfRangeException ex)
            {
                throw new McpProtocolException(
                    $"start_line {ex.RequestedStartLine} is beyond the last line ({ex.TotalLines}) of '{normalized}'.",
                    McpErrorCode.InvalidParams);
            }

            if (slice == null)
                throw new McpProtocolException(DocumentMessages.NotFound(normalized, snapshotId), McpErrorCode.InvalidParams);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            List<SurfacePayloads.OutlineDeclarationPayload>? outlinePayload = null;
            DeclarationOutlinePage? outlinePage = null;
            if (outline == true)
            {
                try
                {
                    outlinePage = store.GetDeclarationsOutline(normalized, snapshotId, false, OutlineHandler.DefaultLimit, null);
                    outlinePayload = outlinePage?.Items.Select(SurfacePayloads.OutlineDeclaration).ToList();
                }
                catch (ArgumentException ex)
                {
                    throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
                }
            }

            var lineEnds = new List<int>();
            for (var i = 0; i < slice.Source.Length; i++)
            {
                if (slice.Source[i] == '\n')
                    lineEnds.Add(i + 1);
            }
            if (lineEnds.Count == 0 || lineEnds[^1] < slice.Source.Length)
                lineEnds.Add(slice.Source.Length);

            GetSourceResponse Compose(int lineCount, int outlineCount)
            {
                var full = lineCount == lineEnds.Count;
                var text = slice.Source[..lineEnds[lineCount - 1]];
                var endLine = full ? slice.EndLine : slice.StartLine + lineCount - 1;
                return new GetSourceResponse(snapshotId, freshness, pinned: true,
                    text, normalized, slice.StartLine, endLine, slice.TotalLines, !full,
                    outlinePayload?.Take(outlineCount).ToList(), ComposeOutlinePage(outlineCount));
            }

            PageEnvelope? ComposeOutlinePage(int outlineCount)
            {
                if (outlinePage == null)
                    return null;
                var next = outlinePage.CursorAfter(outlineCount, snapshotId, normalized, false);
                var pageEnd = next is null ? null : outlineCount < outlinePage.Items.Count ? PageEnds.Size : PageEnds.Limit;
                return PageEnvelope.Offset(outlineCount, outlinePage.TotalCount, 0, next, pageEnd);
            }

            bool Fits(int lineCount, int outlineCount, int maxBytes) =>
                PageByteCap.Utf8Bytes(JsonSerializer.Serialize(Compose(lineCount, outlineCount), LurpJsonOptions.Compact)) <= maxBytes;

            var keptOutline = outlinePayload?.Count ?? 0;
            if (keptOutline > 0 && !Fits(lineEnds.Count, keptOutline, budget))
            {
                var reservedLines = PageByteCap.LargestFitting(1, lineEnds.Count, count => Fits(count, 0, budget / 2)) ?? 1;
                keptOutline = PageByteCap.LargestFitting(0, keptOutline, count => Fits(reservedLines, count, budget)) ?? 0;
            }

            var keptLines = PageByteCap.LargestFitting(1, lineEnds.Count, count => Fits(count, keptOutline, budget)) ?? 1;
            return McpToolResult.Success(Compose(keptLines, keptOutline), budget);
        }, cancellationToken);
    }
}

internal sealed record GetSourceResponse(
    string snapshot_id, object freshness, bool pinned, string source, string document,
    int start_line, int end_line, int total_lines, bool truncated,
    IReadOnlyList<SurfacePayloads.OutlineDeclarationPayload>? outline,
    PageEnvelope? outline_page);
