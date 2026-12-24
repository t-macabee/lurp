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
internal sealed class ImpactTool
{
    private readonly McpSessionContext _session;

    public ImpactTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_impact", Title = "Lurp Impact", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(ImpactResponse))]
    [Description("Trace impact downstream or upstream for a symbol: downstream follows outgoing edges (what the symbol uses), upstream follows incoming edges (callers, registrations and routes that reach it). A bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. Upstream from an interface, virtual, abstract or override member, the first page also lists every implementation and override in implementers, with the full count in implementers_total. Reached symbols, each with a witness path that indexes the page's hops table. First-hop groups are omitted by default; pass include_groups=true for up to 50 groups on the first page and the group totals. A page ends at limit symbols or max_bytes of compact UTF-8 bytes; page carries the pagination envelope with page_end limit or size. Supports kinds/provenance filtering and cursor pagination. Both directions exclude Declares, Contains and TestedBy by default; pass kinds for a different set. Generated evidence is included by default; exclude_generated=true excludes it.")]
    public CallToolResult LurpImpact(
        [McpRequired, Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error.")] string? symbol = null,
        [Description("Traversal direction: downstream (default) follows outgoing edges (what the symbol uses); upstream follows incoming edges (callers, registrations and routes that reach it).")] string? direction = null,
        [Description("Edge kinds to follow, matched case-insensitively: Inherits, Implements, References, Contains, Overrides, Hides, ExtensionReceiver, Calls, MethodGroupRef, Constructs, Reads, Writes, Returns, Throws, Catches, Declares, MayDispatchTo, StaticallyCalls, RoutesTo, Registers, Handles, MapsTo, TestedBy, ReflectionTypeRef, ReflectionMemberRef, ReflectionNameCandidate, ReflectionTargetUnknown. Default excludes Declares, Contains and TestedBy.")] string[]? kinds = null,
        [Description("Provenance grades to follow, matched case-insensitively: compiler_proved (compiler verified), framework_derived (framework adapter), possible (dispatch candidate), convention (naming or runtime convention), name_candidate (reflection name match), runtime_unknown (unresolved reflection). Default all.")] string[]? provenance = null,
        [Description("Maximum traversal depth (default 3, max 20).")] int? max_depth = null,
        [Description("Most symbols per page (default 50, max 500).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor.")] string? cursor = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        [Description("Exclude source-generated symbols and evidence from impact traversal. Omitted, null, or false includes generated evidence (the default); true excludes it.")] bool? exclude_generated = null,
        [Description("Include the first-hop group table and its totals. Omitted, null, or false omits them (the default); true includes at most 50 groups on the first page.")] bool? include_groups = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            var (request, parseError) = ImpactRequest.Parse(
                symbol,
                direction,
                kinds,
                provenance,
                max_depth?.ToString(CultureInfo.InvariantCulture),
                limit?.ToString(CultureInfo.InvariantCulture),
                cursor,
                exclude_generated != true,
                include_groups == true);
            if (parseError != null)
                throw new McpProtocolException(parseError.FormatMcp(), McpErrorCode.InvalidParams);

            McpLimits.RequireAtMost(max_depth, McpLimits.MaxMaxDepth, "max_depth");
            McpLimits.RequireAtMost(limit, McpLimits.MaxLimit, "limit");

            var (binding, bindError) = request!.Bind(store, snapshotId);
            if (bindError != null)
                throw new McpProtocolException(bindError.FormatMcp(), McpErrorCode.InvalidParams);

            var reachability = new ImpactReachability(store, snapshotId, store, request.IncludeGenerated);
            var traced = reachability.Trace(binding!.ResolvedSymbolId, request.Direction, request.MaxDepth, request.AllowedKinds, request.AllowedProvenance, includeSource: true, cancellationToken: cancellationToken);
            var implementers = ImpactPaging.FirstPageImplementers(
                new GraphQueryEngine(store, store, snapshotId, request.IncludeGenerated, graph: reachability.Graph),
                binding.ResolvedSymbolId, request.Direction, binding.Offset, cancellationToken);
            var semanticCauses = store.GetSemanticChangesForSymbol(snapshotId, binding.ResolvedSymbolId);
            var isActive = _session.IsActiveSnapshot(snapshotId);

            var response = ImpactPaging.BuildSymbolsResponse(
                snapshotId,
                _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken),
                binding.ResolvedSymbolId,
                request.Direction,
                request.MaxDepth,
                traced,
                reachability,
                semanticCauses,
                binding.Offset,
                request.Limit,
                binding.Fingerprint,
                ImpactRequest.CursorKind,
                candidate => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(candidate with { pinned = isActive }, LurpJsonOptions.Compact)),
                pinned: isActive,
                includeLimitEcho: true,
                includeGroups: request.IncludeGroups,
                budget: contentBudget,
                implementers: implementers);

            response = response with { pinned = isActive };
            return McpToolResult.Success(response);
        }, cancellationToken);
    }
}
