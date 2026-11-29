using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Parity.Shared;

namespace Lurp.Tests.Mcp;

public sealed class McpArgumentGuardTests : IntegrationTestBase
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{"query":{"type":"string"},"limit":{"type":"integer"}}}
        """).RootElement;

    [Fact]
    public void UnknownArgument_IsReported()
    {
        Assert.Equal("bogus", McpArgumentGuard.FindUnknownArgument(Schema, ["query", "bogus"]));
    }

    [Fact]
    public void DeclaredArguments_AreAccepted()
    {
        Assert.Null(McpArgumentGuard.FindUnknownArgument(Schema, ["query", "limit"]));
    }

    [Fact]
    public void NoArguments_AreAccepted()
    {
        Assert.Null(McpArgumentGuard.FindUnknownArgument(Schema, []));
    }

    [Fact]
    public async Task Serve_ToolErrors_ReturnIsErrorResult_AndUnknownToolStaysProtocolError()
    {
        IndexedDirFixture.Create(1, stalePin: false, out _, out var snapshotId, outputDir: TestDir);

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        Task<JsonElement> Call(string name, object arguments) =>
            server.Client.SendAsync("tools/call", new { name, arguments }, timeout);

        var bad = await Call("lurp_search", new { query = "Foo", bogus = 1 });
        Assert.Contains("unknown parameter 'bogus' for lurp_search.", AssertToolError(bad));

        var badLimit = await Call("lurp_search", new { query = "Foo", limit = 0 });
        Assert.Equal("limit must be a positive integer.", AssertToolError(badLimit));

        var badAnnotation = await Call("lurp_retract_annotation", new { annotation_id = long.MinValue });
        Assert.Equal("annotation_id must be a positive integer.", AssertToolError(badAnnotation));

        var missing = await Call("lurp_find_symbol", new { symbol = "Nope.Nope" });
        Assert.Equal($"Symbol 'Nope.Nope' not found in snapshot '{snapshotId}'. {HandlerBootstrap.AcceptedSymbolFormsText}",
            AssertToolError(missing));

        var unknown = await Call("lurp_does_not_exist", new { });
        Assert.True(unknown.TryGetProperty("error", out _));
        Assert.False(unknown.TryGetProperty("result", out _));

        var good = await server.Client.CallToolAsync("lurp_search", new { query = "Foo", limit = (int?)null });
        Assert.NotEmpty(good.GetProperty("content").EnumerateArray());
    }

    [Theory]
    [InlineData("lurp_refresh", """{"ack":false}""", "ack", "a string")]
    [InlineData("lurp_grep", """{"limit":"abc"}""", "limit", "an integer")]
    [InlineData("lurp_impact", """{"max_depth":true}""", "max_depth", "an integer")]
    [InlineData("lurp_grep", """{"limit":1.5}""", "limit", "an integer")]
    [InlineData("lurp_grep", """{"limit":1.0}""", "limit", "an integer")]
    [InlineData("lurp_grep", """{"limit":2147483648}""", "limit", "an integer")]
    [InlineData("lurp_retract_annotation", """{"annotation_id":9223372036854775808}""", "annotation_id", "an integer")]
    [InlineData("lurp_grep", """{"ignore_case":1}""", "ignore_case", "a boolean")]
    [InlineData("lurp_diagnostics", """{"include_generated":null}""", "include_generated", "a boolean")]
    [InlineData("lurp_status", """{"documents":"a.cs"}""", "documents", "an array")]
    [InlineData("lurp_status", """{"documents":["a.cs",1]}""", "documents[1]", "a string")]
    [InlineData("lurp_impact", """{"symbol":"Demo.Foo.Bar","kinds":[null]}""", "kinds[0]", "a string")]
    [InlineData("lurp_impact", """{"symbol":"Demo.Foo.Bar","provenance":[null]}""", "provenance[0]", "a string")]
    [InlineData("lurp_status", """{"projects":[null],"sections":"manifest"}""", "projects[0]", "a string")]
    [InlineData("lurp_context", """{"symbol":"Demo.Foo.Bar","affected_project":[null]}""", "affected_project[0]", "a string")]
    public async Task Serve_WrongArgumentType_ReturnsNamedError(string tool, string json, string parameter, string expectedType)
    {
        IndexedDirFixture.Create(1, stalePin: false, out _, out _, outputDir: TestDir);

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);

        using var arguments = JsonDocument.Parse(json);
        var response = await server.Client.SendAsync("tools/call", new { name = tool, arguments = arguments.RootElement }, timeout);

        Assert.Equal($"parameter '{parameter}' for {tool} must be {expectedType}.", AssertToolError(response));
        Assert.Equal(0, server.Close(5000));
        Assert.DoesNotContain("JsonException", server.Stderr, StringComparison.Ordinal);
    }

    internal static string AssertToolError(JsonElement response)
    {
        Assert.False(response.TryGetProperty("error", out _), $"Expected a tool result: {response}");
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        return content.GetProperty("text").GetString()!;
    }
}
