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
    [Description("Assemble a capsule: a bounded context bundle around an anchor symbol or file+line. The anchor is the symbol or location the traversal starts from; incoming means callers and outgoing means what the anchor uses; a bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. Intent defaults to inspect; cut sections carry continue_with.")]
    public CallToolResult LurpContext(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. Pass symbol or file with line, not both.")] string? symbol = null,
        [Description("Source file path relative to the directory containing the solution, with forward slashes (use with line).")] string? file = null,
        [Description("1-based line number in the file.")] int? line = null,
        [Description("Intent hint: inspect | modify | diagnose (default: inspect).")]
        string? intent = null,
        [Description("Byte budget for capsule content: UTF-8 bytes of the compact serialized capsule (default: 24000, or 40000 when the anchor resolves to a type (from symbol or file+line) and content_budget is omitted; at most 400000 and at most max_bytes).")]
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
            var capsuleFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Compact);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);
            var measuredBytes = ContextCapsuleJson.Measure(capsule);
            if (measuredBytes > capsule.Budget)
                throw new McpProtocolException($"content_budget: the mandatory capsule metadata is {measuredBytes} UTF-8 bytes, over the {capsule.Budget}-byte ceiling. Raise content_budget.", McpErrorCode.InvalidParams);

            var isActive = _session.IsActiveSnapshot(snapshotId);
            ContextToolResponse BuildEnvelope(ContextCapsule value) => new(snapshotId, capsuleFreshness, isActive,
                ContextCapsuleJson.SerializeToElement(value, assemblyOptions.DeliveryFormat));
            var capsuleEnvelope = BuildEnvelope(capsule);
            var envelopeBytes = PageByteCap.Utf8Bytes(JsonSerializer.Serialize(capsuleEnvelope, LurpJsonOptions.Compact));
            var envelopeOverhead = envelopeBytes - measuredBytes;
            if (envelopeBytes > contentBudget && contentBudget > envelopeOverhead)
            {
                capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup,
                    assemblyOptions with { Budget = contentBudget - envelopeOverhead }, store, store, store, cancellationToken);
                capsuleEnvelope = BuildEnvelope(capsule);
            }

            return McpToolResult.Success(capsuleEnvelope);
        }, cancellationToken);
    }
}

internal sealed record ContextToolResponse(
    string snapshot_id, object freshness, bool pinned, JsonElement capsule);
