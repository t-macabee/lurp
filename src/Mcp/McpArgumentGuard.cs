using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp;

/// <summary>
///     Checks tool argument names and JSON types before the SDK reads the arguments.
/// </summary>
internal static class McpArgumentGuard
{
    internal static string? FindUnknownArgument(JsonElement inputSchema, IEnumerable<string> argumentNames) =>
        FindUnknownArgumentInProperties(GetProperties(inputSchema), argumentNames);

    private static string? FindUnknownArgumentInProperties(JsonElement properties, IEnumerable<string> argumentNames) =>
        argumentNames.FirstOrDefault(name =>
            properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(name, out _));

    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            if (context.MatchedPrimitive is not McpServerTool tool)
            {
                if (RetiredSurfaces.ToolMessage(context.Params?.Name) is { } retired)
                    return McpErrorMapper.ToToolResult(new McpProtocolException(retired, McpErrorCode.InvalidParams));
                return await next(context, cancellationToken);
            }

            var arguments = context.Params?.Arguments;
            if (arguments is { Count: > 0 })
            {
                var protocolTool = tool.ProtocolTool;
                foreach (var name in arguments.Keys)
                {
                    if (RetiredSurfaces.ParameterMessage(protocolTool.Name, name) is { } retiredParameter)
                        return McpErrorMapper.ToToolResult(new McpProtocolException(retiredParameter, McpErrorCode.InvalidParams));
                }
                var properties = GetProperties(McpToolSchema.GetInputSchema(protocolTool));
                var unknown = FindUnknownArgumentInProperties(properties, arguments.Keys);
                if (unknown != null)
                {
                    var names = properties.ValueKind == JsonValueKind.Object
                        ? properties.EnumerateObject().Select(property => property.Name)
                        : [];
                    return McpErrorMapper.ToToolResult(new McpProtocolException(
                        $"unknown parameter '{unknown}' for {protocolTool.Name}. Valid parameters: {string.Join(", ", names)}.",
                        McpErrorCode.InvalidParams));
                }

                foreach (var (name, value) in arguments)
                {
                    // Let the tool report a null required value as it reports an omitted value.
                    if (value.ValueKind == JsonValueKind.Null && McpToolSchema.IsRequired(protocolTool.Name, name))
                        continue;

                    var parameterType = McpToolSchema.GetParameterType(protocolTool.Name, name);
                    if (FindTypeError(properties.GetProperty(name), value, parameterType) is { } error)
                        return McpErrorMapper.ToToolResult(new McpProtocolException(
                            $"parameter '{name}{error.Path}' for {protocolTool.Name} must be {error.Expected}.",
                            McpErrorCode.InvalidParams));
                }
            }

            try
            {
                return await next(context, cancellationToken);
            }
            catch (McpProtocolException ex)
            {
                return McpErrorMapper.ToToolResult(ex);
            }
        };

    private static JsonElement GetProperties(JsonElement inputSchema) =>
        inputSchema.ValueKind == JsonValueKind.Object && inputSchema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties
            : default;

    private static (string Path, string Expected)? FindTypeError(
        JsonElement schema, JsonElement value, Type? parameterType)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type))
            return null;

        if (type.ValueKind == JsonValueKind.String && !MatchesType(type.GetString(), value, parameterType))
            return ("", DescribeType(type.GetString()));

        if (type.ValueKind == JsonValueKind.Array &&
            !type.EnumerateArray().Any(option => MatchesType(option.GetString(), value, parameterType)))
        {
            var expected = type.EnumerateArray().Select(option => option.GetString())
                .Where(option => option != "null" || type.GetArrayLength() == 1).Select(DescribeType);
            return ("", string.Join(" or ", expected));
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var elementType = parameterType?.GetElementType();
            var index = 0;
            foreach (var element in value.EnumerateArray())
            {
                if (FindTypeError(items, element, elementType) is { } error)
                    return ($"[{index}]{error.Path}", error.Expected);
                index++;
            }
        }

        return null;
    }

    private static bool MatchesType(string? type, JsonElement value, Type? parameterType) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "integer" => value.ValueKind == JsonValueKind.Number &&
                     (parameterType == typeof(long) || parameterType == typeof(long?)
                         ? value.TryGetInt64(out _)
                         : value.TryGetInt32(out _)),
        "number" => value.ValueKind == JsonValueKind.Number,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true
    };

    private static string DescribeType(string? type) => type switch
    {
        "string" => "a string",
        "integer" => "an integer",
        "number" => "a number",
        "boolean" => "a boolean",
        "array" => "an array",
        "object" => "an object",
        _ => type ?? "null"
    };
}
