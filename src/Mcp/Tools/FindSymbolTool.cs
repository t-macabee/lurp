using System.ComponentModel;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class FindSymbolTool
{
    private readonly McpSessionContext _session;

    public FindSymbolTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_find_symbol", Title = "Lurp Find Symbol", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(McpSymbolResponse))]
    [Description("Resolve a symbol in the pinned snapshot. " + HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error.")]
    public CallToolResult LurpFindSymbol(
        [McpRequired] string? symbol = null,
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

            var includeGenerated = include_generated ?? false;

            var info = HandlerBootstrap.ResolveSymbolInfo(store, symbol, snapshotId, includeGenerated);

            var locations = store.GetDeclarationLocations(info.SymbolId.Value, snapshotId, includeGenerated: true);
            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var envelope = McpSymbolEnvelope.Build(snapshotId, freshness, info, locations);

            return McpToolResult.Success(envelope, ceiling);
        }, cancellationToken);
    }
}
