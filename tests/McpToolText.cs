using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests;

internal static class McpToolText
{
    internal static string Of(CallToolResult result)
    {
        if (result.StructuredContent is not null)
            throw new InvalidOperationException("MCP tool result must not carry structuredContent.");
        if (result.IsError == true)
            throw new InvalidOperationException($"MCP tool returned an error result: {SingleText(result)}");
        return SingleText(result);
    }

    internal static string FromStdioResult(JsonElement result)
    {
        if (result.TryGetProperty("structuredContent", out _))
            throw new InvalidOperationException("MCP tool result must not carry structuredContent.");
        var content = result.GetProperty("content").EnumerateArray().Single();
        return content.GetProperty("text").GetString()!;
    }

    internal static string ErrorOf(CallToolResult result)
    {
        if (result.IsError != true)
            throw new InvalidOperationException($"MCP tool did not return an error result: {SingleText(result)}");
        return SingleText(result);
    }

    internal static string SingleText(CallToolResult result)
    {
        if (result.Content is not [TextContentBlock text])
            throw new InvalidOperationException("MCP tool result must have exactly one text content block.");
        return text.Text;
    }
}
