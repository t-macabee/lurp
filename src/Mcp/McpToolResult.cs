using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Mcp;

internal sealed record SnapshotTransition(string? from, string to);

internal static class McpToolResult
{
    internal static CallToolResult Success<T>(T payload, int? maxBytes = null) =>
        Success(JsonSerializer.SerializeToElement(payload, LurpJsonOptions.Compact), maxBytes);

    internal static CallToolResult Paged<T>(int itemCount, Func<int, T> compose, int budget, bool enforceCeiling = true)
    {
        var fitting = itemCount == 0
            ? 0
            : PageByteCap.LargestFitting(1, itemCount,
                count => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(compose(count), LurpJsonOptions.Compact)) <= budget) ?? 1;
        return Success(compose(fitting), enforceCeiling ? budget : null);
    }

    internal static CallToolResult Success(JsonElement structuredContent, int? maxBytes = null)
    {
        var text = structuredContent.GetRawText();
        if (maxBytes.HasValue)
        {
            var bytes = PageByteCap.Utf8Bytes(text);
            if (bytes > maxBytes.Value)
                throw new McpProtocolException(
                    $"max_bytes: the payload is {bytes} UTF-8 bytes, over the {maxBytes.Value}-byte ceiling. Narrow the scope or raise max_bytes.",
                    McpErrorCode.InvalidParams);
        }

        return new()
        {
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = structuredContent
        };
    }

    internal static int TransitionOverheadBytes(SnapshotTransition? transition)
    {
        if (transition is null)
            return 0;

        var serialized = JsonSerializer.Serialize(transition, LurpJsonOptions.Compact);
        return PageByteCap.Utf8Bytes(",\"snapshot_updated\":") + PageByteCap.Utf8Bytes(serialized);
    }

    internal static CallToolResult WithSnapshotTransition(CallToolResult result, SnapshotTransition? transition, int? maxBytes = null)
    {
        if (transition is null || result.StructuredContent is not { ValueKind: JsonValueKind.Object } structured)
            return EnsureWithinBudget(result, maxBytes);

        var obj = JsonSerializer.Deserialize<JsonObject>(structured)!;
        obj["snapshot_updated"] = JsonSerializer.SerializeToNode(transition, LurpJsonOptions.Compact);
        return Success(JsonSerializer.SerializeToElement(obj, LurpJsonOptions.Compact), maxBytes);
    }

    internal static bool ExceedsBudget(CallToolResult result, int? maxBytes) =>
        maxBytes.HasValue
        && result.StructuredContent is { ValueKind: JsonValueKind.Object }
        && PayloadBytes(result) > maxBytes.Value;

    internal static CallToolResult EnsureWithinBudget(CallToolResult result, int? maxBytes)
    {
        if (!maxBytes.HasValue || result.StructuredContent is not { ValueKind: JsonValueKind.Object })
            return result;

        var bytes = PayloadBytes(result);
        if (bytes > maxBytes.Value)
            throw new McpProtocolException(
                $"max_bytes: the payload is {bytes} UTF-8 bytes, over the {maxBytes.Value}-byte ceiling. Narrow the scope or raise max_bytes.",
                McpErrorCode.InvalidParams);

        return result;
    }

    private static int PayloadBytes(CallToolResult result)
    {
        if (result.StructuredContent is not { ValueKind: JsonValueKind.Object } structured)
            return 0;
        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? structured.GetRawText();
        return PageByteCap.Utf8Bytes(text);
    }
}
