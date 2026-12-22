using System.Text.Json;
using Lurp.Parity.Shared;

namespace Lurp.Tests.Mcp;

public sealed class McpMalformedArgumentsTests : IntegrationTestBase
{
    private const string ArgumentsMessage = "Invalid params: arguments must be a JSON object.";
    private const string ParamsMessage = "Invalid params: params must be a JSON object.";

    [Fact]
    public async Task StringArguments()
    {
        var (replies, stderr) = await ServeAsync(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"lurp_status","arguments":"x"}}""");

        AssertInvalidParams(replies[7], 7, ArgumentsMessage);
        Assert.DoesNotContain("JsonException", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArrayNumberBoolean()
    {
        var (replies, stderr) = await ServeAsync(
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"lurp_status","arguments":[1]}}""",
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"lurp_status","arguments":5}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"lurp_status","arguments":true}}""");

        AssertInvalidParams(replies[8], 8, ArgumentsMessage);
        AssertInvalidParams(replies[9], 9, ArgumentsMessage);
        AssertInvalidParams(replies[10], 10, ArgumentsMessage);
        Assert.DoesNotContain("JsonException", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StringParams()
    {
        var (replies, stderr) = await ServeAsync(
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":"x"}""");

        AssertInvalidParams(replies[11], 11, ParamsMessage);
        Assert.DoesNotContain("JsonException", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NullArgumentsIsAbsent()
    {
        var (replies, _) = await ServeAsync(
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"lurp_status","arguments":null}}""");

        AssertStatusResult(replies[12]);
    }

    [Fact]
    public async Task BadValueStaysToolError()
    {
        var (replies, _) = await ServeAsync(
            """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"lurp_query","arguments":{"limit":"x"}}}""");

        Assert.Contains("limit", McpArgumentGuardTests.AssertToolError(replies[13]), StringComparison.Ordinal);
    }

    private async Task<(Dictionary<int, JsonElement> Replies, string Stderr)> ServeAsync(params string[] requests)
    {
        const int followUpId = 1000;
        IndexedDirFixture.Create(1, stalePin: false, out _, out _, outputDir: TestDir);
        var replies = new Dictionary<int, JsonElement>();
        using var server = McpServeProcess.Start(
            LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"),
            line =>
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("id", out var id))
                    replies.Add(id.GetInt32(), document.RootElement.Clone());
            });
        await server.Client.InitializeAsync("test", TimeSpan.FromSeconds(30));

        foreach (var request in requests)
            await server.Client.SendLineAsync(request);
        await server.Client.SendLineAsync(
            $$$$"""{"jsonrpc":"2.0","id":{{{{followUpId}}}},"method":"tools/call","params":{"name":"lurp_status","arguments":{}}}""");

        Assert.Equal(0, server.Close(30000));
        AssertStatusResult(replies[followUpId]);
        return (replies, server.Stderr);
    }

    private static void AssertInvalidParams(JsonElement reply, int id, string message)
    {
        using var expected = JsonDocument.Parse(
            $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32602,"message":"{{{message}}}"}}""");
        Assert.True(JsonElement.DeepEquals(expected.RootElement, reply), reply.GetRawText());
    }

    private static void AssertStatusResult(JsonElement reply)
    {
        var result = reply.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), reply.GetRawText());
        Assert.True(result.GetProperty("structuredContent").TryGetProperty("snapshot_id", out _), reply.GetRawText());
    }
}
