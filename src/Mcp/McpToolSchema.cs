using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp;

internal static class McpToolSchema
{
    private static readonly Dictionary<string, ParameterInfo[]> ToolParameters = McpServeHandler.ReadToolTypes
        .Concat(McpServeHandler.WriteToolTypes)
        .SelectMany(type => type.GetMethods())
        .Select(method => (Method: method, Tool: method.GetCustomAttribute<McpServerToolAttribute>()))
        .Where(entry => entry.Tool is not null)
        .ToDictionary(entry => entry.Tool!.Name!, entry => entry.Method.GetParameters(), StringComparer.Ordinal);

    private static readonly Dictionary<string, string[]> RequiredParameters = ToolParameters
        .ToDictionary(entry => entry.Key, entry => entry.Value
            .Where(parameter => parameter.IsDefined(typeof(McpRequiredAttribute)))
            .Select(parameter => parameter.Name!)
            .ToArray(), StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, Lazy<JsonElement>> InputSchemas = new(StringComparer.Ordinal);

    internal static Type? GetParameterType(string toolName, string parameterName) =>
        ToolParameters.TryGetValue(toolName, out var parameters)
            ? parameters.FirstOrDefault(parameter => parameter.Name == parameterName)?.ParameterType
            : null;

    internal static bool IsRequired(string toolName, string parameterName) =>
        RequiredParameters.TryGetValue(toolName, out var required) &&
        required.Contains(parameterName, StringComparer.Ordinal);

    internal static JsonElement GetInputSchema(Tool tool) => InputSchemas.GetOrAdd(tool.Name,
        static (name, inputSchema) => new Lazy<JsonElement>(() => NormalizeInputSchema(name, inputSchema)),
        tool.InputSchema).Value;

    internal static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListToolsFilter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            foreach (var tool in result.Tools)
                tool.InputSchema = GetInputSchema(tool);
            return result;
        };

    private static JsonElement NormalizeInputSchema(string toolName, JsonElement inputSchema)
    {
        var schema = JsonSerializer.Deserialize<JsonObject>(inputSchema)!;
        if (RequiredParameters.TryGetValue(toolName, out var required) && required.Length > 0)
        {
            schema["required"] = new JsonArray(required.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
            if (schema["properties"] is JsonObject properties)
            {
                foreach (var name in required)
                {
                    if (properties[name] is not JsonObject property)
                        continue;

                    DropNullType(property);
                    if (property["default"] is null)
                        property.Remove("default");
                }
            }
        }

        DropNullArrayElements(schema);
        return JsonSerializer.SerializeToElement(schema);
    }

    // The SDK advertises string[]? items as ["string","null"]. No tool accepts a null element.
    private static void DropNullArrayElements(JsonObject schema)
    {
        if (schema["properties"] is not JsonObject properties)
            return;

        foreach (var (_, property) in properties)
        {
            if (property?["items"] is JsonObject items)
                DropNullType(items);
        }
    }

    private static void DropNullType(JsonObject schema)
    {
        if (schema["type"] is not JsonArray types)
            return;

        for (var index = types.Count - 1; index >= 0; index--)
        {
            if (types[index]?.GetValue<string>() == "null")
                types.RemoveAt(index);
        }

        if (types.Count == 1)
            schema["type"] = types[0]?.GetValue<string>();
    }
}
