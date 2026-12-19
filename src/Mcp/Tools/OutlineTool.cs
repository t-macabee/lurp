using System.ComponentModel;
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
        [Description("Ceiling in UTF-8 bytes for the compact JSON payload. Omitted or null means no ceiling; at most 400000. Over the ceiling the call fails naming the actual and allowed bytes.")] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var ceiling = McpLimits.RequireOptionalPositiveAtMost(max_bytes, McpLimits.MaxPayloadBytes, "max_bytes");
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

            var pageEnvelope = PageEnvelope.Keyset(declarations.Count, page.TotalCount, page.NextCursor,
                page.NextCursor is null ? null : PageEnds.Limit, cursorObj?.Consumed ?? 0);
            var envelope = new OutlineResponse(snapshotId, freshness, pinned: true, normalized,
                declarations, pageEnvelope);

            return McpToolResult.Success(envelope, ceiling);
        }, cancellationToken);
    }
}

internal sealed record OutlineResponse(
    string snapshot_id, object freshness, bool pinned, string document,
    IReadOnlyList<SurfacePayloads.OutlineDeclarationPayload> declarations, PageEnvelope page);
