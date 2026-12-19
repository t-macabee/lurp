using System.ComponentModel;
using System.Text.Json;
using Lurp.Workspace;
using Lurp.Storage;
using Lurp.Handlers;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class DiffTool
{
    private readonly McpSessionContext _session;

    public DiffTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_diff", Title = "Lurp Diff", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(DiffResponse))]
    [Description("Compute a paged semantic diff between two snapshots. Both snapshots are required; limit defaults to 100. Pass page.next_cursor to continue.")]
    public CallToolResult LurpDiff(
        [McpRequired] string? from_snapshot = null,
        [McpRequired] string? to_snapshot = null,
        int? limit = null,
        string? cursor = null,
        [Description("Ceiling in UTF-8 bytes for the compact JSON payload. Omitted or null means no ceiling; at most 400000. Over the ceiling the call fails naming the actual and allowed bytes.")] int? max_bytes = null,
        CancellationToken cancellationToken = default) =>
        McpSessionContext.RunTool(() =>
        {
            var ceiling = McpLimits.RequireOptionalPositiveAtMost(max_bytes, McpLimits.MaxPayloadBytes, "max_bytes");
            using var store = _session.OpenReadStore(cancellationToken);
            try
            {
                if (string.IsNullOrEmpty(from_snapshot))
                    throw new McpProtocolException("from_snapshot is required.", McpErrorCode.InvalidParams);
                if (string.IsNullOrEmpty(to_snapshot))
                    throw new McpProtocolException("to_snapshot is required.", McpErrorCode.InvalidParams);

                var pinnedSnapshotId = _session.PinnedSnapshotId;
                var fromSnapshotId = McpSessionContext.IsLatestAlias(from_snapshot) ? pinnedSnapshotId : from_snapshot;
                var toSnapshotId = McpSessionContext.IsLatestAlias(to_snapshot) ? pinnedSnapshotId : to_snapshot;

                ValidateSnapshotExists(store, fromSnapshotId);
                ValidateSnapshotExists(store, toSnapshotId);

                var pageSize = McpLimits.RequirePositiveAtMost(limit, 100, McpLimits.MaxLimit, "limit");
                var fingerprint = SequenceCursor.ComputeFingerprint(fromSnapshotId, toSnapshotId);
                if (!RequestError.TryDecodeAndValidateCursor(cursor, toSnapshotId, fingerprint, "diff", out var offset, out var error))
                    throw new McpProtocolException(error!.FormatMcp(), McpErrorCode.InvalidParams);

                var completeDiff = _session.GetCompleteDiff(store, fromSnapshotId, toSnapshotId, cancellationToken);
                var changes = completeDiff.Changes;
                var skippedComparisons = completeDiff.SkippedComparisons;

                var freshnessStamp = _session.GetFreshness(store, toSnapshotId, cancellationToken);
                var freshness = FreshnessJson.Cheap(freshnessStamp);
                var isPinned = string.Equals(toSnapshotId, pinnedSnapshotId, StringComparison.Ordinal);

                var rows = changes.Skip(offset).Take(pageSize).Select(static c => new DiffChange(c.ChangeId, c.ChangeType, c.SymbolId,
                    c.DetailJson != null ? JsonSerializer.Deserialize<JsonElement>(c.DetailJson) : null,
                    c.CreatedAtUtc)).ToList();
                var nextCursor = offset + rows.Count < changes.Count
                    ? new SequenceCursor(toSnapshotId, fingerprint, "diff", offset + rows.Count).Encode()
                    : null;
                var envelope = new DiffResponse(toSnapshotId, freshness, isPinned, fromSnapshotId, toSnapshotId,
                    skippedComparisons, rows,
                    PageEnvelope.Offset(rows.Count, changes.Count, offset, nextCursor,
                        nextCursor is null ? null : PageEnds.Limit));

                return McpToolResult.Success(envelope, ceiling);
            }
            catch (SqliteException)
            {
                McpSessionContext.DiscardReadStore(store);
                _session.InvalidateDiffCache();
                HandlerBootstrap.RequireCurrentSchemaVersion(store);
                throw;
            }
            catch (OperationCanceledException)
            {
                McpSessionContext.DiscardReadStore(store);
                throw;
            }
        }, cancellationToken);

    private static void ValidateSnapshotExists(SqliteIndexStore store, string snapshotId)
    {
        if (store.IsSnapshotReadable(snapshotId, out var status))
            return;
        if (status == null)
            throw new McpProtocolException($"snapshot '{snapshotId}' not found.", McpErrorCode.InvalidParams);
        throw new McpProtocolException($"snapshot '{snapshotId}' has status '{status}'; only complete snapshots can be read.", McpErrorCode.InvalidParams);
    }
}

internal sealed record DiffResponse(
    string snapshot_id, object freshness, bool pinned, string from_snapshot, string to_snapshot,
    int skipped_comparisons, IReadOnlyList<DiffChange> changes, PageEnvelope page);

internal sealed record DiffChange(
    string change_id, string change_type, string symbol_id, JsonElement? detail, DateTime created_at_utc);
