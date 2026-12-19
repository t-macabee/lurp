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

            cancellationToken.ThrowIfCancellationRequested();
            var capsuleFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var emptyCapsule = JsonSerializer.SerializeToElement(new { });
            var envelopeOverhead = PageByteCap.Utf8Bytes(JsonSerializer.Serialize(
                new ContextToolResponse(snapshotId, capsuleFreshness, true, emptyCapsule), LurpJsonOptions.Compact))
                - PageByteCap.Utf8Bytes(emptyCapsule.GetRawText());
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Compact,
                envelopeOverhead);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);
            var anchorSymbol = string.Equals(capsule.Anchor.Kind, "gap", StringComparison.Ordinal)
                ? null
                : SymbolId.Parse(capsule.Anchor.SymbolId);
            var configuredBudget = ContextAssembler.ResolveBudget(request.ContentBudget, anchorSymbol);
            var measuredBytes = ContextCapsuleJson.Measure(capsule);
            if (measuredBytes > configuredBudget)
                throw new McpProtocolException($"content_budget: the mandatory capsule metadata is {measuredBytes} UTF-8 bytes, over the {configuredBudget}-byte ceiling. Raise content_budget.", McpErrorCode.InvalidParams);

            ContextToolResponse BuildEnvelope(ContextCapsule value) => new(snapshotId, capsuleFreshness, true,
                ContextCapsuleJson.SerializeToElement(value, assemblyOptions.DeliveryFormat));
            var capsuleEnvelope = BuildEnvelope(capsule);
            if (configuredBudget > budget &&
                PageByteCap.Utf8Bytes(JsonSerializer.Serialize(capsuleEnvelope, LurpJsonOptions.Compact)) > budget)
            {
                capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup,
                    assemblyOptions with { Budget = budget }, store, store, store, cancellationToken);
                capsuleEnvelope = BuildEnvelope(capsule);
            }

            return McpToolResult.Success(capsuleEnvelope, budget);
        }, cancellationToken);
    }
}

internal sealed record ContextToolResponse(
    string snapshot_id, object freshness, bool pinned, JsonElement capsule);
