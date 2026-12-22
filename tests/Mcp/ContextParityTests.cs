using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class ContextParityTests : IntegrationTestBase
{
    private const string Method = "M:Hub.Target.Hit";
    private const string Type = "T:Hub.Target";

    private Task<string> IndexHubAsync(int anchorTextLength = 0)
    {
        var source = new StringBuilder();
        source.AppendLine("namespace Hub;");
        source.AppendLine("public class Target");
        source.AppendLine("{");
        source.AppendLine(CultureInfo.InvariantCulture, $"    public void Hit() {{ var text = \"{new string('x', anchorTextLength)}\"; }}");
        source.AppendLine("}");
        source.AppendLine("public static class Callers");
        source.AppendLine("{");
        for (var i = 0; i < 300; i++)
            source.AppendLine(CultureInfo.InvariantCulture, $"    public static void C{i:D4}(Target target) => target.Hit();");
        source.AppendLine("}");
        return IndexFullAsync("Hub", new Dictionary<string, string> { ["Hub.cs"] = source.ToString() });
    }

    private McpSessionContext CreateSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"],
            timeProvider: new FrozenTimeProvider());

    private static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    private static (int Envelope, int Capsule, int Budget) Sizes(string reply)
    {
        using var document = JsonDocument.Parse(reply);
        var capsule = document.RootElement.GetProperty("capsule");
        return (Bytes(reply), Bytes(capsule.GetRawText()), capsule.GetProperty("budget").GetInt32());
    }

    [Fact]
    public async Task MethodAnchorDefaultBudget_CliEqualsMcp()
    {
        var snapshot = await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var full = Sizes(McpToolText.Of(tool.LurpContext(symbol: Method, content_budget: 400_000, max_bytes: 400_000)));
        Assert.True(full.Capsule > 24_000, $"fixture full capsule is {full.Capsule} bytes, expected over 24000");

        using var mcp = JsonDocument.Parse(McpToolText.Of(tool.LurpContext(symbol: Method)));
        using var cli = JsonDocument.Parse(await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Method}", $"--snapshot={snapshot}", $"--output-dir={TestDir}", "--output=json"]));

        Assert.Equal(JsonSerializer.Serialize(cli.RootElement), JsonSerializer.Serialize(mcp.RootElement.GetProperty("capsule")));
        Assert.Equal(24_000, cli.RootElement.GetProperty("budget").GetInt32());
    }

    [Fact]
    public async Task TypeAnchorDefault_EnvelopeWithinMaxBytes()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var unclamped = Sizes(McpToolText.Of(tool.LurpContext(symbol: Type, max_bytes: 400_000)));
        Assert.Equal(40_000, unclamped.Budget);
        Assert.True(unclamped.Envelope > 40_000, $"fixture envelope is {unclamped.Envelope} bytes, expected over 40000");

        var reply = Sizes(McpToolText.Of(tool.LurpContext(symbol: Type)));

        Assert.InRange(reply.Envelope, 1, 40_000);
        Assert.Equal(40_000 - (reply.Envelope - reply.Capsule), reply.Budget);
        Assert.InRange(reply.Capsule, 1, reply.Budget);
    }

    [Fact]
    public async Task BudgetBelowCap_EnvelopeOver_Reruns()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var unclamped = Sizes(McpToolText.Of(tool.LurpContext(symbol: Method, content_budget: 30_000, max_bytes: 400_000)));
        Assert.Equal(30_000, unclamped.Budget);
        Assert.True(unclamped.Envelope > 30_200, $"fixture envelope is {unclamped.Envelope} bytes, expected over 30200");

        var reply = Sizes(McpToolText.Of(tool.LurpContext(symbol: Method, content_budget: 30_000, max_bytes: 30_200)));

        Assert.InRange(reply.Envelope, 1, 30_200);
        Assert.Equal(30_200 - (reply.Envelope - reply.Capsule), reply.Budget);
        Assert.InRange(reply.Budget, 1, 29_999);
        Assert.InRange(reply.Capsule, 1, reply.Budget);
    }

    [Fact]
    public async Task MaxBytesBelowEnvelope_FailsWithMaxBytesError()
    {
        await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var full = Sizes(McpToolText.Of(tool.LurpContext(symbol: Method)));
        Assert.True(full.Envelope - full.Capsule > 200,
            $"envelope overhead is {full.Envelope - full.Capsule} bytes, expected over 200");

        var error = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: Method, max_bytes: 200));

        var match = Regex.Match(error.Message,
            @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the 200-byte ceiling\. Narrow the scope or raise max_bytes\.$");
        Assert.True(match.Success, error.Message);
        Assert.Equal(full.Envelope, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
    }
}
