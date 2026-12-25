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
    internal const int DefaultBriefingBudget = 8_000;
    internal const int DefaultSectionsBudget = McpLimits.DefaultPayloadBytes;

    private readonly McpSessionContext _session;

    public ContextTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_context", Title = "Lurp Context Capsule", ReadOnly = true, OpenWorld = false)]
    [Description("Assemble a bounded context briefing or selected capsule sections around an anchor symbol or file+line. Incoming means callers; outgoing means what the anchor uses; a bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. Omitting sections returns a lean briefing (anchor source, exact section counts, topology, uncertainties, completeness, and ready continue hints); pass sections to expand specific sections or all. Intent defaults to inspect.")]
    public CallToolResult LurpContext(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. Pass symbol or file with line, not both.")] string? symbol = null,
        [Description("Source file path relative to the directory containing the solution, with forward slashes (use with line).")] string? file = null,
        [Description("1-based line number in the file.")] int? line = null,
        [Description("Intent hint: inspect | modify | diagnose (default: inspect).")]
        string? intent = null,
        [Description("Sections to expand, comma-separated: contracts, direct_callees, direct_callers, registered_implementations, relevant_tests, surrounding_source, paths or all. Omit for a lean briefing with counts and continue hints.")]
        string? sections = null,
        [Description("Rendered compact text byte budget in UTF-8 bytes (default 8000 in briefing mode, 16000 when sections is specified; max 400000 and <= max_bytes).")]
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

            var sectionMode = ContextAssemblyMode.Briefing;
            ContextSectionSet parsedSections = default;
            if (sections is not null)
            {
                if (!ContextSections.TryParse(sections, out parsedSections, out var badSection))
                {
                    if (badSection is null)
                        throw new McpProtocolException($"sections: value must not be empty. Use {ContextSections.Vocabulary}.", McpErrorCode.InvalidParams);
                    throw new McpProtocolException($"sections: unknown value '{badSection}'. Use {ContextSections.Vocabulary}.", McpErrorCode.InvalidParams);
                }
                sectionMode = parsedSections.IsAll ? ContextAssemblyMode.Full : ContextAssemblyMode.Selected;
            }
            var configuredBudget = request.ContentBudget
                ?? (sectionMode == ContextAssemblyMode.Briefing ? DefaultBriefingBudget : DefaultSectionsBudget);

            var (binding, bindError) = request.Bind(store, snapshotId);
            if (bindError != null)
                throw new McpProtocolException(bindError.FormatMcp(), McpErrorCode.InvalidParams);

            var lookup = new ContextLookup(snapshotId, binding!.ResolvedSymbolId, request.File, request.Line);

            cancellationToken.ThrowIfCancellationRequested();
            var freshnessStamp = _session.GetFreshness(store, snapshotId, cancellationToken);
            var isActive = _session.IsActiveSnapshot(snapshotId);
            var collidingDocIds = _session.GetCollidingDocIds(store, snapshotId);
            string Render(ContextCapsule value) => McpContextFormatter.Format(value, freshnessStamp, isActive, collidingDocIds);
            int Measure(ContextCapsule value) => PageByteCap.Utf8Bytes(Render(value));
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, configuredBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail,
                CapsuleDeliveryFormat.Compact, sectionMode, parsedSections, Measure);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store, cancellationToken);
            var text = Render(capsule);
            var textBytes = PageByteCap.Utf8Bytes(text);

            if (textBytes > configuredBudget && (request.ContentBudget.HasValue || configuredBudget <= contentBudget))
                throw new McpProtocolException(
                    $"content_budget: the mandatory capsule metadata is {textBytes} UTF-8 bytes, over the {configuredBudget}-byte ceiling. Raise content_budget.",
                    McpErrorCode.InvalidParams);

            if (textBytes > contentBudget && contentBudget < configuredBudget)
            {
                capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup,
                    assemblyOptions with { Budget = contentBudget }, store, store, store, cancellationToken);
                text = Render(capsule);
            }

            return McpToolResult.Success(text);
        }, cancellationToken);
    }
}
