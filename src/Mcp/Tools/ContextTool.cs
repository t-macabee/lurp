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
internal sealed class ContextTool
{
    private readonly McpSessionContext _session;

    public ContextTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_context", Title = "Lurp Context Capsule", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(ContextToolResponse))]
    [Description("Assemble a context capsule for a symbol or file location. Exactly one of symbol or file+line is required. Intent: inspect | modify | diagnose (default: inspect). Supports tier continuation via tier/cursor; a tier page ends at tier_limit items or at 40,000 bytes of text, whichever comes first, and tier_page.page.page_end says which bound ended it. Passing file without line, or line without file, is an error, also when symbol is given. Combining tier with intent, content_budget or a nonempty affected_project is an error, as is a nonempty cursor without tier.")]
    public CallToolResult LurpContext(
        string? symbol = null,
        string? file = null,
        int? line = null,
        [Description("Intent hint: inspect | modify | diagnose (default: inspect).")]
        string? intent = null,
        [Description("Byte budget for capsule content: UTF-8 bytes of the compact serialized capsule (default: 24000, or 40000 when the anchor resolves to a type (from symbol or file+line) and content_budget is omitted; at most 400000 and at most max_bytes).")]
        int? content_budget = null,
        int? max_hops = null,
        string? scope = null,
        string[]? affected_project = null,
        bool? include_generated = null,
        bool? completeness_detail = null,
        string? tier = null,
        int? tier_limit = null,
        string? cursor = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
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
                completeness_detail ?? false,
                tier,
                tier_limit?.ToString(CultureInfo.InvariantCulture),
                cursor);
            if (parseError != null)
                throw new McpProtocolException(parseError.FormatMcp(), McpErrorCode.InvalidParams);

            if (request!.ContentBudget is { } contentBudget && contentBudget > budget)
                throw new McpProtocolException($"content_budget ({contentBudget}) must be <= max_bytes ({budget}).", McpErrorCode.InvalidParams);
            McpLimits.RequireAtMost(max_hops, McpLimits.MaxMaxHops, "max_hops");
            McpLimits.RequireAtMost(tier_limit, McpLimits.MaxLimit, "tier_limit");

            var (binding, bindError) = request!.Bind(store, snapshotId);
            if (bindError != null)
                throw new McpProtocolException(bindError.FormatMcp(), McpErrorCode.InvalidParams);

            if (request.Tier is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPage = ContextAssembler.BuildTierPage(
                    store, store, store, snapshotId, SymbolId.Parse(binding!.ResolvedSymbolId!), request.Tier,
                    request.MaxHops, request.IncludeGenerated, binding.Offset, request.TierLimit, cancellationToken);

                var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

                ContextToolResponse Envelope(CapsuleTierPage tierPage)
                {
                    var nextCursor = tierPage.HasMore
                        ? new SequenceCursor(snapshotId, binding.Fingerprint!, ContextRequest.CursorKind, binding.Offset + tierPage.Items.Count).Encode()
                        : null;
                    return new(snapshotId, freshness, true, null, new
                    {
                        tier = tierPage.TierName,
                        symbol_id = tierPage.SymbolId,
                        fully_qualified_name = tierPage.FullyQualifiedName,
                        kind = tierPage.Kind,
                        page = PageEnvelope.Offset(tierPage.Items.Count, tierPage.TotalItems, tierPage.Offset,
                            nextCursor, tierPage.PageEnd),
                        // The tier is rebuilt in isolation, so no capsule byte budget applies here.
                        // Mirrors ContextHandler.RunTierContinuation: keep false so the page
                        // is not mistaken for a budgeted capsule section.
                        budget_applied = false,
                        items = tierPage.Items
                    });
                }

                var page = ContextAssembler.FitTierPage(fullPage,
                    candidate => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(Envelope(candidate), LurpJsonOptions.Compact)), budget);
                var envelope = Envelope(page);

                return McpToolResult.Success(envelope, budget);
            }

            var lookup = new ContextLookup(snapshotId, binding!.ResolvedSymbolId, request.File, request.Line);
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Compact);

            cancellationToken.ThrowIfCancellationRequested();
            var capsuleFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);
            var measuredBytes = CapsuleBudgetEnforcer.Measure(capsule);
            if (measuredBytes > capsule.Budget)
                throw new McpProtocolException($"content_budget: the mandatory capsule metadata is {measuredBytes} UTF-8 bytes, over the {capsule.Budget}-byte ceiling. Raise content_budget.", McpErrorCode.InvalidParams);

            var configuredBudget = capsule.Budget;
            ContextToolResponse BuildEnvelope(ContextCapsule value) => new(snapshotId, capsuleFreshness, true,
                ContextCapsuleJson.SerializeToElement(value, assemblyOptions.DeliveryFormat), null);

            var capsuleEnvelope = BuildEnvelope(capsule);
            var envelopeBytes = PageByteCap.Utf8Bytes(JsonSerializer.Serialize(capsuleEnvelope, LurpJsonOptions.Compact));
            for (var attempt = 0; envelopeBytes > budget && attempt < 4; attempt++)
            {
                var overflow = envelopeBytes - budget;
                var target = configuredBudget - overflow - 64;
                if (target < 1 || target >= capsule.Budget)
                    break;
                var retryOptions = assemblyOptions with { Budget = target };
                var retried = ContextAssembler.ResolveAndAssemble(store, store, lookup, retryOptions, store, store, store, cancellationToken);
                retried.Budget = configuredBudget;
                capsule = retried;
                capsuleEnvelope = BuildEnvelope(capsule);
                envelopeBytes = PageByteCap.Utf8Bytes(JsonSerializer.Serialize(capsuleEnvelope, LurpJsonOptions.Compact));
            }

            return McpToolResult.Success(capsuleEnvelope, budget);
        }, cancellationToken);
    }
}

internal sealed record ContextToolResponse(
    string snapshot_id, object freshness, bool pinned, JsonElement? capsule, object? tier_page);
