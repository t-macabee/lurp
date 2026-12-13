using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Lurp.Mcp;

internal static class McpToolResult
{
    internal static CallToolResult Success<T>(T payload) =>
        Success(JsonSerializer.SerializeToElement(payload, LurpJsonOptions.Compact));

    internal static CallToolResult Success(JsonElement structuredContent) => new()
    {
        Content = [new TextContentBlock { Text = structuredContent.GetRawText() }],
        StructuredContent = structuredContent
    };
}
