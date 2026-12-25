using Lurp.Mcp.Formatting;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Mcp;

internal sealed record SnapshotTransition(string? from, string to);

internal static class McpToolResult
{
    internal static CallToolResult Paged(int itemCount, Func<int, string> render, int budget, bool enforceCeiling = true)
    {
        var fitting = itemCount == 0
            ? 0
            : PageByteCap.LargestFitting(1, itemCount,
                count => PageByteCap.Utf8Bytes(render(count)) <= budget) ?? 1;
        return Success(render(fitting), enforceCeiling ? budget : null);
    }

    internal static CallToolResult Success(string text, int? maxBytes = null)
    {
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
            StructuredContent = null
        };
    }

    internal static string FormatTransitionHeader(SnapshotTransition transition) =>
        $"snapshot_updated: {(transition.from is null ? "none" : McpTextPrimitives.ShortSnapshot(transition.from))} -> {McpTextPrimitives.ShortSnapshot(transition.to)}\n";

    internal static int TransitionOverheadBytes(SnapshotTransition? transition) =>
        transition is null ? 0 : PageByteCap.Utf8Bytes(FormatTransitionHeader(transition));

    internal static CallToolResult WithSnapshotTransition(CallToolResult result, SnapshotTransition? transition, int? maxBytes = null)
    {
        if (transition is null || result.IsError == true)
            return EnsureWithinBudget(result, maxBytes);

        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
        return Success(FormatTransitionHeader(transition) + text, maxBytes);
    }

    internal static bool ExceedsBudget(CallToolResult result, int? maxBytes) =>
        maxBytes.HasValue
        && result.IsError != true
        && PayloadBytes(result) > maxBytes.Value;

    internal static CallToolResult EnsureWithinBudget(CallToolResult result, int? maxBytes)
    {
        if (!maxBytes.HasValue || result.IsError == true)
            return result;

        var bytes = PayloadBytes(result);
        if (bytes > maxBytes.Value)
            throw new McpProtocolException(
                $"max_bytes: the payload is {bytes} UTF-8 bytes, over the {maxBytes.Value}-byte ceiling. Narrow the scope or raise max_bytes.",
                McpErrorCode.InvalidParams);

        return result;
    }

    private static int PayloadBytes(CallToolResult result) =>
        PageByteCap.Utf8Bytes(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty);
}
