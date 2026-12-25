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

    private static string[] SectionSymbolIds(JsonElement capsule, string name) =>
        capsule.GetProperty(name).GetProperty("rows").EnumerateArray()
            .Select(row => McpReplyReader.CompactId(row.GetProperty("symbol").GetProperty("symbol_id").GetString()!))
            .ToArray();

    private static string[] ItemSymbolIds(JsonElement capsule, string name) =>
        capsule.GetProperty(name).EnumerateArray()
            .Select(item => McpReplyReader.CompactId(item.GetProperty("symbol_id").GetString()!))
            .ToArray();

    [Fact]
    public async Task MethodAnchorDefaultBudget_CliEqualsMcp()
    {
        var snapshot = await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var mcp = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method));
        var cliJson = await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Method}", $"--snapshot={snapshot}", $"--output-dir={TestDir}", "--output=json"]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(cliJson) > 24_000,
            $"CLI JSON is {System.Text.Encoding.UTF8.GetByteCount(cliJson)} bytes, expected over 24000");
        using var cli = JsonDocument.Parse(cliJson);

        var capsule = cli.RootElement;
        Assert.Equal(snapshot, mcp.SnapshotId);
        Assert.Equal(24_000, mcp.Budget);
        Assert.Equal(24_000, capsule.GetProperty("budget").GetInt32());

        var anchor = capsule.GetProperty("anchor");
        Assert.Equal(McpReplyReader.CompactId(anchor.GetProperty("symbol_id").GetString()!), mcp.AnchorSymbolId);
        Assert.Equal(McpReplyReader.StripGlobal(anchor.GetProperty("fully_qualified_name").GetString()!), mcp.AnchorFqn);
        Assert.Equal(anchor.GetProperty("kind").GetString(), mcp.AnchorKind);
        Assert.Equal(anchor.GetProperty("intent").GetString(), mcp.Intent);

        Assert.Equal(SectionSymbolIds(capsule, "direct_callers"), mcp.DirectCallers);
        Assert.Equal(SectionSymbolIds(capsule, "contracts"), mcp.Contracts);
        Assert.Equal(SectionSymbolIds(capsule, "direct_callees"), mcp.DirectCallees);
        Assert.Equal(ItemSymbolIds(capsule, "relevant_tests"), mcp.RelevantTests);
        Assert.Equal(SectionSymbolIds(capsule, "registered_implementations"), mcp.RegisteredImplementations);
        Assert.Equal(ItemSymbolIds(capsule, "affected_public_surfaces"), mcp.AffectedPublicSurfaces);
        var omitted = capsule.GetProperty("omitted_tiers").EnumerateArray()
            .Select(tier => (tier.GetProperty("category").GetString()!, tier.GetProperty("reason").GetString()!))
            .ToArray();
        Assert.Equal(omitted, mcp.OmittedTiers);
    }

    [Fact]
    public async Task TypeAnchorDefault_EnvelopeWithinMaxBytes()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var unclamped = McpReplyReader.ReadContext(tool.LurpContext(symbol: Type, max_bytes: 400_000));
        Assert.Equal(40_000, unclamped.Budget);
        var jsonBytes = System.Text.Encoding.UTF8.GetByteCount(await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Type}", $"--output-dir={TestDir}", "--output=json"]));
        Assert.True(unclamped.EnvelopeBytes < jsonBytes,
            $"compact text is {unclamped.EnvelopeBytes} bytes, CLI JSON is {jsonBytes} bytes");

        var reply = McpReplyReader.ReadContext(tool.LurpContext(symbol: Type));

        Assert.InRange(reply.EnvelopeBytes, 1, 40_000);
        Assert.Equal(40_000, reply.Budget);
    }

    [Fact]
    public async Task BudgetBelowCap_EnvelopeOver_Reruns()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var unclamped = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, max_bytes: 400_000));
        Assert.Equal(24_000, unclamped.Budget);
        var budget = unclamped.EnvelopeBytes - 300;
        Assert.True(budget > 0);

        var reply = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, content_budget: null, max_bytes: budget));

        Assert.InRange(reply.EnvelopeBytes, 1, budget);
        Assert.InRange(reply.Budget, 1, 23_999);
    }

    [Fact]
    public async Task MaxBytesBelowEnvelope_FailsWithMaxBytesError()
    {
        await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var full = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method));
        Assert.True(full.EnvelopeBytes > 200);

        var error = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: Method, max_bytes: 200));

        var match = Regex.Match(error.Message,
            @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the 200-byte ceiling\. Narrow the scope or raise max_bytes\.$");
        Assert.True(match.Success, error.Message);
        var bytes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.True(bytes > 200 && bytes <= full.EnvelopeBytes);
    }
}
