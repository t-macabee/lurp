using System.Text.Json;
using Lurp.Shared;
using Lurp.Parity.Shared;

namespace Lurp.Tests.Mcp;

/// <summary>
///     Stdio boundary tests: write tools must not be registered unless
///     <c>--enable-write-tools</c> is passed, and malformed or oversized JSON-RPC
///     input must produce errors without killing the server (audit B5 test 5 and
///     A1 <c>McpBoundaryTests</c>).
/// </summary>
public sealed class McpStdioBoundaryTests : IntegrationTestBase
{
    private void SeedSnapshot() =>
        IndexedDirFixture.Create(1, stalePin: false, out _, out _, outputDir: TestDir);

    [Fact]
    public async Task Serve_ToolsList_OmitsOutputSchema_AndCallReturnsTextOnly()
    {
        SeedSnapshot();
        var args = new[] { "--mode=serve", "--enable-write-tools", $"--output-dir={TestDir}" };
        using var server = McpServeProcess.Start(LurpTool.Argv(args));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var tools = list.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(10, tools.Count);
        Assert.All(tools, tool => Assert.False(tool.TryGetProperty("outputSchema", out _)));
        var result = await server.Client.CallToolAsync("lurp_status", null, timeout);
        Assert.False(result.TryGetProperty("structuredContent", out _));
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        var text = content.GetProperty("text").GetString()!;
        Assert.StartsWith("status snapshot=", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Serve_WithoutWriteTools_ExposesReadToolsOnly_AndSurvivesMalformedInput()
    {
        SeedSnapshot();

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={Path.GetDirectoryName(DbPath)!}"));
        await server.Client.InitializeAsync("test", TimeSpan.FromSeconds(30));

        // Malformed JSON and an oversized unknown request must not kill the server.
        await server.Client.SendLineAsync("{not json");
        await server.Client.SendLineAsync("{\"jsonrpc\":\"2.0\",\"id\":98,\"method\":\"" + new string('x', 256 * 1024) + "\"}");

        var list = await server.Client.SendAsync("tools/list", null, TimeSpan.FromSeconds(60));
        var names = list.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("lurp_search", names);
        Assert.Equal(9, names.Count);
        Assert.DoesNotContain("lurp_index", names);
        Assert.DoesNotContain("lurp_retract_annotation", names);
    }

    [Fact]
    public async Task Serve_WithWriteTools_ExposesIndexOnly()
    {
        SeedSnapshot();

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--output-dir={Path.GetDirectoryName(DbPath)!}"));
        await server.Client.InitializeAsync("test", TimeSpan.FromSeconds(30));

        var list = await server.Client.SendAsync("tools/list", null, TimeSpan.FromSeconds(60));
        var names = list.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(10, names.Count);
        Assert.Contains("lurp_index", names);
        Assert.DoesNotContain("lurp_retract_annotation", names);
    }

    [Fact]
    public async Task Serve_ToolsList_DeclaresExactRequiredParameters_AndOmittedRequiredStillReturnsNamedError()
    {
        SeedSnapshot();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        var expected = new Dictionary<string, string[]>
        {
            ["lurp_impact"] = ["symbol"],
            ["lurp_search"] = ["query"],
            ["lurp_diff"] = ["from_snapshot", "to_snapshot"]
        };

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var tools = list.GetProperty("result").GetProperty("tools");
        Assert.Equal(10, tools.GetArrayLength());
        foreach (var tool in tools.EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString()!;
            var schema = tool.GetProperty("inputSchema");
            var actual = schema.TryGetProperty("required", out var required)
                ? required.EnumerateArray().Select(item => item.GetString()).ToArray()
                : [];
            Assert.Equal(expected.Remove(name, out var parameters) ? parameters : [], actual);
            foreach (var parameter in actual)
            {
                var property = schema.GetProperty("properties").GetProperty(parameter!);
                Assert.Equal("string", property.GetProperty("type").GetString());
                Assert.False(property.TryGetProperty("default", out _));
            }
        }
        Assert.Empty(expected);

        var search = await server.Client.SendAsync("tools/call", new { name = "lurp_search", arguments = new { } }, timeout);
        Assert.Equal("query is required.", McpArgumentGuardTests.AssertToolError(search));
        var impact = await server.Client.SendAsync("tools/call",
            new { name = "lurp_impact", arguments = new { symbol = (string?)null } }, timeout);
        Assert.Equal("symbol is required.", McpArgumentGuardTests.AssertToolError(impact));
    }

    [Fact]
    public async Task Serve_Impact_OmitsOutputSchema_AndHopCarriesEndLine()
    {
        CreateProject("ImpactEndLineProj", new Dictionary<string, string>
        {
            ["C.cs"] = """
                namespace N;
                public class C
                {
                    public void Target() { }
                    public void Twice()
                    {
                        Target(
                        );
                    }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var targetId = ResolveSymbolId(snapshot, "global::N.C.Target");
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var impact = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "lurp_impact");
        Assert.False(impact.TryGetProperty("outputSchema", out _));
        Assert.False(impact.TryGetProperty("structuredContent", out _));

        var result = await server.Client.CallToolAsync("lurp_impact",
            new { symbol = targetId, direction = "upstream" }, timeout);
        Assert.False(result.TryGetProperty("structuredContent", out _));
        var text = McpToolText.FromStdioResult(result);
        var facts = McpReplyReader.ReadImpact(text);
        var hop = Assert.Single(facts.Hops);
        Assert.Equal(7, hop.StartLine);
        Assert.Equal(8, hop.EndLine);
        var hopLine = text.Split('\n').Single(line => line.StartsWith("  [0] ", StringComparison.Ordinal));
        Assert.Contains($"{hop.Document}:7-8", hopLine, StringComparison.Ordinal);
    }
}
