using System.ComponentModel;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class GetSymbolTool
{
    private readonly McpSessionContext _session;

    public GetSymbolTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_get_symbol", Title = "Lurp Get Symbol", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(McpGetSymbolResponse))]
    [Description("Get symbol metadata and optional source. " + HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. View summary|source|signature|body|declaration|surrounding controls payload; metadata and containing-type are CLI-only.")]
    public CallToolResult LurpGetSymbol(
        [McpRequired] string? symbol = null,
        string? view = null,
        int? context_lines = null,
        bool? include_generated = null,
        string? snapshot_id = null,
        [Description("Ceiling in UTF-8 bytes for the compact JSON payload. Omitted or null means no ceiling; at most 400000. Over the ceiling the call fails naming the actual and allowed bytes.")] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var ceiling = McpLimits.RequireOptionalPositiveAtMost(max_bytes, McpLimits.MaxPayloadBytes, "max_bytes");
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            if (string.IsNullOrEmpty(symbol))
                throw new McpProtocolException("symbol is required.", McpErrorCode.InvalidParams);

            var viewArg = string.IsNullOrEmpty(view) ? "summary" : view.ToLowerInvariant();
            if (RetiredSurfaces.ParameterMessage("lurp_get_symbol", "view", viewArg) is { } retiredView)
                throw new McpProtocolException(retiredView, McpErrorCode.InvalidParams);
            if (!GetSymbolHandler.McpViewNames.Contains(viewArg, StringComparer.Ordinal))
                throw new McpProtocolException($"view must be one of: {string.Join(", ", GetSymbolHandler.McpViewNames)}.", McpErrorCode.InvalidParams);

            if (context_lines.HasValue && context_lines.Value < 0)
                throw new McpProtocolException("context_lines must be a non-negative integer.", McpErrorCode.InvalidParams);

            var includeGenerated = include_generated ?? false;
            var contextLines = context_lines ?? GetSymbolHandler.DefaultContextLines;

            var info = HandlerBootstrap.ResolveSymbolInfo(store, symbol, snapshotId, includeGenerated);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var locations = store.GetDeclarationLocations(info.SymbolId.Value, snapshotId, includeGenerated: true);
            var annotations = store.GetAnnotations(snapshotId, info.SymbolId.Value);

            string? source = null;
            if (viewArg == "source")
            {
                if (context_lines.HasValue)
                {
                    source = store.GetSurroundingLines(info.SymbolId.Value, snapshotId, contextLines, includeGenerated);
                    if (source == null)
                        source = store.GetSymbolSource(info.SymbolId.Value, snapshotId, ViewKind.Declaration, includeGenerated);
                }
                else
                {
                    source = store.GetSymbolSource(info.SymbolId.Value, snapshotId, ViewKind.Declaration, includeGenerated);
                }
            }
            else if (viewArg != "summary")
            {
                var selection = GetSymbolHandler.TrySelectView(viewArg, contextLines)
                                ?? throw new McpProtocolException($"view must be one of: {string.Join(", ", GetSymbolHandler.McpViewNames)}.", McpErrorCode.InvalidParams);
                if (selection.IsSurrounding)
                {
                    source = store.GetSurroundingLines(info.SymbolId.Value, snapshotId, selection.ContextLines, includeGenerated);
                    if (source == null)
                        throw new McpProtocolException($"Surrounding lines not found for symbol '{info.SymbolId.Value}' with view '{viewArg}'.", McpErrorCode.InvalidParams);
                }
                else
                {
                    source = store.GetSymbolSource(info.SymbolId.Value, snapshotId, selection.ViewKind, includeGenerated);
                    if (source == null)
                        throw new McpProtocolException($"Source not found for symbol '{info.SymbolId.Value}' with view '{viewArg}'.", McpErrorCode.InvalidParams);
                }
            }

            var symbolResponse = McpSymbolEnvelope.Build(snapshotId, freshness, info, locations);
            var envelope = new McpGetSymbolResponse(symbolResponse, source,
                annotations.Select(SurfacePayloads.AnnotationRow).ToList());

            return McpToolResult.Success(envelope, ceiling);
        }, cancellationToken);
    }
}
