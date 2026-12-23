using System.ComponentModel;
using System.Text.Json;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class AnnotationsTool
{
    private readonly McpSessionContext _session;

    public AnnotationsTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_get_annotations", Title = "Lurp Get Annotations", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(AnnotationsResponse))]
    [Description("Get annotations in the pinned snapshot. Supports three modes: by symbol (" + HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error.), by document (solution-relative forward-slashed path; returns annotations whose document_path is that document and annotations of every symbol declared in it, user annotations included), or whole-snapshot when neither is given. Optional kind filter and keyset pagination via limit/cursor (default 100, ordered by annotation_id). page carries the pagination envelope, with page.total as the total match count.")]
    public CallToolResult LurpGetAnnotations(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error.")] string? symbol = null,
        [Description("Document path relative to the directory containing the solution, with forward slashes.")] string? document = null,
        [Description("Filter by annotation kind.")] string? kind = null,
        [Description("Most annotations per page (default 100, max 500).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor.")] string? cursor = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            var hasSymbol = !string.IsNullOrEmpty(symbol);
            var hasDocument = !string.IsNullOrEmpty(document);

            if (hasSymbol && hasDocument)
                throw new McpProtocolException("symbol and document are mutually exclusive; provide one or neither.", McpErrorCode.InvalidParams);

            var kindFilter = string.IsNullOrEmpty(kind) ? null : kind;

            var limitVal = McpLimits.RequirePositiveAtMost(limit, AnnotationHandler.DefaultLimit, McpLimits.MaxLimit, "limit");

            var cursorObj = McpSessionContext.DecodeCursor(cursor, AnnotationCursor.TryDecode);

            string? resolvedSymbol = null;
            string? normalizedDocument = null;

            if (hasSymbol)
            {
                resolvedSymbol = HandlerBootstrap.ResolveSymbolArg(store, symbol!, snapshotId, includeGenerated: true);
            }
            else if (hasDocument)
            {
                normalizedDocument = HandlerBootstrap.NormalizeDocumentPath(document);
                if (string.IsNullOrEmpty(normalizedDocument))
                    throw new McpProtocolException("document is required.", McpErrorCode.InvalidParams);

                if (!store.DocumentExists(normalizedDocument, snapshotId))
                    throw new McpProtocolException(DocumentMessages.NotFound(normalizedDocument, snapshotId), McpErrorCode.InvalidParams);
            }

            AnnotationPage page;
            try
            {
                page = store.GetAnnotationsPage(snapshotId, resolvedSymbol, normalizedDocument, kindFilter, limitVal, cursorObj);
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var annotations = page.Items.Select(SurfacePayloads.AnnotationRow).ToList();
            var fingerprint = AnnotationCursor.ComputeFingerprint(resolvedSymbol, normalizedDocument, kindFilter);
            string? CursorAfter(int kept) => kept < page.Items.Count
                ? new AnnotationCursor(snapshotId, fingerprint, page.Items[kept - 1].AnnotationId)
                {
                    Consumed = page.ConsumedBefore + kept
                }.Encode()
                : page.NextCursor;

            AnnotationsResponse Compose(int kept)
            {
                var next = CursorAfter(kept);
                var pageEnd = next is null ? null : kept < page.Items.Count ? PageEnds.Size : PageEnds.Limit;
                return new AnnotationsResponse(snapshotId, freshness, pinned: true,
                    resolvedSymbol, normalizedDocument, kindFilter,
                    annotations.Take(kept).ToList(),
                    PageEnvelope.Keyset(kept, page.TotalCount, next, pageEnd, page.ConsumedBefore));
            }

            return McpToolResult.Paged(page.Items.Count, Compose, budget);
        }, cancellationToken);
    }
}

internal sealed record AnnotationsResponse(
    string snapshot_id, object freshness, bool pinned, string? symbol_id, string? document, string? kind,
    IReadOnlyList<SurfacePayloads.AnnotationPayload> annotations, PageEnvelope page);
