using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Lurp.Handlers;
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

    [McpServerTool(Name = "lurp_context", Title = "Lurp Context Capsule", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(ContextToolResponse))]
    [Description("Assemble a capsule for a symbol or file+line. Intent defaults to inspect; cut sections carry continue_with.")]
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
                completeness_detail ?? false);
            if (parseError != null)
                throw new McpProtocolException(parseError.FormatMcp(), McpErrorCode.InvalidParams);

            if (request!.ContentBudget is { } contentBudget && contentBudget > budget)
                throw new McpProtocolException($"content_budget ({contentBudget}) must be <= max_bytes ({budget}).", McpErrorCode.InvalidParams);
            McpLimits.RequireAtMost(max_hops, McpLimits.MaxMaxHops, "max_hops");

            var (binding, bindError) = request.Bind(store, snapshotId);
            if (bindError != null)
                throw new McpProtocolException(bindError.FormatMcp(), McpErrorCode.InvalidParams);

            var lookup = new ContextLookup(snapshotId, binding!.ResolvedSymbolId, request.File, request.Line);
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Compact);

            cancellationToken.ThrowIfCancellationRequested();
            var capsuleFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);
            var measuredBytes = ContextCapsuleJson.Measure(capsule);
            if (measuredBytes > capsule.Budget)
                throw new McpProtocolException($"content_budget: the mandatory capsule metadata is {measuredBytes} UTF-8 bytes, over the {capsule.Budget}-byte ceiling. Raise content_budget.", McpErrorCode.InvalidParams);

            var configuredBudget = capsule.Budget;
            ContextToolResponse BuildEnvelope(ContextCapsule value) => new(snapshotId, capsuleFreshness, true,
                ContextCapsuleJson.SerializeToElement(value, assemblyOptions.DeliveryFormat));

            var targetBudget = Math.Min(configuredBudget, budget);
            var reportedBudget = request.ContentBudget ?? Math.Min(configuredBudget, budget);
            capsule.Budget = reportedBudget;
            var effectiveBudget = targetBudget;
            var capsuleEnvelope = BuildEnvelope(capsule);
            var envelopeBytes = PageByteCap.Utf8Bytes(JsonSerializer.Serialize(capsuleEnvelope, LurpJsonOptions.Compact));
            for (var attempt = 0; envelopeBytes > targetBudget && attempt < 8; attempt++)
            {
                var overflow = envelopeBytes - targetBudget;
                var measured = ContextCapsuleJson.Measure(capsule);
                var target = Math.Min(effectiveBudget - 1, measured - overflow - 64);
                if (target < 1)
                    break;
                effectiveBudget = target;
                var retryOptions = assemblyOptions with { Budget = target };
                var retried = ContextAssembler.ResolveAndAssemble(store, store, lookup, retryOptions, store, store, store, cancellationToken);
                retried.Budget = reportedBudget;
                capsule = retried;
                capsuleEnvelope = BuildEnvelope(capsule);
                envelopeBytes = PageByteCap.Utf8Bytes(JsonSerializer.Serialize(capsuleEnvelope, LurpJsonOptions.Compact));
            }

            return McpToolResult.Success(capsuleEnvelope, budget);
        }, cancellationToken);
    }
}

internal sealed record ContextToolResponse(
    string snapshot_id, object freshness, bool pinned, JsonElement capsule);
