using System.ComponentModel;
using Lurp.Handlers;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class RefreshTool
{
    private readonly McpSessionContext _session;

    public RefreshTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_refresh", Title = "Lurp Refresh", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(RefreshResponse))]
    [Description("Check for a newer snapshot and optionally advance the session pin. Without ack, changed and requires_ack indicate whether a newer snapshot is pending. To acknowledge, pass the new_snapshot_id from that response as ack. The server checks the database schema version on each call and keeps the pin in session memory. An accepted ack returns pinned=true, changed=false and requires_ack=false, even when the pin was already current. Compare old_snapshot_id and new_snapshot_id in the acknowledged response to see whether the pin moved.")]
    public CallToolResult LurpRefresh(
        string? ack = null,
        string? snapshot_id = null,
        [Description("Ceiling in UTF-8 bytes for the compact JSON payload. Omitted or null means no ceiling; at most 400000. Over the ceiling the call fails naming the actual and allowed bytes.")] int? max_bytes = null,
        CancellationToken cancellationToken = default) =>
        McpSessionContext.RunTool(() =>
        {
            var ceiling = McpLimits.RequireOptionalPositiveAtMost(max_bytes, McpLimits.MaxPayloadBytes, "max_bytes");

            if (!string.IsNullOrEmpty(snapshot_id))
                _session.RequirePinnedSnapshot(snapshot_id);

            using var store = _session.OpenReadStore(cancellationToken);
            try
            {
                var oldSnapshotId = _session.PinnedSnapshotId;
                var latest = store.GetLatestSnapshotId() ?? oldSnapshotId;
                var changed = !string.Equals(oldSnapshotId, latest, StringComparison.Ordinal);

                if (string.IsNullOrEmpty(ack))
                {
                    _session.InvalidateFreshnessCache();
                    var response = new RefreshResponse(oldSnapshotId, latest, changed, changed, false, _session.GetFreshnessJsonBypassingCache(store, oldSnapshotId, cancellationToken: cancellationToken));
                    return McpToolResult.Success(response, ceiling);
                }

                if (!string.Equals(ack, latest, StringComparison.Ordinal))
                    throw new McpProtocolException($"ack must equal the new_snapshot_id of a lurp_refresh call without ack ({latest}).", McpErrorCode.InvalidParams);

                var acknowledged = new RefreshResponse(oldSnapshotId, latest, false, false, true, _session.GetFreshnessJsonBypassingCache(store, latest, cancellationToken: cancellationToken));
                var result = McpToolResult.Success(acknowledged, ceiling);

                if (changed)
                {
                    if (!string.Equals(_session.PinnedSnapshotId, oldSnapshotId, StringComparison.Ordinal)
                        || !string.Equals(store.GetLatestSnapshotId(), latest, StringComparison.Ordinal))
                        throw new McpProtocolException("snapshot changed during lurp_refresh; retry without ack.", McpErrorCode.InvalidParams);

                    _session.AdvancePin(store, latest);
                }
                else
                {
                    _session.InvalidateFreshnessCache();
                }

                return result;
            }
            catch (SqliteException)
            {
                McpSessionContext.DiscardReadStore(store);
                HandlerBootstrap.RequireCurrentSchemaVersion(store);
                throw;
            }
            catch (OperationCanceledException)
            {
                McpSessionContext.DiscardReadStore(store);
                throw;
            }
        }, cancellationToken);
}

internal sealed record RefreshResponse(
    string old_snapshot_id, string new_snapshot_id, bool changed, bool requires_ack, bool pinned, object freshness);
