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
            .Select(row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!)
            .ToArray();

    private static string[] ItemSymbolIds(JsonElement capsule, string name) =>
        capsule.GetProperty(name).EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!)
            .ToArray();

    [Fact]
    public async Task MethodAnchorDefaultBudget_CliEqualsMcp()
    {
        var snapshot = await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var full = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, content_budget: 400_000, max_bytes: 400_000));
        Assert.True(full.CapsuleBytes > 24_000, $"fixture full capsule is {full.CapsuleBytes} bytes, expected over 24000");

        var mcp = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method));
        using var cli = JsonDocument.Parse(await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Method}", $"--snapshot={snapshot}", $"--output-dir={TestDir}", "--output=json"]));

        var capsule = cli.RootElement;
        Assert.Equal(snapshot, mcp.SnapshotId);
        Assert.Equal(24_000, mcp.Budget);
        Assert.Equal(24_000, capsule.GetProperty("budget").GetInt32());

        var anchor = capsule.GetProperty("anchor");
        Assert.Equal(anchor.GetProperty("symbol_id").GetString(), mcp.AnchorSymbolId);
        Assert.Equal(anchor.GetProperty("fully_qualified_name").GetString(), mcp.AnchorFqn);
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
        Assert.True(unclamped.EnvelopeBytes > 40_000, $"fixture envelope is {unclamped.EnvelopeBytes} bytes, expected over 40000");

        var reply = McpReplyReader.ReadContext(tool.LurpContext(symbol: Type));

        Assert.InRange(reply.EnvelopeBytes, 1, 40_000);
        Assert.Equal(40_000 - (reply.EnvelopeBytes - reply.CapsuleBytes), reply.Budget);
        Assert.InRange(reply.CapsuleBytes, 1, reply.Budget);
    }

    [Fact]
    public async Task BudgetBelowCap_EnvelopeOver_Reruns()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var unclamped = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, content_budget: 30_000, max_bytes: 400_000));
        Assert.Equal(30_000, unclamped.Budget);
        Assert.True(unclamped.EnvelopeBytes > 30_200, $"fixture envelope is {unclamped.EnvelopeBytes} bytes, expected over 30200");

        var reply = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, content_budget: 30_000, max_bytes: 30_200));

        Assert.InRange(reply.EnvelopeBytes, 1, 30_200);
        Assert.Equal(30_200 - (reply.EnvelopeBytes - reply.CapsuleBytes), reply.Budget);
        Assert.InRange(reply.Budget, 1, 29_999);
        Assert.InRange(reply.CapsuleBytes, 1, reply.Budget);
    }

    [Fact]
    public async Task MaxBytesBelowEnvelope_FailsWithMaxBytesError()
    {
        await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var full = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method));
        Assert.True(full.EnvelopeBytes - full.CapsuleBytes > 200,
            $"envelope overhead is {full.EnvelopeBytes - full.CapsuleBytes} bytes, expected over 200");

        var error = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: Method, max_bytes: 200));

        var match = Regex.Match(error.Message,
            @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the 200-byte ceiling\. Narrow the scope or raise max_bytes\.$");
        Assert.True(match.Success, error.Message);
        Assert.Equal(full.EnvelopeBytes, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
    }
}
