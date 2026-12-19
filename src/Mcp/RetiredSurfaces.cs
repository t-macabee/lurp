namespace Lurp.Mcp;

internal static class RetiredSurfaces
{
    internal static readonly IReadOnlyDictionary<string, string> Messages =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lurp_find_symbol"] = "lurp_find_symbol was removed in contract 12; call lurp_get_symbol with view=\"summary\".",
            ["find-symbol"] = "find-symbol was removed in contract 12; run get-symbol --view=metadata."
        };

    internal static string? Message(string? name) =>
        name is not null && Messages.TryGetValue(name, out var message) ? message : null;
}
