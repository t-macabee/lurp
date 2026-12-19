using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Mcp;

internal static class McpToolResult
{
    internal static CallToolResult Success<T>(T payload, int? maxBytes = null) =>
        Success(JsonSerializer.SerializeToElement(payload, LurpJsonOptions.Compact), maxBytes);

    internal static CallToolResult Paged<T>(int itemCount, Func<int, T> compose, int budget)
    {
        var fitting = itemCount == 0
            ? 0
            : PageByteCap.LargestFitting(1, itemCount,
                count => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(compose(count), LurpJsonOptions.Compact)) <= budget) ?? 1;
        return Success(compose(fitting), budget);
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
}
