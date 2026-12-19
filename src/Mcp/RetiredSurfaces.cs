namespace Lurp.Mcp;

internal static class RetiredSurfaces
{
    internal static readonly IReadOnlyDictionary<string, string> Messages =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lurp_find_symbol"] = "lurp_find_symbol was removed in contract 12; call lurp_get_symbol with view=\"summary\".",
            ["find-symbol"] = "find-symbol was removed in contract 12; run get-symbol --view=metadata."
        };

    internal static readonly IReadOnlyDictionary<(string Tool, string Parameter, string Value), string> ParameterMessages =
        new Dictionary<(string Tool, string Parameter, string Value), string>
        {
            [("lurp_get_symbol", "view", "all")] = "view=\"all\" was removed in contract 12; use view=\"source\"."
        };

    internal static string? Message(string? name) =>
        name is not null && Messages.TryGetValue(name, out var message) ? message : null;

    internal static string? ParameterMessage(string tool, string parameter, string value) =>
        ParameterMessages.TryGetValue((tool, parameter, value), out var message) ? message : null;
}
