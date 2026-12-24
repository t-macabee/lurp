namespace Lurp.Mcp;

internal static class RetiredSurfaces
{
    internal static readonly IReadOnlyDictionary<string, string> ToolMessages =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lurp_find_symbol"] = "lurp_find_symbol was removed in contract 12; call lurp_get_symbol with view=\"summary\".",
            ["lurp_grep"] = "lurp_grep was removed in contract 13; use native grep/rg or run 'lurp --mode=grep'.",
            ["lurp_get_source"] = "lurp_get_source was removed in contract 13; use native file reading for workspace files, lurp_get_symbol (with file + start_line/end_line or symbol + view=\"source\") for stored or generated code, or run 'lurp --mode=get-source'.",
            ["lurp_outline"] = "lurp_outline was removed in contract 13; call lurp_get_symbol with file (without line) or run 'lurp --mode=outline'.",
            ["lurp_navigate"] = "lurp_navigate was removed in contract 13; call lurp_get_symbol with file and line or run 'lurp --mode=navigate'.",
            ["lurp_timings"] = "lurp_timings was removed in contract 13; run 'lurp --mode=timings'.",
            ["lurp_get_annotations"] = "lurp_get_annotations was removed in contract 13; run 'lurp --mode=get-annotations'.",
            ["lurp_retract_annotation"] = "lurp_retract_annotation was removed in contract 13; run 'lurp --mode=retract-annotation'.",
            ["lurp_refresh"] = "lurp_refresh was removed in contract 13; MCP sessions now advance automatically to the latest complete snapshot (respecting any persistent --mode=pin-snapshot pin) and report snapshot_updated on transitions.",
        };

    internal static readonly IReadOnlyDictionary<string, string> ModeMessages =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["find-symbol"] = "find-symbol was removed in contract 12; run get-symbol --view=metadata."
        };

    internal static readonly IReadOnlyDictionary<(string Tool, string Parameter, string Value), string> ParameterMessages =
        new Dictionary<(string Tool, string Parameter, string Value), string>
        {
            [("lurp_get_symbol", "view", "all")] = "view=\"all\" was removed in contract 12; use view=\"source\"."
        };

    internal const string ContextContinuationMessage =
        "lurp_context tier continuation was removed in contract 12; use a section's continue_with lurp_query request instead.";

    internal const string ContextCliContinuationMessage =
        "lurp_context tier continuation was removed in contract 12; continue a cut section with --mode=query, using the arguments in its continue_with lurp_query request.";

    internal static readonly IReadOnlySet<string> ContextRetiredParameters = new HashSet<string>(StringComparer.Ordinal)
    {
        "tier", "tier_limit", "cursor"
    };

    internal static readonly IReadOnlySet<string> ContextRetiredFlags = new HashSet<string>(StringComparer.Ordinal)
    {
        "--tier", "--tier-limit", "--cursor"
    };

    internal static string? ToolMessage(string? name) =>
        name is not null && ToolMessages.TryGetValue(name, out var message) ? message : null;

    internal static string? ModeMessage(string? name) =>
        name is not null && ModeMessages.TryGetValue(name, out var message) ? message : null;

    internal static string? ParameterMessage(string? tool, string parameter) =>
        tool == "lurp_context" && ContextRetiredParameters.Contains(parameter)
            ? ContextContinuationMessage
            : tool is null ? null : ParameterMessage(tool, parameter, string.Empty);

    internal static string? CliFlagMessage(string mode, string arg) =>
        mode == "context" && ContextRetiredFlags.Any(flag =>
            string.Equals(arg, flag, StringComparison.Ordinal) ||
            arg.StartsWith(flag + "=", StringComparison.Ordinal))
            ? ContextCliContinuationMessage
            : null;

    internal static string? ParameterMessage(string tool, string parameter, string value) =>
        ParameterMessages.TryGetValue((tool, parameter, value), out var message) ? message : null;
}
