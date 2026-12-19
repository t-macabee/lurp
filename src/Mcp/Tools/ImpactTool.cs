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
    [Description("Trace impact downstream or upstream for a symbol: reached symbols, each with a witness path that indexes the page's hops table. First-hop groups are omitted by default; pass include_groups=true for up to 50 groups on the first page and the group totals. A page ends at limit symbols or at 40,000 bytes of text, whichever comes first; page carries the pagination envelope; page.page_end is limit or size. Supports kinds/provenance filtering and cursor pagination. Both directions exclude Declares, Contains and TestedBy by default. Supply kinds to use a different set. Generated evidence is included by default; pass exclude_generated=true to exclude source-generated symbols and evidence.")]
    public CallToolResult LurpImpact(
        [McpRequired] string? symbol = null,
        string? direction = null,
        string[]? kinds = null,
        string[]? provenance = null,
        int? max_depth = null,
        int? limit = null,
        string? cursor = null,
        string? snapshot_id = null,
        [Description("Ceiling in UTF-8 bytes for the compact JSON payload. Omitted or null means no ceiling; at most 400000. Over the ceiling the call fails naming the actual and allowed bytes.")] int? max_bytes = null,
        [Description("Exclude source-generated symbols and evidence from impact traversal. Omitted, null, or false includes generated evidence (the default); true excludes it.")] bool? exclude_generated = null,
        [Description("Include the first-hop group table and its totals. Omitted, null, or false omits them (the default); true includes at most 50 groups on the first page.")] bool? include_groups = null,
        CancellationToken cancellationToken = default)
    {
        var ceiling = McpLimits.RequireOptionalPositiveAtMost(max_bytes, McpLimits.MaxPayloadBytes, "max_bytes");
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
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
            var semanticCauses = store.GetSemanticChangesForSymbol(snapshotId, binding.ResolvedSymbolId);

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
                candidate => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(candidate, LurpJsonOptions.Compact)),
                pinned: true,
                includeLimitEcho: true,
                includeGroups: request.IncludeGroups);

            return McpToolResult.Success(response, ceiling);
        }, cancellationToken);
    }
}
