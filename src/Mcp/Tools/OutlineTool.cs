using System.ComponentModel;
using System.Text.Json;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class OutlineTool
{
    private readonly McpSessionContext _session;

    public OutlineTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_outline", Title = "Lurp Outline", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(OutlineResponse))]
    [Description("List declarations in a document with 1-based line spans. Ordered by full_start. Linked-file copies of the same span collapse to one row per span, preferring the owning project. Supports pagination via limit/cursor and filtering generated declarations. page carries the pagination envelope, with page.total as the total match count. Compiler-generated members (record Equals, ToString and similar) are not listed.")]
    public CallToolResult LurpOutline(
        [McpRequired] string? document = null,
        bool? include_generated = null,
        int? limit = null,
        string? cursor = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            var normalized = Lurp.Handlers.HandlerBootstrap.NormalizeDocumentPath(document);
            if (string.IsNullOrEmpty(normalized))
                throw new McpProtocolException("document is required.", McpErrorCode.InvalidParams);

            var includeGenerated = include_generated ?? false;
            var limitVal = McpLimits.RequirePositiveAtMost(limit, OutlineHandler.DefaultLimit, McpLimits.MaxLimit, "limit");

            var cursorObj = McpSessionContext.DecodeCursor(cursor, OutlineCursor.TryDecode);

            DeclarationOutlinePage? page;
            try
            {
                page = store.GetDeclarationsOutline(normalized, snapshotId, includeGenerated, limitVal, cursorObj);
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }

            if (page == null)
                throw new McpProtocolException(DocumentMessages.NotFound(normalized, snapshotId), McpErrorCode.InvalidParams);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var declarations = page.Items.Select(SurfacePayloads.OutlineDeclaration).ToList();
            var fingerprint = OutlineCursor.ComputeFingerprint(normalized, includeGenerated);
            string? CursorAfter(int kept)
            {
                if (kept >= page.Items.Count)
                    return page.NextCursor;
                var last = page.Items[kept - 1];
                return new OutlineCursor(snapshotId, fingerprint, last.FullStart, last.SymbolId, last.FullEnd)
                {
                    Consumed = (cursorObj?.Consumed ?? 0) + kept
                }.Encode();
            }

            OutlineResponse Compose(int kept)
            {
                var next = CursorAfter(kept);
                var pageEnd = next is null ? null : kept < page.Items.Count ? PageEnds.Size : PageEnds.Limit;
                return new OutlineResponse(snapshotId, freshness, pinned: true, normalized,
                    declarations.Take(kept).ToList(),
                    PageEnvelope.Keyset(kept, page.TotalCount, next, pageEnd, cursorObj?.Consumed ?? 0));
            }

            var fitting = page.Items.Count == 0
                ? 0
                : PageByteCap.LargestFitting(1, page.Items.Count,
                    count => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(Compose(count), LurpJsonOptions.Compact)) <= budget) ?? 1;

            return McpToolResult.Success(Compose(fitting), budget);
        }, cancellationToken);
    }
}

internal sealed record OutlineResponse(
    string snapshot_id, object freshness, bool pinned, string document,
    IReadOnlyList<SurfacePayloads.OutlineDeclarationPayload> declarations, PageEnvelope page);
