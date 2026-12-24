using System.ComponentModel;
using System.Text.Json;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class DiagnosticsTool
{
    private readonly McpSessionContext _session;

    public DiagnosticsTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_diagnostics", Title = "Lurp Diagnostics", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(DiagnosticsResponse))]
    [Description("Compiler and analyzer diagnostics captured at index time; analyzers_skipped unless with_analyzers. IDE-only rules excluded. Filters: document, project, severity (Hidden/Info/Warning/Error or all; default excludes Hidden), id, include_generated (default false). Generated paths excluded unless include_generated. Keyset pagination via limit/cursor ordered by diagnostic_id; page.total is the total. Not re-evaluated.")]
    public CallToolResult LurpDiagnostics(
        [Description("Document path relative to the directory containing the solution, with forward slashes.")] string? document = null,
        [Description("Filter to one project name.")] string? project = null,
        [Description("Severity filter: Hidden, Info, Warning, Error or all (default excludes Hidden).")] string? severity = null,
        [Description("Filter by diagnostic ID, for example CS8933.")] string? id = null,
        [Description("Most diagnostics per page (default 100, max 500).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor.")] string? cursor = null,
        [Description("Include diagnostics in generated documents (default false).")] bool? include_generated = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            string? normalizedDocument = null;
            if (!string.IsNullOrEmpty(document))
            {
                normalizedDocument = HandlerBootstrap.NormalizeDocumentPath(document);
                if (string.IsNullOrEmpty(normalizedDocument))
                    throw new McpProtocolException("document is required.", McpErrorCode.InvalidParams);
            }

            var projectFilter = string.IsNullOrEmpty(project) ? null : project;
            var severityFilter = string.IsNullOrEmpty(severity) ? null : severity;
            var idFilter = string.IsNullOrEmpty(id) ? null : id;
            var includeGenerated = include_generated ?? false;

            var limitVal = McpLimits.RequirePositiveAtMost(limit, DiagnosticsHandler.DefaultLimit, McpLimits.MaxLimit, "limit");

            var cursorObj = McpSessionContext.DecodeCursor(cursor, DiagnosticsCursor.TryDecode);

            DiagnosticsPage page;
            try
            {
                page = store.GetDiagnosticsPage(
                    snapshotId, projectFilter, normalizedDocument,
                    severityFilter, excludeHidden: severityFilter == null,
                    idFilter, limitVal, cursorObj, includeGenerated);
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var isActive = _session.IsActiveSnapshot(snapshotId);
            var analyzersSkipped = store.LoadSnapshotMetadata(snapshotId)?.AnalyzersSkipped ?? false;

            var diagnostics = page.Items.Select(SurfacePayloads.DiagnosticRow).ToList();
            var fingerprint = DiagnosticsCursor.ComputeFingerprint(projectFilter, normalizedDocument, severityFilter,
                excludeHidden: severityFilter == null, includeGenerated, idFilter);
            string? CursorAfter(int kept) => kept < page.Items.Count
                ? new DiagnosticsCursor(snapshotId, fingerprint, page.Items[kept - 1].DiagnosticId)
                {
                    Consumed = page.ConsumedBefore + kept
                }.Encode()
                : page.NextCursor;

            DiagnosticsResponse Compose(int kept)
            {
                var next = CursorAfter(kept);
                var pageEnd = next is null ? null : kept < page.Items.Count ? PageEnds.Size : PageEnds.Limit;
                return new DiagnosticsResponse(snapshotId, freshness, pinned: isActive,
                    normalizedDocument, projectFilter, severityFilter, idFilter, includeGenerated,
                    analyzersSkipped, diagnostics.Take(kept).ToList(),
                    PageEnvelope.Keyset(kept, page.TotalCount, next, pageEnd, page.ConsumedBefore));
            }

            return McpToolResult.Paged(page.Items.Count, Compose, contentBudget, enforceCeiling: false);
        }, cancellationToken);
    }
}

internal sealed record DiagnosticsResponse(
    string snapshot_id, object freshness, bool pinned, string? document, string? project, string? severity,
    string? id, bool? include_generated, bool analyzers_skipped, IReadOnlyList<SurfacePayloads.DiagnosticPayload> diagnostics,
    PageEnvelope page);
