using System.ComponentModel;
using System.Text.Json;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class DeadCandidatesTool
{
    private readonly McpSessionContext _session;

    public DeadCandidatesTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_dead_candidates", Title = "Lurp Dead Candidates", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(DeadCandidatePayload.McpResponse))]
    [Description(DeadCandidateLadder.ToolDescription)]
    public CallToolResult LurpDeadCandidates(
        [Description("Most candidates per page (default 50, max 200).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor.")] string? cursor = null,
        string? snapshot_id = null,
        [Description("Filter to this project (assembly simple name).")] string? project = null,
        [Description("Filter to symbols declared in this document (forward-slash relative path, relative to the directory containing the solution).")] string? document = null,
        [Description("Filter by symbol kind: Type, Method, Property, Field, Event (case-insensitive).")] string? kind = null,
        [Description("Include public and protected candidates (default false).")] bool? include_public = null,
        [Description("Include generated symbols (default false).")] bool? include_generated = null,
        [Description("Include test-project symbols (default false).")] bool? include_tests = null,
        [Description("Filter by status: proved_dead, uncertain_dead, unresolved, uncertain (case-insensitive). dead_count, uncertain_count, unresolved_count and page.total then count only that status.")] string? status = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            if (!string.IsNullOrEmpty(kind) && !DeadCandidateLiveness.IsCandidateKind(kind!))
                throw new McpProtocolException($"kind must be one of: {DeadCandidateLiveness.CandidateKindsText}. Got '{kind}'.", McpErrorCode.InvalidParams);

            string? statusFilter = null;
            if (!string.IsNullOrEmpty(status) && !DeadCandidateStatus.TryGetCanonical(status, out statusFilter))
                throw new McpProtocolException($"status must be one of: {DeadCandidateStatus.AllText}. Got '{status}'.", McpErrorCode.InvalidParams);

            string? normalizedDocument = null;
            if (!string.IsNullOrEmpty(document))
            {
                normalizedDocument = HandlerBootstrap.NormalizeDocumentPath(document);
                if (string.IsNullOrEmpty(normalizedDocument))
                    throw new McpProtocolException("document is required.", McpErrorCode.InvalidParams);
            }

            var projectFilter = string.IsNullOrEmpty(project) ? null : project;
            var kindFilter = string.IsNullOrEmpty(kind) ? null : kind;
            var includePublic = include_public ?? false;
            var includeGenerated = include_generated ?? false;
            var includeTests = include_tests ?? false;

            var limitVal = McpLimits.RequirePositiveAtMost(limit, DeadCandidateLiveness.DefaultPageSize, McpLimits.MaxDeadCandidatesLimit, "limit");

            var cursorObj = McpSessionContext.DecodeCursor(cursor, DeadCandidateCursor.TryDecode);

            DeadCandidatePage page;
            try
            {
                page = store.GetDeadCandidatesPage(snapshotId, projectFilter, normalizedDocument, kindFilter, includePublic, includeGenerated, includeTests, limitVal, cursorObj, statusFilter);
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var filters = DeadCandidatePayload.Filters(projectFilter, normalizedDocument, kindFilter, includePublic, includeGenerated, includeTests, statusFilter);
            var isActive = _session.IsActiveSnapshot(snapshotId);
            page = DeadCandidatePayload.Fit(page, candidate => PageByteCap.Utf8Bytes(
                JsonSerializer.Serialize(DeadCandidatePayload.PinnedEnvelope(candidate, filters, snapshotId, freshness, isActive), LurpJsonOptions.Compact)), contentBudget);
            var envelope = DeadCandidatePayload.PinnedEnvelope(page, filters, snapshotId, freshness, isActive);

            return McpToolResult.Success(envelope);
        }, cancellationToken);
    }
}
