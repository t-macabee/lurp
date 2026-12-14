using System.Text.Json;

namespace Lurp.Storage;

internal static class CanonicalSetJson
{
    internal static List<string> Normalize(IEnumerable<string> ids) =>
        ids.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToList();

    internal static string Serialize(IEnumerable<IEnumerable<string>> alternatives)
    {
        var canonical = alternatives
            .Select(static alternative => Normalize(alternative))
            .Where(static alternative => alternative.Count > 0)
            .OrderBy(static alternative => string.Join("\n", alternative), StringComparer.Ordinal)
            .ToList();
        return JsonSerializer.Serialize(canonical);
    }
}
