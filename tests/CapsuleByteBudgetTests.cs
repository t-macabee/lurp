using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Parity.Shared;
using Lurp.Storage;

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

    private static JsonElement Capsule(JsonElement response)
    {
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        return result.GetProperty("structuredContent").GetProperty("capsule").Clone();
    }

    private static int EnvelopeOverhead(JsonElement response)
    {
        var envelope = response.GetProperty("result").GetProperty("structuredContent");
        return Encoding.UTF8.GetByteCount(envelope.GetRawText())
            - Encoding.UTF8.GetByteCount(envelope.GetProperty("capsule").GetRawText());
    }

    [Fact]
    public async Task BudgetIsBytes()
    {
        var (method, _) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-budget", Timeout);

        var full = Capsule(await SendAsync(server, new { symbol = method }));
        Assert.True(Encoding.UTF8.GetByteCount(full.GetRawText()) > 12_000,
            $"fixture full capsule is {Encoding.UTF8.GetByteCount(full.GetRawText())} bytes, expected over 12000");

        var bounded = Capsule(await SendAsync(server, new { symbol = method, content_budget = 6000 }));
        Assert.True(Encoding.UTF8.GetByteCount(bounded.GetRawText()) <= 6000,
            $"capsule compact bytes {Encoding.UTF8.GetByteCount(bounded.GetRawText())} exceed 6000");
    }

    [Fact]
    public async Task Defaults()
    {
        var (method, type) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-defaults", Timeout);

        var methodCapsule = Capsule(await SendAsync(server, new { symbol = method }));
        var typeCapsule = Capsule(await SendAsync(server, new { symbol = type }));
        Assert.Equal(24_000, methodCapsule.GetProperty("budget").GetInt32());
        Assert.Equal(40_000, typeCapsule.GetProperty("budget").GetInt32());
    }

    [Fact]
    public async Task UncutRepliesKeepConfiguredBudget()
    {
        var (_, type) = await IndexFixtureAsync(callers: 4);
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-uncut-budget", Timeout);

        var fileLineDefault = Capsule(await SendAsync(server,
            new { file = "src/BudgetProj/Models.cs", line = 2 }));
        Assert.False(fileLineDefault.GetProperty("truncated").GetBoolean(), fileLineDefault.GetRawText());
        Assert.Equal(40_000, fileLineDefault.GetProperty("budget").GetInt32());
        var fileLineCap = Encoding.UTF8.GetByteCount(fileLineDefault.GetRawText()) + 500;
        Assert.True(fileLineCap < 40_000, $"fixture file+line capsule needs {fileLineCap} bytes, expected under 40000");
        var fileLine = Capsule(await SendAsync(server,
            new { file = "src/BudgetProj/Models.cs", line = 2, max_bytes = fileLineCap }));
        Assert.Equal(fileLineDefault.GetRawText(), fileLine.GetRawText());

        var symbolDefault = Capsule(await SendAsync(server, new { symbol = type, scope = "nonexistent" }));
        var symbolUnderCap = Capsule(await SendAsync(server,
            new { symbol = type, scope = "nonexistent", max_bytes = 35_000 }));
        Assert.False(symbolUnderCap.GetProperty("truncated").GetBoolean());
        Assert.Equal(40_000, symbolUnderCap.GetProperty("budget").GetInt32());
        Assert.Equal(symbolDefault.GetRawText(), symbolUnderCap.GetRawText());
    }

    [Fact]
    public async Task TypeAnchorDefaultBudgetClampsToMaxBytes()
    {
        var (_, type) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-type-clamp", Timeout);

        var response = await SendAsync(server, new { symbol = type, max_bytes = 12_000 });
        var bounded = Capsule(response);
        var expectedBudget = 12_000 - EnvelopeOverhead(response);
        Assert.True(bounded.GetProperty("truncated").GetBoolean(), bounded.GetRawText());
        Assert.Equal(expectedBudget, bounded.GetProperty("budget").GetInt32());
        var bytes = Encoding.UTF8.GetByteCount(bounded.GetRawText());
        Assert.True(bytes <= expectedBudget, $"capsule compact bytes {bytes} exceed {expectedBudget}");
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

        var full = Capsule(await SendAsync(server, new { symbol = method }));
        Assert.Equal(JsonValueKind.Object, full.GetProperty("topology").ValueKind);
        string[] pathCategories = ["incoming_paths", "outgoing_paths"];
        Assert.All(pathCategories, name => Assert.NotEqual(0, full.GetProperty(name).GetArrayLength()));

        var topologyCuts = 0;
        for (var budget = 6_000; budget > 0; budget -= 50)
        {
            var response = await SendAsync(server, new { symbol = method, content_budget = budget });
            if (response.GetProperty("result").TryGetProperty("isError", out var isError) && isError.GetBoolean())
            {
                Assert.Contains("mandatory capsule metadata", ToolError(response), StringComparison.Ordinal);
                break;
            }

            var capsule = Capsule(response);
            var omitted = capsule.GetProperty("omitted_tiers").EnumerateArray().ToDictionary(
                static entry => entry.GetProperty("category").GetString()!,
                static entry => entry.GetProperty("reason").GetString()!, StringComparer.Ordinal);
            var unrecorded = capsule.GetProperty("truncated_categories").EnumerateArray()
                .Select(static entry => entry.GetString()!)
                .Where(category => !omitted.ContainsKey(category))
                .Concat(pathCategories.Where(name =>
                    capsule.GetProperty(name).GetArrayLength() == 0 && !omitted.ContainsKey(name)))
                .Distinct(StringComparer.Ordinal).ToList();
            Assert.True(unrecorded.Count == 0,
                $"budget {budget}: cuts without an omitted_tiers record: {string.Join(", ", unrecorded)}");
            if (capsule.GetProperty("topology").ValueKind != JsonValueKind.Null)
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
    }

    [Fact]
    public async Task DigitCrossingBudgetStaysWithinCap()
    {
        var method = await IndexLargeAnchorAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-digit-crossing", Timeout);

        var response = await SendAsync(server, new { symbol = method, content_budget = 10_000, max_bytes = 10_000 });
        var capsule = Capsule(response);
        Assert.Equal(10_000 - EnvelopeOverhead(response), capsule.GetProperty("budget").GetInt32());
        var envelope = response.GetProperty("result").GetProperty("structuredContent");
        var bytes = Encoding.UTF8.GetByteCount(envelope.GetRawText());
        Assert.True(bytes <= 10_000, $"envelope compact bytes {bytes} exceed 10000");
    }

    [Fact]
    public async Task NonAscii()
    {
        var (method, _) = await IndexNonAsciiAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("byte-non-ascii", Timeout);

        var bounded = Capsule(await SendAsync(server, new { symbol = method, content_budget = 4000 }));
        var bytes = Encoding.UTF8.GetByteCount(bounded.GetRawText());
        Assert.True(bytes <= 4000, $"capsule compact bytes {bytes} exceed 4000");
        Assert.True(bounded.GetProperty("anchor").GetProperty("source").GetString()!.Length < 4000);
    }
}
