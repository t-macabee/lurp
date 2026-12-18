using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Mcp;
using Lurp.Parity.Shared;
using Lurp.Tests.Docs;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lurp.Tests.Mcp;

public sealed class McpQueryTests : IntegrationTestBase
{
    private const string AnchorSource = """
        namespace QueryProj;

        public interface IGo
        {
            void Go();
        }

        public class Anchor : IGo
        {
            public void Go() { }
        }
        """;

    private static string CallerSource()
    {
        var lines = new List<string>
        {
            "namespace QueryProj;",
            "",
            "public class Caller",
            "{",
            "    public void CallDirect(Anchor a)",
            "    {"
        };
        for (var index = 0; index < 80; index++)
            lines.Add($"        var direct{index} = {index};");
        lines.Add("        a.Go();");
        lines.Add("    }");
        lines.Add("");
        lines.Add("    public void CallInterface(IGo g)");
        lines.Add("    {");
        for (var index = 0; index < 80; index++)
            lines.Add($"        var contract{index} = {index};");
        lines.Add("        g.Go();");
        lines.Add("    }");
        lines.Add("}");
        return string.Join('\n', lines);
    }

    private async Task<(string SnapshotId, string AnchorId)> IndexFixtureAsync()
    {
        var snapshotId = await IndexFullAsync("QueryProj", new Dictionary<string, string>
        {
            ["Anchor.cs"] = AnchorSource,
            ["Caller.cs"] = CallerSource()
        });
        var anchorId = ResolveSymbolId(snapshotId, "global::QueryProj.Anchor.Go");
        var contractId = ResolveSymbolId(snapshotId, "global::QueryProj.IGo.Go");
        Assert.Equal(1L, Scalar(
            "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id = @a;",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Scalar(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Scalar(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", contractId)));
        return (snapshotId, anchorId);
    }

    private long Scalar(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private McpServeProcess StartServer() =>
        McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));

    private static async Task<(bool IsError, string? ErrorText, string? Text, JsonElement Payload)> SendQueryAsync(
        McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var response = await client.SendAsync("tools/call",
            new { name = "lurp_query", arguments }, timeout ?? TimeSpan.FromSeconds(60));
        Assert.False(response.TryGetProperty("error", out var protocolError),
            $"lurp_query returned a protocol error: {protocolError}");
        var result = response.GetProperty("result");
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        var text = content.GetProperty("text").GetString()!;
        if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
            return (true, text, null, default);
        var structured = result.GetProperty("structuredContent");
        Assert.Equal(structured.GetRawText(), text);
        return (false, null, text, structured.Clone());
    }

    private static async Task<(JsonElement Payload, string Text)> CallQueryAsync(
        McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var outcome = await SendQueryAsync(client, arguments, timeout);
        Assert.False(outcome.IsError, outcome.ErrorText);
        return (outcome.Payload, outcome.Text!);
    }

    private static async Task<string> CallQueryErrorAsync(McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var outcome = await SendQueryAsync(client, arguments, timeout);
        Assert.True(outcome.IsError, $"Expected a tool error but got: {outcome.Text}");
        return outcome.ErrorText!;
    }

    private static void AssertCoverage(JsonElement payload)
    {
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("anchor").ValueKind);
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("counts").ValueKind);
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("scan").ValueKind);
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("unresolved").ValueKind);
        Assert.Equal(JsonValueKind.Array, payload.GetProperty("unmodeled").ValueKind);
        Assert.True(payload.TryGetProperty("next_cursor", out _));
        Assert.True(payload.TryGetProperty("page_end", out _));
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("counts").GetProperty("relationships").ValueKind);
    }

    [Fact]
    public async Task ToolAnswersLikeCli()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query", timeout);

        var cases = new (string Name, string[] Cli, object Mcp)[]
        {
            ("anchor-only",
                [$"--symbol={anchorId}"],
                new { symbol = anchorId }),
            ("selection",
                [$"--symbol={anchorId}", "--direction=incoming", "--relations=Calls"],
                new { symbol = anchorId, direction = "incoming", relations = new[] { "Calls" } }),
            ("grouped",
                [$"--symbol={anchorId}", "--direction=incoming", "--group-by=project,dispatch_route"],
                new { symbol = anchorId, direction = "incoming", group_by = new[] { "project", "dispatch_route" } }),
            ("evidence",
                [$"--symbol={anchorId}", "--direction=incoming", "--evidence=signature", "--evidence-name-contains=CallDirect"],
                new { symbol = anchorId, direction = "incoming", evidence = "signature", evidence_name_contains = "CallDirect" })
        };

        foreach (var testCase in cases)
        {
            var cliArgs = new List<string> { $"--output-dir={TestDir}", "--output=json", "--quiet" };
            cliArgs.AddRange(testCase.Cli);
            var cliJson = await CliModeRunner.RunAsync("query", [.. cliArgs]);
            using var cliDocument = JsonDocument.Parse(cliJson);
            var (payload, _) = await CallQueryAsync(server.Client, testCase.Mcp, timeout);

            Assert.True(payload.GetProperty("pinned").GetBoolean(), $"{testCase.Name}: pinned must be true");
            Assert.Equal("fresh", payload.GetProperty("freshness").GetProperty("state").GetString());
            Assert.Equal(anchorId, payload.GetProperty("anchor").GetProperty("symbol_id").GetString());

            var mcpNormalized = JsonNode.Parse(payload.GetRawText())!.AsObject();
            var cliNormalized = JsonNode.Parse(cliDocument.RootElement.GetRawText())!.AsObject();
            mcpNormalized.Remove("pinned");
            mcpNormalized.Remove("freshness");
            cliNormalized.Remove("pinned");
            cliNormalized.Remove("freshness");
            Assert.True(JsonNode.DeepEquals(cliNormalized, mcpNormalized),
                $"{testCase.Name} differs between CLI and MCP.\nCLI: {cliNormalized.ToJsonString()}\nMCP: {mcpNormalized.ToJsonString()}");

            switch (testCase.Name)
            {
                case "anchor-only":
                    Assert.Equal(JsonValueKind.Array, payload.GetProperty("facets").ValueKind);
                    Assert.False(payload.GetProperty("facets").GetArrayLength() == 0);
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("rows").ValueKind);
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("counts").ValueKind);
                    break;
                case "selection":
                    Assert.Equal(JsonValueKind.Array, payload.GetProperty("rows").ValueKind);
                    Assert.True(payload.GetProperty("rows").GetArrayLength() > 0);
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("facets").ValueKind);
                    break;
                case "grouped":
                    Assert.Equal(JsonValueKind.Array, payload.GetProperty("groups").ValueKind);
                    Assert.True(payload.GetProperty("groups").GetArrayLength() > 0);
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("rows").ValueKind);
                    break;
                case "evidence":
                    Assert.Equal(1, payload.GetProperty("rows").GetArrayLength());
                    Assert.True(payload.GetProperty("sources").GetArrayLength() > 0);
                    break;
            }
        }

        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task MaxBytesFill()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-max-bytes", timeout);

        object Arguments(int? maxBytes = null) => maxBytes == null
            ? new { symbol = anchorId, direction = "incoming", relations = new[] { "Calls" }, evidence = "member_body", limit = 1 }
            : (object)new { symbol = anchorId, direction = "incoming", relations = new[] { "Calls" }, evidence = "member_body", limit = 1, max_bytes = maxBytes };

        var (fullPayload, fullText) = await CallQueryAsync(server.Client, Arguments(), timeout);
        Assert.Equal(1, fullPayload.GetProperty("rows").GetArrayLength());
        var fullRow = fullPayload.GetProperty("rows")[0];
        Assert.False(fullRow.TryGetProperty("shortened", out var fullShortened) && fullShortened.GetBoolean());
        Assert.Equal(JsonValueKind.String, fullPayload.GetProperty("next_cursor").ValueKind);
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        Assert.True(fullBytes < 40_000, $"Fixture full first row is {fullBytes} bytes, too large for this test.");

        var low = 1;
        var high = fullBytes;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            var attempt = await SendQueryAsync(server.Client, Arguments(middle), timeout);
            if (attempt.IsError)
                low = middle + 1;
            else
                high = middle;
        }

        var minimal = low;
        var minimalOutcome = await SendQueryAsync(server.Client, Arguments(minimal), timeout);
        Assert.False(minimalOutcome.IsError, minimalOutcome.ErrorText);
        var minimalText = minimalOutcome.Text!;
        Assert.Equal(minimal, Encoding.UTF8.GetByteCount(minimalText));
        Assert.Equal(1, minimalOutcome.Payload.GetProperty("rows").GetArrayLength());
        Assert.True(minimalOutcome.Payload.GetProperty("rows")[0].GetProperty("shortened").GetBoolean());
        Assert.Equal("size", minimalOutcome.Payload.GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.String, minimalOutcome.Payload.GetProperty("next_cursor").ValueKind);
        AssertCoverage(minimalOutcome.Payload);

        using var minimalDocument = JsonDocument.Parse(minimalText);
        var minimalElement = minimalDocument.RootElement.Clone();

        var oneError = await CallQueryErrorAsync(server.Client, Arguments(1), timeout);
        var expectedOne = Assert.Throws<McpProtocolException>(() => McpToolResult.Success(minimalElement, 1));
        Assert.Equal(expectedOne.Message, oneError);
        Assert.Contains("1-byte ceiling", oneError, StringComparison.Ordinal);

        var belowError = await CallQueryErrorAsync(server.Client, Arguments(minimal - 1), timeout);
        var expectedBelow = Assert.Throws<McpProtocolException>(() => McpToolResult.Success(minimalElement, minimal - 1));
        Assert.Equal(expectedBelow.Message, belowError);

        var atMinimal = await CallQueryAsync(server.Client, Arguments(minimal), timeout);
        Assert.True(Encoding.UTF8.GetByteCount(atMinimal.Text) <= minimal);
        Assert.True(atMinimal.Payload.GetProperty("rows")[0].GetProperty("shortened").GetBoolean());
        AssertCoverage(atMinimal.Payload);

        var belowFull = await CallQueryAsync(server.Client, Arguments(fullBytes - 1), timeout);
        Assert.True(Encoding.UTF8.GetByteCount(belowFull.Text) <= fullBytes - 1);
        Assert.True(belowFull.Payload.GetProperty("rows")[0].GetProperty("shortened").GetBoolean());
        AssertCoverage(belowFull.Payload);

        var sixteenThousand = await CallQueryAsync(server.Client, Arguments(16_000), timeout);
        Assert.True(Encoding.UTF8.GetByteCount(sixteenThousand.Text) <= 16_000);
        AssertCoverage(sixteenThousand.Payload);

        var aboveMax = await CallQueryErrorAsync(server.Client, Arguments(400_001), timeout);
        Assert.Contains("max_bytes", aboveMax, StringComparison.Ordinal);
        Assert.Contains("400000", aboveMax, StringComparison.Ordinal);

        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task StaleSession()
    {
        var (snapshotId, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-stale", timeout);

        var first = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal("fresh", first.Payload.GetProperty("freshness").GetProperty("state").GetString());

        WriteFile("QueryProj", "Caller.cs", CallerSource() + "\n// edited\n");
        Touch(Path.Combine(TestDir, "src", "QueryProj", "Caller.cs"));
        await Task.Delay(1100);

        var stale = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshotId, stale.Payload.GetProperty("snapshot_id").GetString());
        Assert.True(stale.Payload.GetProperty("pinned").GetBoolean());
        Assert.Equal("stale", stale.Payload.GetProperty("freshness").GetProperty("state").GetString());

        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task PinnedSnapshot()
    {
        var (snapshot1, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-pinned", timeout);

        WriteFile("QueryProj", "Anchor.cs", AnchorSource.Replace("public void Go() { }", "public void Go() { var x = 1; }"));
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        var pinned = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshot1, pinned.Payload.GetProperty("snapshot_id").GetString());
        Assert.True(pinned.Payload.GetProperty("pinned").GetBoolean());

        var explicitPinned = await CallQueryAsync(server.Client, new { symbol = anchorId, snapshot_id = snapshot1 }, timeout);
        Assert.Equal(snapshot1, explicitPinned.Payload.GetProperty("snapshot_id").GetString());

        var latest = await CallQueryAsync(server.Client, new { symbol = anchorId, snapshot_id = "latest" }, timeout);
        Assert.Equal(snapshot1, latest.Payload.GetProperty("snapshot_id").GetString());

        var mismatch = await CallQueryErrorAsync(server.Client, new { symbol = anchorId, snapshot_id = snapshot2 }, timeout);
        Assert.Contains($"session pinned to {snapshot1}", mismatch, StringComparison.Ordinal);

        Assert.Equal(0, server.Close(120_000));

        using var freshServer = StartServer();
        await freshServer.Client.InitializeAsync("mcp-query-non-latest", timeout);
        var nonLatest = await CallQueryErrorAsync(freshServer.Client, new { symbol = anchorId, snapshot_id = snapshot1 }, timeout);
        Assert.Contains($"session pinned to {snapshot2}", nonLatest, StringComparison.Ordinal);
        Assert.Equal(0, freshServer.Close(120_000));
    }
}
