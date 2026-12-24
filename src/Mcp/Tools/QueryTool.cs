using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class QueryTool
{
    private readonly McpSessionContext _session;

    public QueryTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_query", Title = "Lurp Query", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(QueryResponse))]
    [Description("List an anchor's neighborhood: the anchor is the symbol or file+line the query starts from. Omit direction for the anchor-only answer, or give direction for a selection page; selection flags require direction. A bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. A type outside the solution that the code refers to is a valid anchor (anchor.external is true) with direction incoming or none. dispatch_route is direct, via_contract, via_override or via_framework. Caps per direction: 20,000 examined edges and 10,000 nodes; a page ends at limit units, max_bytes compact UTF-8 bytes or the source cap. max_bytes counts the compact payload.")]
    public CallToolResult LurpQuery(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. Pass symbol or file with line, not both.")] string? symbol = null,
        [Description("Source file path relative to the directory containing the solution, with forward slashes (use with line).")] string? file = null,
        [Description("1-based line number in the file.")] int? line = null,
        [Description("Selection direction: incoming (callers and incoming relations), outgoing (what the anchor uses) or both. Omit for the anchor-only response; any other selection flag requires it.")] string? direction = null,
        [Description("Edge kinds: Inherits, Implements, References, Contains, Overrides, Hides, ExtensionReceiver, Calls, MethodGroupRef, Constructs, Reads, Writes, Returns, Throws, Catches, Declares, MayDispatchTo, StaticallyCalls, RoutesTo, Registers, Handles, MapsTo, TestedBy, ReflectionTypeRef, ReflectionMemberRef, ReflectionNameCandidate, ReflectionTargetUnknown. Default excludes Declares, Contains, TestedBy and StaticallyCalls.")] string[]? relations = null,
        [Description("Dispatch routes to keep: direct (no bridge) or polymorphic (at least one bridge), matched case-insensitively. Default both.")] string[]? dispatch = null,
        [Description("Project or assembly names to keep, matched case-insensitively. An unknown name is an error listing the snapshot's projects.")] string[]? projects = null,
        [Description("Exclude rows whose far symbol belongs to a test project (a project that references a test framework).")] bool? exclude_tests = null,
        [Description("Keep rows whose far symbol simple name contains this text (case-insensitive ordinal).")] string? name_contains = null,
        [Description("Document-path prefix filter relative to the directory containing the solution; keeps rows whose sites or far-symbol declarations are under the prefix.")] string? scope = null,
        [Description("Group keys: project, relation or dispatch_route. Groups sort by direction then the keys in the given order; limit counts groups.")] string[]? group_by = null,
        [Description("Evidence for listed rows: none, signature, site_line or member_body (default none).")] string? evidence = null,
        [Description("List only rows whose far symbol simple name contains this text and attach their evidence. Requires evidence other than none; never changes a count.")] string? evidence_name_contains = null,
        [Description("Most rows per page, or groups per page with group_by (default 50, max 500).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor. The cursor is bound to the snapshot, anchor, filters and order.")] string? cursor = null,
        [Description("Include source-generated symbols.")] bool? include_generated = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            var (request, parseError) = QueryRequest.Parse(
                symbol,
                HandlerBootstrap.NormalizeDocumentPath(file),
                line?.ToString(CultureInfo.InvariantCulture),
                direction,
                JoinList(relations),
                JoinList(dispatch),
                JoinList(projects),
                exclude_tests ?? false,
                name_contains,
                scope,
                JoinList(group_by),
                evidence,
                evidence_name_contains,
                limit?.ToString(CultureInfo.InvariantCulture),
                cursor,
                include_generated ?? false);
            if (parseError != null)
                throw new McpProtocolException(parseError.FormatMcp(), McpErrorCode.InvalidParams);

            McpLimits.RequireAtMost(limit, McpLimits.MaxLimit, "limit");

            var snapshot = store.LoadSnapshotMetadata(snapshotId);
            var (binding, bindError) = request!.Bind(store, snapshotId, snapshot);
            if (bindError != null)
                throw new McpProtocolException(bindError.FormatMcp(), McpErrorCode.InvalidParams);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var isActive = _session.IsActiveSnapshot(snapshotId);
            QueryResponse response;
            try
            {
                response = QueryHandler.BuildResponse(
                    store,
                    snapshotId,
                    snapshot,
                    request,
                    binding!,
                    freshness,
                    candidate => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(candidate with { pinned = isActive }, LurpJsonOptions.Compact)),
                    contentBudget,
                    pinned: isActive,
                    cancellationToken);
            }
            catch (QueryCursorMismatchException ex)
            {
                throw new McpProtocolException(QueryRequest.CursorError(ex).FormatMcp(), McpErrorCode.InvalidParams);
            }

            response = response with { pinned = isActive };
            return McpToolResult.Success(response);
        }, cancellationToken);
    }

    private static string? JoinList(string[]? values) =>
        values == null ? null : string.Join(",", values);
}
