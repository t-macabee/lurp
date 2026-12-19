using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Tests.Docs;

namespace Lurp.Tests;

/// <summary>
///     Pins every number an MCP tool description states as a default to the
///     owning constant. C# attribute arguments must be constants, so the
///     descriptions keep literal numbers; this test is what keeps them true.
/// </summary>
public sealed class McpDefaultDescriptionTests
{
    public static IEnumerable<object[]> NumericDefaults()
    {
        yield return [typeof(AnnotationsTool), "limit", AnnotationHandler.DefaultLimit];
        yield return [typeof(ContextTool), "content_budget", ContextRequest.DefaultBudget];
        yield return [typeof(ContextTool), "content_budget", ContextRequest.DefaultTypeAnchorBudget];
        yield return [typeof(DeadCandidatesTool), "limit", DeadCandidateLiveness.DefaultPageSize];
        yield return [typeof(DeadCandidatesTool), "limit", DeadCandidateLiveness.MaxPageSize];
        yield return [typeof(QueryTool), "limit", QueryRequest.DefaultLimit];
        yield return [typeof(QueryTool), "limit", McpLimits.MaxLimit];
        yield return [typeof(StatusTool), "max_bytes", StatusTool.DefaultMaxBytes];
        yield return [typeof(StatusTool), "max_bytes", McpLimits.MaxStatusBytes];
        yield return [typeof(GetSourceTool), "max_bytes", McpLimits.DefaultPayloadBytes];
        yield return [typeof(GetSymbolTool), "max_bytes", McpLimits.DefaultPayloadBytes];
        yield return [typeof(GetSourceTool), "context_lines", McpLimits.MaxContextLines];
        yield return [typeof(GetSymbolTool), "context_lines", McpLimits.MaxContextLines];
    }

    [Theory]
    [MemberData(nameof(NumericDefaults))]
    public void Description_StatesTheOwningConstant(Type toolType, string parameterName, int expected)
    {
        var method = DocRenderers.ToolMethods(toolType).Single();
        var parameter = method.GetParameters().Single(p => p.Name == parameterName);
        var description = parameter.GetCustomAttribute<DescriptionAttribute>()?.Description
            ?? method.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Matches($"(?<![0-9]){expected.ToString(CultureInfo.InvariantCulture)}(?![0-9])", description);
    }

    [Fact]
    public void DiagnosticsDescription_FitsTheLengthLimit_AndStatesTheDefaults()
    {
        var method = DocRenderers.ToolMethods(typeof(DiagnosticsTool)).Single();
        var description = method.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.True(
            description.Length < 450,
            $"the lurp_diagnostics description has {description.Length} characters; the limit is under 450");
        Assert.Contains("analyzers_skipped", description, StringComparison.Ordinal);
        Assert.Contains("IDE-only", description, StringComparison.Ordinal);
        Assert.Contains("default excludes Hidden", description, StringComparison.Ordinal);
        Assert.Contains("include_generated", description, StringComparison.Ordinal);
        Assert.Contains("default false", description, StringComparison.Ordinal);
        Assert.Contains("diagnostic_id", description, StringComparison.Ordinal);
        Assert.Contains("page.total", description, StringComparison.Ordinal);
    }
}
