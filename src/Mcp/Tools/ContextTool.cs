using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Workspace;
using ModelContextProtocol;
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
    [Description("Assemble a context capsule for a symbol or file location. Exactly one of symbol or file+line is required. Intent: inspect | modify | diagnose (default: inspect). Supports tier continuation via tier/cursor; a tier page ends at tier_limit items or at 40,000 bytes of text, whichever comes first, and page_end is limit or size. Passing file without line, or line without file, is an error, also when symbol is given. Combining tier with intent, content_budget or a nonempty affected_project is an error, as is a nonempty cursor without tier.")]
    public string LurpContext(
        string? symbol = null,
        string? file = null,
        int? line = null,
        [Description("Intent hint: inspect | modify | diagnose (default: inspect).")]
        string? intent = null,
        [Description("Token budget for capsule content (default: 8000, or 16000 when the anchor resolves to a type (from symbol or file+line) and content_budget is omitted).")]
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
        CancellationToken cancellationToken = default) =>
        _session.RunReadTool(snapshot_id, (store, snapshotId) =>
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

            McpLimits.RequireAtMost(content_budget, McpLimits.MaxContentBudget, "content_budget");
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

                ContextToolResponse Envelope(CapsuleTierPage tierPage) => new(snapshotId, freshness, true, null, new
                {
                    tier = tierPage.TierName,
                    symbol_id = tierPage.SymbolId,
                    fully_qualified_name = tierPage.FullyQualifiedName,
                    kind = tierPage.Kind,
                    total_items = tierPage.TotalItems,
                    offset = tierPage.Offset,
                    next_cursor = tierPage.HasMore
                        ? new SequenceCursor(snapshotId, binding.Fingerprint!, ContextRequest.CursorKind, binding.Offset + tierPage.Items.Count).Encode()
                        : null,
                    page_end = tierPage.PageEnd,
                    // The tier is rebuilt in isolation, so no capsule token budget applies here.
                    // Mirrors ContextHandler.RunTierContinuation: keep false so the page
                    // is not mistaken for a budgeted capsule section.
                    budget_applied = false,
                    items = tierPage.Items
                });

                var page = ContextAssembler.FitTierPage(fullPage,
                    candidate => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(Envelope(candidate), LurpJsonOptions.Compact)));
                var envelope = Envelope(page);

                return JsonSerializer.Serialize(envelope, LurpJsonOptions.Compact);
            }

            var lookup = new ContextLookup(snapshotId, binding!.ResolvedSymbolId, request.File, request.Line);
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Compact);

            cancellationToken.ThrowIfCancellationRequested();
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);

            return WriteCapsuleEnvelope(snapshotId, _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken),
                ContextCapsuleJson.Serialize(capsule, assemblyOptions.DeliveryFormat));
        }, cancellationToken);

    /// <summary>
    ///     Writes the capsule envelope around the capsule text that the delivery
    ///     estimate measured, byte for byte. The property names and order are those
    ///     of <see cref="ContextToolResponse"/>, the tool's output schema type.
    /// </summary>
    private static string WriteCapsuleEnvelope(string snapshotId, object freshness, string capsuleJson)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(ContextToolResponse.snapshot_id), snapshotId);
            writer.WritePropertyName(nameof(ContextToolResponse.freshness));
            JsonSerializer.Serialize(writer, freshness, LurpJsonOptions.Compact);
            writer.WriteBoolean(nameof(ContextToolResponse.pinned), true);
            writer.WritePropertyName(nameof(ContextToolResponse.capsule));
            // The serializer produced this text, so it is valid JSON.
            writer.WriteRawValue(capsuleJson, skipInputValidation: true);
            writer.WriteNull(nameof(ContextToolResponse.tier_page));
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

internal sealed record ContextToolResponse(
    string snapshot_id, object freshness, bool pinned, JsonElement? capsule, object? tier_page);
