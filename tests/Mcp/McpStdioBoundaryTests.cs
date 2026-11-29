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
    public async Task Serve_Status_ReportsThePayloadObjectAndKeepsItsJsonText()
    {
        SeedSnapshot();
        var args = new[] { "--mode=serve", $"--output-dir={TestDir}" };
        using var server = McpServeProcess.Start(LurpTool.Argv(args));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var status = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "lurp_status");
        var result = await server.Client.CallToolAsync("lurp_status", null, timeout);
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        var text = content.GetProperty("text").GetString()!;
        using var payload = JsonDocument.Parse(text);

        var schema = status.GetProperty("outputSchema");
        var structured = result.GetProperty("structuredContent");
        Assert.True(schema.GetProperty("properties").TryGetProperty("snapshot_id", out _)
            && structured.TryGetProperty("snapshot_id", out _),
            $"Expected snapshot_id in both schema and structured content. Schema: {schema}. Structured content: {structured}");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("text", content.GetProperty("type").GetString());
        Assert.True(JsonElement.DeepEquals(payload.RootElement, structured));
        Assert.Equal(JsonSerializer.Serialize(structured, LurpJsonOptions.Indented), text);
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
        Assert.Equal(16, names.Count);
        Assert.DoesNotContain("lurp_index", names);
        Assert.DoesNotContain("lurp_retract_annotation", names);
    }

    [Fact]
    public async Task Serve_WithWriteTools_ExposesIndexAndRetract()
    {
        SeedSnapshot();

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--output-dir={Path.GetDirectoryName(DbPath)!}"));
        await server.Client.InitializeAsync("test", TimeSpan.FromSeconds(30));

        var list = await server.Client.SendAsync("tools/list", null, TimeSpan.FromSeconds(60));
        var names = list.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(18, names.Count);
        Assert.Contains("lurp_index", names);
        Assert.Contains("lurp_retract_annotation", names);

        var retract = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "lurp_retract_annotation");
        var required = Assert.Single(retract.GetProperty("inputSchema").GetProperty("required").EnumerateArray());
        Assert.Equal("annotation_id", required.GetString());
        var omitted = await server.Client.SendAsync("tools/call",
            new { name = "lurp_retract_annotation", arguments = new { } }, TimeSpan.FromSeconds(30));
        Assert.Equal("annotation_id is required.", McpArgumentGuardTests.AssertToolError(omitted));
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
            ["lurp_get_source"] = ["document"],
            ["lurp_outline"] = ["document"],
            ["lurp_navigate"] = ["file", "line"],
            ["lurp_find_symbol"] = ["symbol"],
            ["lurp_get_symbol"] = ["symbol"],
            ["lurp_impact"] = ["symbol"],
            ["lurp_search"] = ["query"],
            ["lurp_grep"] = ["query"],
            ["lurp_diff"] = ["from_snapshot", "to_snapshot"],
            ["lurp_retract_annotation"] = ["annotation_id"]
        };

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var tools = list.GetProperty("result").GetProperty("tools");
        Assert.Equal(18, tools.GetArrayLength());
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
                Assert.Equal(parameter is "line" or "annotation_id" ? "integer" : "string",
                    property.GetProperty("type").GetString());
                Assert.False(property.TryGetProperty("default", out _));
            }
        }
        Assert.Empty(expected);

        var grep = await server.Client.SendAsync("tools/call", new { name = "lurp_grep", arguments = new { } }, timeout);
        Assert.Equal("query is required.", McpArgumentGuardTests.AssertToolError(grep));
        var source = await server.Client.SendAsync("tools/call",
            new { name = "lurp_get_source", arguments = new { document = (string?)null } }, timeout);
        Assert.Equal("document is required.", McpArgumentGuardTests.AssertToolError(source));
    }

    [Fact]
    public async Task Serve_ImpactOutputSchema_DeclaresHopEndLine()
    {
        SeedSnapshot();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var impact = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "lurp_impact");
        var symbols = impact.GetProperty("outputSchema").GetProperty("properties").GetProperty("symbols");
        var path = symbols.GetProperty("items").GetProperty("properties").GetProperty("witness_path");
        var hops = path.GetProperty("properties").GetProperty("hops");
        var endLine = hops.GetProperty("items").GetProperty("properties").GetProperty("source_end_line");

        Assert.Equal(["integer", "null"], endLine.GetProperty("type").EnumerateArray().Select(type => type.GetString()));
    }
}
