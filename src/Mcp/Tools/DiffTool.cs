using System.ComponentModel;
using Lurp.Workspace;
using Lurp.Storage;
using Lurp.Handlers;
using Lurp.Mcp.Formatting;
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

    [McpServerTool(Name = "lurp_diff", Title = "Lurp Diff", ReadOnly = true, OpenWorld = false)]
    [Description("Compute a paged semantic diff between two snapshots. Both snapshots are required; limit defaults to 100. Pass next_cursor to continue.")]
    public CallToolResult LurpDiff(
        [McpRequired] string? from_snapshot = null,
        [McpRequired] string? to_snapshot = null,
        int? limit = null,
        string? cursor = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default) =>
        _session.RunTool(() =>
        {
            var budget = McpLimits.ResolvePayloadBudget(max_bytes);
            if (string.IsNullOrEmpty(from_snapshot))
                throw new McpProtocolException("from_snapshot is required.", McpErrorCode.InvalidParams);
            if (string.IsNullOrEmpty(to_snapshot))
                throw new McpProtocolException("to_snapshot is required.", McpErrorCode.InvalidParams);
            var fromUsesLatest = McpSessionContext.IsLatestAlias(from_snapshot);
            var toUsesLatest = McpSessionContext.IsLatestAlias(to_snapshot);
            var usesLatest = fromUsesLatest || toUsesLatest;

            if (_session.IsUnindexedWithoutDatabase())
                throw new McpProtocolException(
                    usesLatest ? _session.NoSnapshotMessage() : $"snapshot '{from_snapshot}' not found.",
                    McpErrorCode.InvalidParams);

            using var store = _session.OpenReadStore(cancellationToken);
            try
            {
                string? defaultSnapshotId = usesLatest ? _session.ResolveDefaultSnapshot(store) : null;
                var fromSnapshotId = fromUsesLatest ? defaultSnapshotId! : from_snapshot!;
                var toSnapshotId = toUsesLatest ? defaultSnapshotId! : to_snapshot!;

                if (!fromUsesLatest)
                    McpSessionContext.RequireReadableSnapshot(store, fromSnapshotId);
                if (!toUsesLatest)
                    McpSessionContext.RequireReadableSnapshot(store, toSnapshotId);

                var pageSize = McpLimits.RequirePositiveAtMost(limit, 100, McpLimits.MaxLimit, "limit");
                var fingerprint = SequenceCursor.ComputeFingerprint(fromSnapshotId, toSnapshotId);
                if (!RequestError.TryDecodeAndValidateCursor(cursor, toSnapshotId, fingerprint, "diff", out var offset, out var error))
                    throw new McpProtocolException(error!.FormatMcp(), McpErrorCode.InvalidParams);

                var contentBudget = _session.ContentBudgetFor(budget, usesLatest ? defaultSnapshotId : null);

                var completeDiff = _session.GetCompleteDiff(store, fromSnapshotId, toSnapshotId, cancellationToken);
                var changes = completeDiff.Changes;
                var skippedComparisons = completeDiff.SkippedComparisons;

                var freshnessStamp = _session.GetFreshness(store, toSnapshotId, cancellationToken);
                var isPinned = _session.IsActiveSnapshot(toSnapshotId);
                var collidingDocIds = new HashSet<string>(_session.GetCollidingDocIds(store, fromSnapshotId), StringComparer.Ordinal);
                collidingDocIds.UnionWith(_session.GetCollidingDocIds(store, toSnapshotId));

                var rows = changes.Skip(offset).Take(pageSize).ToList();
                string? CursorAfter(int kept)
                {
                    if (kept < rows.Count)
                        return new SequenceCursor(toSnapshotId, fingerprint, "diff", offset + kept).Encode();
                    return offset + rows.Count < changes.Count
                        ? new SequenceCursor(toSnapshotId, fingerprint, "diff", offset + rows.Count).Encode()
                        : null;
                }

                string Compose(int kept)
                {
                    var next = CursorAfter(kept);
                    var pageEnd = next is null ? null : kept < rows.Count ? PageEnds.Size : PageEnds.Limit;
                    return McpDiffFormatter.Format(fromSnapshotId, toSnapshotId, freshnessStamp, isPinned,
                        skippedComparisons, rows.Take(kept).ToList(),
                        PageEnvelope.Offset(kept, changes.Count, offset, next, pageEnd), collidingDocIds);
                }

                var result = McpToolResult.Paged(rows.Count, Compose, contentBudget, enforceCeiling: false);
                return _session.FinalizeReadResult(result, usesLatest ? defaultSnapshotId : null, budget);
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

}
