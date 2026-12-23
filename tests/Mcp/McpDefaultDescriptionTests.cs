using System.Text.Json;
using Lurp.Parity.Shared;

namespace Lurp.Tests.Mcp;

public sealed class McpDefaultDescriptionTests : IntegrationTestBase
{
    private const string MaxBytesText =
        "UTF-8 byte ceiling for the compact payload: default 40000, at most 400000.";

    private static readonly string[] NonStatusReadTools =
    [
        "lurp_context", "lurp_dead_candidates", "lurp_diagnostics", "lurp_diff", "lurp_get_annotations",
        "lurp_get_source", "lurp_get_symbol", "lurp_grep", "lurp_impact", "lurp_navigate",
        "lurp_outline", "lurp_query", "lurp_refresh", "lurp_search", "lurp_timings"
    ];

    [Fact]
    public async Task EveryNonStatusReadTool_SharesTheMaxBytesDescription()
    {
        CreateProject("DescProj", new Dictionary<string, string> { ["Foo.cs"] = "namespace DescProj { public class Foo { } }" });
        await RunFullIndexAsync(DbPath);
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("max-bytes-description", timeout);
        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var descriptions = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(
                static tool => tool.GetProperty("name").GetString()!,
                static tool => tool.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("max_bytes", out var maxBytes)
                    ? maxBytes.GetProperty("description").GetString()
                    : null,
                StringComparer.Ordinal);

        Assert.Equal(15, NonStatusReadTools.Length);
        var sharing = descriptions.Where(static pair => pair.Value == MaxBytesText).Select(static pair => pair.Key)
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(NonStatusReadTools, sharing);
        Assert.True(descriptions.TryGetValue("lurp_status", out var status));
        Assert.NotNull(status);
        Assert.NotEqual(MaxBytesText, status);
        Assert.Equal(0, server.Close(5000));
    }
}

public sealed class StatusToolDescriptionTests
{
    [Fact]
    public void DocumentsParameter_StatesThePathBase()
    {
        var type = Lurp.Mcp.McpServeHandler.ReadToolTypes.Single(candidate => candidate.Name == "StatusTool");
        var method = Lurp.Tests.Docs.DocRenderers.ToolMethods(type).Single();
        var documents = method.GetParameters().Single(parameter => parameter.Name == "documents");
        var description = documents.GetCustomAttributes(inherit: false)
            .OfType<System.ComponentModel.DescriptionAttribute>()
            .SingleOrDefault()?.Description;
        Assert.NotNull(description);
        Assert.Contains("relative to the directory containing the solution", description, StringComparison.Ordinal);
    }
}
