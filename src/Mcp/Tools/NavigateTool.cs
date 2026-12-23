using System.ComponentModel;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class NavigateTool
{
    private readonly McpSessionContext _session;

    public NavigateTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_navigate", Title = "Lurp Navigate", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(NavigateResponse))]
    [Description("Navigate to the declaration containing a file+line in the pinned snapshot. A null target is success when no declaration contains the line; an unknown document is an error.")]
    public CallToolResult LurpNavigate(
        [McpRequired, Description("Source file path relative to the directory containing the solution, with forward slashes.")] string? file = null,
        [McpRequired, Description("1-based line number in the file.")] int? line = null,
        [Description("Include source-generated declarations.")] bool? include_generated = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            var normalized = HandlerBootstrap.NormalizeDocumentPath(file);
            if (string.IsNullOrEmpty(normalized) || !line.HasValue)
                throw new McpProtocolException("file and line are required.", McpErrorCode.InvalidParams);

            if (line.Value < 1)
                throw new McpProtocolException("line must be a positive integer.", McpErrorCode.InvalidParams);

            if (!store.DocumentExists(normalized, snapshotId))
                throw new McpProtocolException(DocumentMessages.NotFound(normalized, snapshotId), McpErrorCode.InvalidParams);

            var includeGenerated = include_generated ?? false;

            var target = store.NavigateToLocation(normalized, line.Value, snapshotId, includeGenerated);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var envelope = new NavigateResponse(snapshotId, freshness, pinned: true, target);

            return McpToolResult.Success(envelope, budget);
        }, cancellationToken);
    }
}

internal sealed record NavigateResponse(
    string snapshot_id, object freshness, bool pinned, NavigationTarget? target);
