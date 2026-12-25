using System.Text.Json;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

internal static class CompactParityOracle
{
    internal static string Inline(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("\r\n", " ", StringComparison.Ordinal)
                   .Replace('\r', ' ')
                   .Replace('\n', ' ');

    internal static string StripGlobal(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Replace("global::", string.Empty, StringComparison.Ordinal);

    internal static Dictionary<string, string> DetailFields(JsonElement? detail)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (detail is null || detail.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return result;
        if (detail.Value.ValueKind != JsonValueKind.Object)
        {
            result[""] = Inline(StripGlobal(detail.Value.ToString()));
            return result;
        }
        foreach (var prop in detail.Value.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            var value = prop.Value.ValueKind switch
            {
                JsonValueKind.String => Inline(StripGlobal(prop.Value.GetString())),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Array => string.Join(",", prop.Value.EnumerateArray()
                    .Select(static e => Inline(StripGlobal(e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())))),
                _ => Inline(StripGlobal(prop.Value.GetRawText()))
            };
            result[prop.Name] = value;
        }
        return result;
    }

    internal static Dictionary<string, string> DetailFieldsFromJson(string? detailJson)
    {
        if (string.IsNullOrEmpty(detailJson))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(detailJson);
        return DetailFields(document.RootElement.Clone());
    }

    internal static Dictionary<string, string> ParseDetailFields(string? detail)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(detail))
            return result;
        foreach (var seg in ScanSegments(detail))
        {
            if (seg.Key is null)
                throw new InvalidOperationException($"Unexpected bare detail token '{seg.Value}' in '{detail}'.");
            result[seg.Key] = seg.Value;
        }
        return result;
    }

    internal static (string? Signature, Dictionary<string, string> Meta) MetadataFields(JsonElement? metadata)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        if (metadata is null || metadata.Value.ValueKind != JsonValueKind.Object)
            return (null, meta);

        string? signature = null;
        var accessibility = metadata.Value.TryGetProperty("accessibility", out var acc) && acc.ValueKind == JsonValueKind.String
            ? acc.GetString()
            : null;
        foreach (var prop in metadata.Value.EnumerateObject())
        {
            if (prop.Name == "signature")
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    signature = Inline(StripGlobal(prop.Value.GetString()));
                continue;
            }
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.False:
                    continue;
                case JsonValueKind.True:
                    meta[prop.Name] = "true";
                    continue;
                case JsonValueKind.Null:
                    if (prop.Name == "constant_value")
                        meta[prop.Name] = "null";
                    continue;
                case JsonValueKind.Array:
                {
                    var values = prop.Value.EnumerateArray()
                        .Select(static e => Inline(StripGlobal(e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())))
                        .ToArray();
                    if (values.Length == 0)
                        continue;
                    meta[prop.Name] = string.Join(",", values);
                    continue;
                }
                case JsonValueKind.String:
                {
                    var text = prop.Value.GetString() ?? string.Empty;
                    if (prop.Name == "effective_accessibility" && text == accessibility)
                        continue;
                    meta[prop.Name] = Inline(StripGlobal(text));
                    continue;
                }
                default:
                    meta[prop.Name] = Inline(StripGlobal(prop.Value.GetRawText()));
                    continue;
            }
        }
        return (signature, meta);
    }
}
