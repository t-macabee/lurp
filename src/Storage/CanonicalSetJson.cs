using System.Text.Json;

namespace Lurp.Storage;

internal static class CanonicalSetJson
{
    internal static List<string> Normalize(IEnumerable<string> ids) =>
        ids.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToList();

    internal static string Serialize(IEnumerable<IEnumerable<string>> alternatives)
    {
        var canonical = Canonicalize(alternatives);
        return JsonSerializer.Serialize(canonical);
    }

    internal static List<List<string>> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return [];

            var alternatives = new List<List<string>>();
            foreach (var element in root.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Array)
                    return [];

                var ids = new List<string>();
                var valid = true;
                foreach (var id in element.EnumerateArray())
                {
                    if (id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
                    {
                        valid = false;
                        break;
                    }

                    ids.Add(id.GetString()!);
                }

                if (valid && ids.Count > 0)
                    alternatives.Add(ids);
            }

            return Canonicalize(alternatives);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string SerializeFlat(IEnumerable<string> values) =>
        JsonSerializer.Serialize(Normalize(values));

    internal static List<string> DeserializeFlat(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            var values = new List<string>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
                    return [];
                values.Add(element.GetString()!);
            }

            return Normalize(values);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string? MergeFlat(string? leftJson, string? rightJson) =>
        MergeFlatMany([leftJson, rightJson]);

    internal static string? MergeFlatMany(IEnumerable<string?> jsons)
    {
        var values = Normalize(jsons.SelectMany(DeserializeFlat));
        return values.Count == 0 ? null : JsonSerializer.Serialize(values);
    }

    internal static string? Merge(string? leftJson, string? rightJson) =>
        MergeMany([leftJson, rightJson]);

    internal static string? MergeMany(IEnumerable<string?> jsons)
    {
        var canonical = Canonicalize(jsons.SelectMany(Deserialize));
        return canonical.Count == 0 ? null : JsonSerializer.Serialize(canonical);
    }

    private static List<List<string>> Canonicalize(IEnumerable<IEnumerable<string>> alternatives)
    {
        var result = new List<List<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var alternative in alternatives)
        {
            var normalized = Normalize(alternative);
            if (normalized.Count == 0 || !seen.Add(Key(normalized)))
                continue;
            result.Add(normalized);
        }

        result.Sort(CompareAlternatives);
        return result;
    }

    internal static int CompareAlternatives(List<string> left, List<string> right)
    {
        var shared = Math.Min(left.Count, right.Count);
        for (var index = 0; index < shared; index++)
        {
            var comparison = StringComparer.Ordinal.Compare(left[index], right[index]);
            if (comparison != 0)
                return comparison;
        }

        return left.Count.CompareTo(right.Count);
    }

    internal static string Key(IEnumerable<string> ids) =>
        string.Concat(ids.Select(static id => $"{id.Length}:{id}"));
}
