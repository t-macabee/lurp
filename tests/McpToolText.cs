using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests;

internal static class McpToolText
{
    internal static string Of(CallToolResult result)
    {
        if (result.IsError == true)
            throw new InvalidOperationException($"MCP tool returned an error result: {SingleText(result)}");
        return SingleText(result);
    }

    internal static JsonElement StructuredOf(CallToolResult result) =>
        result.StructuredContent
        ?? throw new InvalidOperationException("MCP tool result has no structured content.");

    private static string SingleText(CallToolResult result)
    {
        if (result.Content is not [TextContentBlock text])
            throw new InvalidOperationException("MCP tool result must have exactly one text content block.");
        return text.Text;
    }
}
