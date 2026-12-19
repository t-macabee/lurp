using System.ComponentModel;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class TimingsTool
{
    private readonly McpSessionContext _session;

    public TimingsTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_timings", Title = "Lurp Timings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(TimingsResponse))]
    [Description("Show step-by-step timing data and snapshot metrics for the pinned snapshot.")]
    public CallToolResult LurpTimings(
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            var built = TimingsPayload.Build(store, snapshotId);
            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var envelope = new TimingsResponse(snapshotId, freshness, pinned: true, built.TotalMs, built.Steps, built.Metrics);

            return McpToolResult.Success(envelope, budget);
        }, cancellationToken);
    }
}

internal sealed record TimingsResponse(
    string snapshot_id, object freshness, bool pinned, long total_ms,
    IReadOnlyList<TimingsPayload.StepEntry> steps, IReadOnlyDictionary<string, long> metrics);
