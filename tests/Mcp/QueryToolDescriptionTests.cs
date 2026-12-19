using System.ComponentModel;
using System.Reflection;
using Lurp.Mcp;
using Lurp.Tests.Docs;
using ModelContextProtocol.Server;

namespace Lurp.Tests.Mcp;

public sealed class QueryToolDescriptionTests
{
    private static (Type Type, MethodInfo Method) QueryToolMethod()
    {
        var type = typeof(McpServeHandler).Assembly.GetTypes()
            .SingleOrDefault(candidate => candidate.Name == "QueryTool");
        Assert.NotNull(type);
        var method = DocRenderers.ToolMethods(type!).Single();
        return (type!, method);
    }

    [Fact]
    public void Descriptions_FitTheExistingReadToolLimits_AndStateTheContract()
    {
        var (queryType, method) = QueryToolMethod();
        var description = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
        Assert.False(string.IsNullOrWhiteSpace(description));

        var otherReadTools = McpServeHandler.ReadToolTypes.Where(type => type != queryType).ToList();
        Assert.Equal(15, otherReadTools.Count);
        var longestTool = otherReadTools
            .SelectMany(DocRenderers.ToolMethods)
            .Select(candidate => candidate.GetCustomAttribute<DescriptionAttribute>()!.Description)
            .Max(text => text.Length);
        Assert.True(description!.Length <= longestTool,
            $"lurp_query description has {description.Length} characters; the existing maximum is {longestTool}.");

        foreach (var expected in new[]
                 {
                     "direction", "anchor-only", "direct", "via_contract", "via_override", "via_framework",
                     "20,000", "10,000", "40,000", "max_bytes", "compact"
                 })
            Assert.Contains(expected, description, StringComparison.Ordinal);

        var existingParameters = otherReadTools
            .SelectMany(DocRenderers.ToolMethods)
            .SelectMany(candidate => candidate.GetParameters())
            .Select(parameter => parameter.GetCustomAttribute<DescriptionAttribute>()?.Description)
            .Where(text => text != null)
            .Select(text => text!.Length)
            .Max();
        foreach (var parameter in method.GetParameters().Where(parameter => parameter.ParameterType != typeof(CancellationToken)))
        {
            var parameterDescription = parameter.GetCustomAttribute<DescriptionAttribute>()?.Description;
            if (parameterDescription == null)
                continue;
            Assert.True(parameterDescription.Length <= existingParameters,
                $"parameter '{parameter.Name}' description has {parameterDescription.Length} characters; the existing maximum is {existingParameters}.");
        }
    }
}
