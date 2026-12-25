using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Tests.Mcp;

namespace Lurp.Tests;

public sealed class CapsuleByteBudgetTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static string BuildLargeSource(int callers)
    {
        var sb = new StringBuilder();
        sb.AppendLine("namespace BudgetProj;");
        sb.AppendLine("public class Target");
        sb.AppendLine("{");
        sb.AppendLine("    public void Hit() { }");
        sb.AppendLine("}");
        for (var i = 0; i < callers; i++)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"public class Caller{i}");
            sb.AppendLine("{");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    public void Run()");
            sb.AppendLine("    {");
            sb.AppendLine(CultureInfo.InvariantCulture, $"        var text = \"{new string('x', 700)}\";");
            sb.AppendLine("        new Target().Hit();");
            sb.AppendLine("    }");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private async Task<(string Method, string Type)> IndexFixtureAsync(int callers = 12)
    {
        CreateProject("BudgetProj", new Dictionary<string, string> { ["Models.cs"] = BuildLargeSource(callers) });
        var snapshot = await RunFullIndexAsync(DbPath);
        return (ResolveSymbolId(snapshot, "global::BudgetProj.Target.Hit"), ResolveSymbolId(snapshot, "global::BudgetProj.Target"));
    }

    private async Task<(string Method, string Type)> IndexNonAsciiAsync()
    {
        var source = "namespace BudgetProj;\npublic class Target\n{\n    public void Hit()\n    {\n        var text = \""
            + string.Concat(Enumerable.Repeat("é", 4000)) + "\";\n    }\n}\n";
        CreateProject("BudgetProj", new Dictionary<string, string> { ["Models.cs"] = source });
        var snapshot = await RunFullIndexAsync(DbPath);
        return (ResolveSymbolId(snapshot, "global::BudgetProj.Target.Hit"), ResolveSymbolId(snapshot, "global::BudgetProj.Target"));
    }

    private async Task<string> IndexLargeAnchorAsync()
    {
        var source = "namespace BudgetProj;\npublic class Target\n{\n    public void Hit()\n    {\n        var text = \""
            + new string('x', 20_000) + "\";\n    }\n}\n";
        CreateProject("BudgetProj", new Dictionary<string, string> { ["Models.cs"] = source });
        var snapshot = await RunFullIndexAsync(DbPath);
        return ResolveSymbolId(snapshot, "global::BudgetProj.Target.Hit");
    }

    private static async Task<JsonElement> SendAsync(McpServeProcess server, object arguments) =>
        (await server.Client.SendAsync("tools/call", new { name = "lurp_context", arguments }, Timeout)).Clone();

    private static string ToolError(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            return error.GetProperty("message").GetString()!;
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean(), response.GetRawText());
        return Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
    }

    private static bool IsSuccess(JsonElement response)
    {
        if (response.TryGetProperty("error", out _))
            return false;
        var result = response.GetProperty("result");
        return !(result.TryGetProperty("isError", out var isError) && isError.GetBoolean());
    }

    private static string CapsuleText(JsonElement response)
    {
        Assert.True(IsSuccess(response), response.GetRawText());
        return McpToolText.FromStdioResult(response.GetProperty("result"));
    }

    private static McpReplyReader.ContextFacts Capsule(JsonElement response) => McpReplyReader.ReadContext(CapsuleText(response));

    [Fact]
    public async Task BudgetIsBytes()
    {
        var (method, _) = await IndexFixtureAsync(callers: 25);
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-budget", Timeout);

        var full = Capsule(await SendAsync(server, new { symbol = method, sections = "all", max_bytes = 40_000 }));
        Assert.True(full.EnvelopeBytes > 6_000,
            $"fixture full capsule is {full.EnvelopeBytes} bytes, expected over 6000");

        var bounded = Capsule(await SendAsync(server, new { symbol = method, sections = "all", content_budget = 6000 }));
        Assert.True(bounded.EnvelopeBytes <= 6000,
            $"capsule compact bytes {bounded.EnvelopeBytes} exceed 6000");
    }

    [Fact]
    public async Task Defaults()
    {
        var (method, type) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-defaults", Timeout);

        var methodBriefing = Capsule(await SendAsync(server, new { symbol = method }));
        var typeBriefing = Capsule(await SendAsync(server, new { symbol = type }));
        var methodAll = Capsule(await SendAsync(server, new { symbol = method, sections = "all" }));
        var typeAll = Capsule(await SendAsync(server, new { symbol = type, sections = "all" }));
        Assert.Equal(8_000, methodBriefing.Budget);
        Assert.Equal(8_000, typeBriefing.Budget);
        Assert.Equal(16_000, methodAll.Budget);
        Assert.Equal(16_000, typeAll.Budget);
    }

    [Fact]
    public async Task UncutRepliesKeepConfiguredBudget()
    {
        var (_, type) = await IndexFixtureAsync(callers: 4);
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-uncut-budget", Timeout);

        var fileLineDefaultResponse = await SendAsync(server,
            new { file = "src/BudgetProj/Models.cs", line = 2 });
        var fileLineDefaultText = CapsuleText(fileLineDefaultResponse);
        var fileLineDefault = McpReplyReader.ReadContext(fileLineDefaultText);
        Assert.False(fileLineDefault.Truncated, fileLineDefaultResponse.GetRawText());
        Assert.Equal(8_000, fileLineDefault.Budget);
        var fileLineCap = fileLineDefault.EnvelopeBytes + 500;
        Assert.True(fileLineCap < 8_000, $"fixture file+line capsule needs {fileLineCap} bytes, expected under 8000");
        var fileLineText = CapsuleText(await SendAsync(server,
            new { file = "src/BudgetProj/Models.cs", line = 2, max_bytes = fileLineCap }));
        Assert.Equal(fileLineDefaultText, fileLineText);

        var symbolDefaultText = CapsuleText(await SendAsync(server,
            new { symbol = type, scope = "nonexistent", sections = "all" }));
        var symbolDefault = McpReplyReader.ReadContext(symbolDefaultText);
        Assert.False(symbolDefault.Truncated);
        Assert.Equal(16_000, symbolDefault.Budget);
        var symbolUnderCapText = CapsuleText(await SendAsync(server,
            new { symbol = type, scope = "nonexistent", sections = "all", max_bytes = 12_000 }));
        var symbolUnderCap = McpReplyReader.ReadContext(symbolUnderCapText);
        Assert.False(symbolUnderCap.Truncated);
        Assert.Equal(16_000, symbolUnderCap.Budget);
        Assert.Equal(symbolDefaultText, symbolUnderCapText);
    }

    [Fact]
    public async Task TypeAnchorDefaultBudgetClampsToMaxBytes()
    {
        var (_, type) = await IndexFixtureAsync(callers: 20);
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-type-clamp", Timeout);

        var full = Capsule(await SendAsync(server, new { symbol = type, sections = "all" }));
        var cap = full.EnvelopeBytes - 200;
        Assert.True(cap > 1_000);
        var response = await SendAsync(server, new { symbol = type, sections = "all", max_bytes = cap });
        var bounded = Capsule(response);
        Assert.True(bounded.Truncated, response.GetRawText());
        Assert.InRange(bounded.Budget, 1, 16_000);
        Assert.True(bounded.EnvelopeBytes <= cap, $"capsule compact bytes {bounded.EnvelopeBytes} exceed {cap}");
    }

    [Fact]
    public async Task TooSmall()
    {
        var (method, _) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-too-small", Timeout);

        var message = ToolError(await SendAsync(server, new { symbol = method, content_budget = 1 }));
        Assert.Contains("content_budget", message, StringComparison.Ordinal);
        Assert.Contains("UTF-8 bytes", message, StringComparison.Ordinal);
        Assert.Contains("1-byte", message, StringComparison.Ordinal);
        Assert.Matches(@"\d+ UTF-8 bytes", message);
    }

    [Fact]
    public async Task TightBudgetNeverDropsOmittedTiers()
    {
        CreateProject("BudgetProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace BudgetProj;
                public class Target
                {
                    public void Hit()
                    {
                        Helper.First();
                        Helper.Second();
                    }
                }
                public static class Helper
                {
                    public static void First() => Leaf.End();
                    public static void Second() => Leaf.End();
                }
                public static class Leaf { public static void End() { } }
                public class Middle { public void Run() => new Target().Hit(); }
                public class Outer { public void Start() => new Middle().Run(); }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var method = ResolveSymbolId(snapshot, "global::BudgetProj.Target.Hit");
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-omitted-tiers", Timeout);

        var full = Capsule(await SendAsync(server, new { symbol = method, sections = "all" }));
        Assert.NotNull(full.Topology);
        Assert.NotEmpty(full.IncomingPaths);
        Assert.NotEmpty(full.OutgoingPaths);

        var topologyCuts = 0;
        for (var budget = 2_000; budget > 0; budget -= 50)
        {
            var response = await SendAsync(server, new { symbol = method, sections = "all", content_budget = budget });
            if (!IsSuccess(response))
            {
                Assert.Contains("mandatory capsule metadata", ToolError(response), StringComparison.Ordinal);
                break;
            }

            var capsule = Capsule(response);
            var omitted = capsule.OmittedTiers.ToDictionary(static entry => entry.Category, static entry => entry.Reason, StringComparer.Ordinal);
            if (capsule.IncomingPaths.Length == 0)
                Assert.True(omitted.GetValueOrDefault("incoming_paths") == "budget_exhausted", $"budget {budget}: empty incoming_paths without a budget_exhausted record");
            if (capsule.OutgoingPaths.Length == 0)
                Assert.True(omitted.GetValueOrDefault("outgoing_paths") == "budget_exhausted", $"budget {budget}: empty outgoing_paths without a budget_exhausted record");
            if (capsule.Topology is not null)
                continue;
            topologyCuts++;
            Assert.True(omitted.GetValueOrDefault("topology") == "budget_exhausted",
                $"budget {budget}: topology is null without a budget_exhausted record");
        }
        Assert.NotEqual(0, topologyCuts);
    }

    [Fact]
    public async Task AboveMaxBytes()
    {
        var (method, _) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-above-max", Timeout);

        var message = ToolError(await SendAsync(server, new { symbol = method, content_budget = 50_000, max_bytes = 40_000 }));
        Assert.Contains("content_budget", message, StringComparison.Ordinal);
        Assert.Contains("max_bytes", message, StringComparison.Ordinal);
        Assert.Contains("50000", message, StringComparison.Ordinal);
        Assert.Contains("40000", message, StringComparison.Ordinal);

        var defaultCapMessage = ToolError(await SendAsync(server, new { symbol = method, content_budget = 20_000 }));
        Assert.Contains("20000", defaultCapMessage, StringComparison.Ordinal);
        Assert.Contains("16000", defaultCapMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DigitCrossingBudgetStaysWithinCap()
    {
        var method = await IndexLargeAnchorAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-digit-crossing", Timeout);

        var response = await SendAsync(server, new { symbol = method, content_budget = 10_000, max_bytes = 10_000 });
        var capsule = Capsule(response);
        Assert.True(capsule.Budget <= 10_000);
        Assert.True(capsule.EnvelopeBytes <= 10_000, $"envelope compact bytes {capsule.EnvelopeBytes} exceed 10000");
    }

    [Fact]
    public async Task NonAscii()
    {
        var (method, _) = await IndexNonAsciiAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-non-ascii", Timeout);

        var bounded = Capsule(await SendAsync(server, new { symbol = method, content_budget = 4000 }));
        Assert.True(bounded.EnvelopeBytes <= 4000, $"capsule compact bytes {bounded.EnvelopeBytes} exceed 4000");
        Assert.True((bounded.AnchorSource?.Length ?? 0) < 4000);
    }
}
