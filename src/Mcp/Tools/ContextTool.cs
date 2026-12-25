using System.ComponentModel;
using System.Globalization;
using Lurp.Handlers;
using Lurp.Mcp.Formatting;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class ContextTool
{
    private readonly McpSessionContext _session;

    public ContextTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_context", Title = "Lurp Context Capsule", ReadOnly = true, OpenWorld = false)]
    [Description("Assemble a bounded context capsule around an anchor symbol or file+line. Incoming means callers; outgoing means what the anchor uses; a bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. Intent defaults to inspect; cut sections include continue hints.")]
    public CallToolResult LurpContext(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. Pass symbol or file with line, not both.")] string? symbol = null,
        [Description("Source file path relative to the directory containing the solution, with forward slashes (use with line).")] string? file = null,
        [Description("1-based line number in the file.")] int? line = null,
        [Description("Intent hint: inspect | modify | diagnose (default: inspect).")]
        string? intent = null,
        [Description("Capsule content byte budget in UTF-8 bytes (default 24000, or 40000 for type anchors when omitted; max 400000 and <= max_bytes).")]
        int? content_budget = null,
        [Description("Maximum graph hops to expand (default 3, max 20).")] int? max_hops = null,
        [Description("Document-path prefix filter for mapped context rows and query rows, relative to the directory containing the solution.")] string? scope = null,
        [Description("Project affected by the change; may be repeated.")] string[]? affected_project = null,
        [Description("Include source-generated symbols.")] bool? include_generated = null,
        [Description("Emit per-document binding_incompleteness rows instead of the summary rollup.")] bool? completeness_detail = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            var (request, parseError) = ContextRequest.Parse(
                symbol,
                HandlerBootstrap.NormalizeDocumentPath(file),
                line?.ToString(CultureInfo.InvariantCulture),
                intent,
                content_budget?.ToString(CultureInfo.InvariantCulture),
                max_hops?.ToString(CultureInfo.InvariantCulture),
                scope,
                affected_project,
                include_generated ?? false,
                completeness_detail ?? false);
            if (parseError != null)
                throw new McpProtocolException(parseError.FormatMcp(), McpErrorCode.InvalidParams);

            if (request!.ContentBudget is { } requestedContentBudget && requestedContentBudget > budget)
                throw new McpProtocolException($"content_budget ({requestedContentBudget}) must be <= max_bytes ({budget}).", McpErrorCode.InvalidParams);
            McpLimits.RequireAtMost(max_hops, McpLimits.MaxMaxHops, "max_hops");

            var (binding, bindError) = request.Bind(store, snapshotId);
            if (bindError != null)
                throw new McpProtocolException(bindError.FormatMcp(), McpErrorCode.InvalidParams);

            var lookup = new ContextLookup(snapshotId, binding!.ResolvedSymbolId, request.File, request.Line);

            cancellationToken.ThrowIfCancellationRequested();
            var freshnessStamp = _session.GetFreshness(store, snapshotId, cancellationToken);
            var isActive = _session.IsActiveSnapshot(snapshotId);
            var collidingDocIds = _session.GetCollidingDocIds(store, snapshotId);
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Compact);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);
            var measuredBytes = ContextCapsuleJson.Measure(capsule);
            if (measuredBytes > capsule.Budget)
                throw new McpProtocolException($"content_budget: the mandatory capsule metadata is {measuredBytes} UTF-8 bytes, over the {capsule.Budget}-byte ceiling. Raise content_budget.", McpErrorCode.InvalidParams);

            string Render(ContextCapsule value) => McpContextFormatter.Format(value, freshnessStamp, isActive, collidingDocIds);
            ContextCapsule Reassemble(int budget) => ContextAssembler.ResolveAndAssemble(store, store, lookup,
                assemblyOptions with { Budget = budget }, store, store, store, cancellationToken);

            var text = Render(capsule);
            var targetCap = request.ContentBudget is { } requestedCap ? Math.Min(requestedCap, contentBudget) : contentBudget;
            var textBytes = PageByteCap.Utf8Bytes(text);
            if (textBytes > targetCap)
            {
                var effectiveBudget = Math.Min(capsule.Budget, measuredBytes);
                var guess = Math.Max(1, (int)((long)effectiveBudget * targetCap / textBytes) - 128);
                if (guess < capsule.Budget)
                {
                    capsule = Reassemble(guess);
                    text = Render(capsule);
                    textBytes = PageByteCap.Utf8Bytes(text);
                }

                if (textBytes > targetCap && guess > 1)
                {
                    var minText = Render(Reassemble(1));
                    if (PageByteCap.Utf8Bytes(minText) > targetCap)
                    {
                        text = minText;
                    }
                    else
                    {
                        var lo = 1;
                        var hi = guess - 1;
                        var best = minText;
                        while (lo <= hi)
                        {
                            var mid = lo + ((hi - lo) / 2);
                            if (mid == 1)
                            {
                                lo = mid + 1;
                                continue;
                            }
                            var candidate = Render(Reassemble(mid));
                            if (PageByteCap.Utf8Bytes(candidate) <= targetCap)
                            {
                                best = candidate;
                                lo = mid + 1;
                            }
                            else
                            {
                                hi = mid - 1;
                            }
                        }
                        text = best;
                    }
                }
            }

            return McpToolResult.Success(text);
        }, cancellationToken);
    }
}
