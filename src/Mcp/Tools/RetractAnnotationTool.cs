using System.ComponentModel;
using Lurp.Handlers;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

/// <summary>
///     Split from <see cref="AnnotationsTool" /> so the write half of the
///     annotation surface is only registered when <c>--enable-write-tools</c>
///     is passed to <c>--mode=serve</c>.
/// </summary>
[McpServerToolType]
internal sealed class RetractAnnotationTool
{
    private readonly McpSessionContext _session;

    public RetractAnnotationTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_retract_annotation", Title = "Lurp Retract Annotation", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(RetractAnnotationResponse))]
    [Description("Retract one annotation by annotation_id. A user note is removed from the workspace and all snapshots. An extractor annotation is removed from the pinned snapshot only.")]
    public CallToolResult LurpRetractAnnotation(
        [McpRequired] long? annotation_id = null,
        string? snapshot_id = null,
        CancellationToken cancellationToken = default) =>
        McpSessionContext.RunTool(() =>
        {
            if (annotation_id == null)
                throw new McpProtocolException("annotation_id is required.", McpErrorCode.InvalidParams);
            if (annotation_id <= 0)
                throw new McpProtocolException("annotation_id must be a positive integer.", McpErrorCode.InvalidParams);

            var annotationId = annotation_id.Value;
            var snapshotId = _session.PinnedSnapshotId;

            // The session's read connections are read-only; retraction requires a
            // short-lived writable connection against the same DbPath and pin scope.
            var writable = new SqliteIndexStore(_session.DbPath);
            writable.Open();
            try
            {
                HandlerBootstrap.RequireCurrentSchemaVersion(writable);
                McpSessionContext.RequirePinnedSnapshot(writable, snapshot_id, snapshotId);
                McpSessionContext.RequireReadablePin(writable, snapshotId);
                bool deleted;
                try
                {
                    deleted = writable.TryRetractAnnotation(snapshotId, annotationId);
                }
                catch (ArgumentException ex)
                {
                    throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
                }

                if (!deleted)
                    throw new McpProtocolException($"annotation_id {annotationId} not found in snapshot '{snapshotId}'.", McpErrorCode.InvalidParams);

                var freshness = _session.GetFreshnessJsonBypassingCache(writable, snapshotId, cancellationToken: cancellationToken);
                var envelope = new RetractAnnotationResponse("ok", snapshotId, annotationId,
                    retracted: true, freshness, pinned: true);
                return McpToolResult.Success(envelope);
            }
            catch (SqliteException)
            {
                HandlerBootstrap.RequireCurrentSchemaVersion(writable);
                throw;
            }
            finally
            {
                writable.Close();
            }
        }, cancellationToken);
}

internal sealed record RetractAnnotationResponse(
    string status, string snapshot_id, long annotation_id, bool retracted, object freshness, bool pinned);
