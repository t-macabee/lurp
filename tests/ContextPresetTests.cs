using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class ContextPresetTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private async Task<(string Snapshot, string Anchor, string InterfaceMethod)> IndexAsync()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                namespace Core;
                public interface IService { void Run(); }
                public class Impl : IService { public void Run() { } }
                public static class Callers
                {
                    public static void C01(Impl x) => x.Run();
                    public static void C02(Impl x) => x.Run();
                    public static void C03(Impl x) => x.Run();
                    public static void C04(Impl x) => x.Run();
                    public static void C05(Impl x) => x.Run();
                    public static void C06(Impl x) => x.Run();
                    public static void InterfaceCall(IService x) => x.Run();
                }
                """
        });
        CreateProject("App", new Dictionary<string, string>
        {
            ["Callers.cs"] = """
                using Core;
                namespace App;
                public static class AppCallers
                {
                    public static void A01(Impl x) => x.Run();
                    public static void A02(Impl x) => x.Run();
                    public static void A03(Impl x) => x.Run();
                    public static void A04(Impl x) => x.Run();
                    public static void A05(Impl x) => x.Run();
                    public static void A06(Impl x) => x.Run();
                }
                """
        }, projectReferences: ["Core"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        return (snapshot,
            ResolveSymbolId(snapshot, "global::Core.Impl.Run"),
            ResolveSymbolId(snapshot, "global::Core.IService.Run"));
    }

    private async Task<McpServeProcess> StartAsync()
    {
        var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("context-preset", Timeout);
        return server;
    }

    private static async Task<JsonElement> CallAsync(McpServeProcess server, string tool, object arguments)
    {
        var result = await server.Client.CallToolAsync(tool, arguments, Timeout);
        return result.GetProperty("structuredContent").Clone();
    }

    private static string TextOf(JsonElement result)
    {
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        return content.GetProperty("text").GetString()!;
    }

    private static async Task<JsonElement> RawCallAsync(McpServeProcess server, string tool, object arguments)
    {
        var response = await server.Client.SendAsync("tools/call", new { name = tool, arguments }, Timeout);
        return response.GetProperty("result").Clone();
    }

    private List<string> OracleCallers(string snapshotId, string anchor, string interfaceMethod)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT source_symbol_id FROM (
                SELECT source_symbol_id FROM edges
                WHERE snapshot_id = @s AND target_symbol_id = @anchor AND kind = 'Calls'
                UNION
                SELECT c.source_symbol_id FROM edges c
                JOIN edges m ON m.snapshot_id = c.snapshot_id AND m.source_symbol_id = c.target_symbol_id
                    AND m.target_symbol_id = @anchor AND m.kind = 'MayDispatchTo'
                WHERE c.snapshot_id = @s AND c.kind = 'Calls'
            );
            """;
        command.Parameters.AddWithValue("@s", snapshotId);
        command.Parameters.AddWithValue("@anchor", anchor);
        var result = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result.Order(StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, object?> ArgumentsOf(JsonElement continuation)
    {
        var arguments = continuation.GetProperty("arguments");
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            result[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.Array => property.Value.EnumerateArray().Select(static item => item.GetString()!).ToArray(),
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.GetInt32(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }
        return result;
    }

    private static async Task<List<JsonElement>> WalkQueryAsync(McpServeProcess server, Dictionary<string, object?> arguments)
    {
        var rows = new List<JsonElement>();
        var current = new Dictionary<string, object?>(arguments);
        while (true)
        {
            var payload = await CallAsync(server, "lurp_query", current);
            if (payload.GetProperty("rows").ValueKind == JsonValueKind.Array)
                rows.AddRange(payload.GetProperty("rows").EnumerateArray().Select(static row => row.Clone()));
            var page = payload.GetProperty("page");
            if (page.GetProperty("next_cursor").ValueKind == JsonValueKind.Null)
                return rows;
            current["cursor"] = page.GetProperty("next_cursor").GetString();
        }
    }

    [Fact]
    public async Task SectionsContinueWithQuery()
    {
        var (snapshot, anchor, interfaceMethod) = await IndexAsync();
        var oracle = OracleCallers(snapshot, anchor, interfaceMethod);
        Assert.Equal(13, oracle.Count);

        using var server = await StartAsync();
        var payload = await CallAsync(server, "lurp_context", new { symbol = anchor, content_budget = 12_000 });
        var section = payload.GetProperty("capsule").GetProperty("direct_callers");
        var rows = section.GetProperty("rows").EnumerateArray().Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!).ToList();
        Assert.InRange(rows.Count, 1, oracle.Count - 1);
        Assert.Equal(JsonValueKind.Array, section.GetProperty("continue_with").ValueKind);
        Assert.True(section.GetProperty("continue_with").GetArrayLength() >= 1);
        var continuation = section.GetProperty("continue_with")[0];
        Assert.Equal("lurp_query", continuation.GetProperty("tool").GetString());

        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        var union = rows.Concat(continued.Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!)).ToList();
        Assert.Equal(oracle.Count, union.Count);
        Assert.Equal(oracle, union.Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task SectionsMatchQuery()
    {
        var (snapshot, anchor, _) = await IndexAsync();
        using var server = await StartAsync();
        var payload = await CallAsync(server, "lurp_context", new { symbol = anchor, content_budget = 90_000, max_bytes = 120_000 });
        var capsule = payload.GetProperty("capsule");

        var mappings = new (string Section, string Direction, string[] Relations, string[] Dispatch, string Evidence, string? QueryAnchor)[]
        {
            ("contracts", "outgoing", ["Overrides", "Inherits", "Implements"], ["direct"], "signature", null),
            ("contracts", "incoming", ["MayDispatchTo"], ["direct", "polymorphic"], "signature", null),
            ("direct_callers", "incoming", ["Calls", "Constructs", "MethodGroupRef", "Reads", "Writes"], ["direct", "polymorphic"], "member_body", null),
            ("direct_callees", "outgoing", ["Calls", "Catches", "Constructs", "MethodGroupRef", "Reads", "StaticallyCalls", "Throws", "Writes"], ["direct", "polymorphic"], "signature", null),
            ("registered_implementations", "incoming", ["Handles", "Registers"], ["direct", "polymorphic"], "site_line", null),
            ("surrounding_source", "outgoing", ["Declares"], ["direct"], "signature", "containing")
        };

        var expectedBySection = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var mapping in mappings)
        {
            var arguments = new Dictionary<string, object?>
            {
                ["symbol"] = anchor, ["direction"] = mapping.Direction, ["relations"] = mapping.Relations,
                ["dispatch"] = mapping.Dispatch, ["evidence"] = mapping.Evidence, ["limit"] = 50
            };
            var queryAnchor = mapping.QueryAnchor == "containing"
                ? ResolveSymbolId(snapshot, "global::Core.Impl")
                : anchor;
            arguments["symbol"] = queryAnchor;
            var queryRows = await WalkQueryAsync(server, arguments);
            var queryIds = queryRows.Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!).ToList();
            if (mapping.Section == "surrounding_source")
                queryIds.RemoveAll(id => id == anchor);
            if (!expectedBySection.TryGetValue(mapping.Section, out var list))
                expectedBySection[mapping.Section] = list = [];
            list.AddRange(queryIds);
        }
        foreach (var (sectionName, expectedIds) in expectedBySection)
        {
            var sectionRows = capsule.GetProperty(sectionName).GetProperty("rows").EnumerateArray()
                .Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!).ToList();
            if (sectionName == "surrounding_source")
                sectionRows.RemoveAll(id => id == anchor);
            Assert.Equal(expectedIds.Order(StringComparer.Ordinal).ToList(), sectionRows.Order(StringComparer.Ordinal).ToList());
        }
    }

    [Fact]
    public async Task IntentOrder()
    {
        var (_, anchor, _) = await IndexAsync();
        using var server = await StartAsync();
        var orders = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["inspect"] = ["contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source"],
            ["modify"] = ["contracts", "direct_callers", "registered_implementations", "direct_callees", "surrounding_source"],
            ["diagnose"] = ["direct_callers", "registered_implementations", "contracts", "direct_callees", "surrounding_source"]
        };
        foreach (var (intent, order) in orders)
        {
            var payload = await CallAsync(server, "lurp_context", new { symbol = anchor, intent, content_budget = 12_000 });
            var capsule = payload.GetProperty("capsule");
            var nonEmpty = order.Where(name => capsule.GetProperty(name).GetProperty("total").GetInt32() > 0).ToList();
            var shown = nonEmpty.Where(name => capsule.GetProperty(name).GetProperty("returned").GetInt32() > 0).ToList();
            Assert.Equal(nonEmpty.Take(shown.Count).ToList(), shown);
            Assert.NotEmpty(shown);
            Assert.True(nonEmpty.Any(name =>
                    capsule.GetProperty(name).GetProperty("returned").GetInt32() <
                    capsule.GetProperty(name).GetProperty("total").GetInt32()),
                $"budget did not cut any section in {intent}: {string.Join(",", shown)}");
        }

        var scoped = await CallAsync(server, "lurp_context", new { symbol = anchor, intent = "diagnose", scope = "src/Core/Core.cs", content_budget = 40_000 });
        var scopedRows = scoped.GetProperty("capsule").GetProperty("direct_callers").GetProperty("rows").EnumerateArray().ToList();
        Assert.NotEmpty(scopedRows);
        Assert.All(scopedRows, row => Assert.StartsWith("global::Core.", row.GetProperty("symbol").GetProperty("fqn").GetString()!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HubDefault()
    {
        CreateProject("Hub", new Dictionary<string, string>
        {
            ["Hub.cs"] = BuildHubSource(300)
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Target.Hit");
        using var server = await StartAsync();
        var result = await RawCallAsync(server, "lurp_context", new { symbol = anchor });
        var text = TextOf(result);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 24_000, $"reply is {Encoding.UTF8.GetByteCount(text)} bytes");
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 40_000);
        using var document = JsonDocument.Parse(text);
        var capsule = document.RootElement.GetProperty("capsule");
        foreach (var section in new[] { "contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source" })
        {
            var value = capsule.GetProperty(section);
            foreach (var field in new[] { "total", "returned", "remaining", "rows", "continue_with" })
                Assert.True(value.TryGetProperty(field, out _), $"{section} lacks {field}");
        }
        var callers = capsule.GetProperty("direct_callers");
        Assert.Equal(300, callers.GetProperty("total").GetInt32());
        Assert.True(callers.GetProperty("continue_with").GetArrayLength() >= 1);
    }

    private static string BuildHubSource(int callers)
    {
        var sb = new StringBuilder();
        sb.AppendLine("namespace Hub;");
        sb.AppendLine("public class Target { public void Hit() { } }");
        sb.AppendLine("public static class Callers {");
        for (var i = 0; i < callers; i++)
            sb.AppendLine(CultureInfo.InvariantCulture, $"    public static void C{i:D4}(Target t) => t.Hit();");
        sb.AppendLine("}");
        return sb.ToString();
    }

    [Fact]
    public async Task CapsuleOnlyUnchanged()
    {
        var (snapshot, anchor, _) = await IndexAsync();
        using var server = await StartAsync();
        var payload = await CallAsync(server, "lurp_context", new { symbol = anchor, content_budget = 40_000 });
        var capsule = payload.GetProperty("capsule");
        var topology = capsule.GetProperty("topology");
        Assert.Equal(JsonValueKind.Object, topology.ValueKind);
        long expectedIncoming;
        using (var connection = OpenDbConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT COUNT(DISTINCT source_symbol_id) FROM edges
                WHERE snapshot_id = @s AND target_symbol_id = @anchor AND kind NOT IN ('Declares', 'Contains', 'TestedBy');
                """;
            command.Parameters.AddWithValue("@s", snapshot);
            command.Parameters.AddWithValue("@anchor", anchor);
            expectedIncoming = (long)command.ExecuteScalar()!;
        }
        Assert.Equal(14, topology.GetProperty("current").GetProperty("incoming_symbol_count").GetInt32());
        foreach (var group in capsule.GetProperty("uncertainties").EnumerateArray())
        {
            Assert.True(group.GetProperty("count").GetInt32() >= group.GetProperty("items").GetArrayLength());
        }
        Assert.All(capsule.GetProperty("suggested_verification").EnumerateArray(),
            suggestion => Assert.False(string.IsNullOrWhiteSpace(suggestion.GetProperty("command").GetString())));
        Assert.True(capsule.TryGetProperty("relevant_tests", out _));
        Assert.False(capsule.TryGetProperty("second_degree_context", out _));
    }

    [Fact]
    public async Task Statements()
    {
        CreateProject("StProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace StProj;
                public class Target { public void Hit() { } }
                public static class Callers
                {
                    public static void C1(Target t) => t.Hit();
                    public static void C2(Target t) => t.Hit();
                    public static void C3(Target t) => t.Hit();
                    public static void C4(Target t) => t.Hit();
                    public static void C5(Target t) => t.Hit();
                    public static void C6(Target t) => t.Hit();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::StProj.Target.Hit");
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
        var tool = new ContextTool(session);
        var prewarmed = session.OpenReadStore();
        var connection = WriteObserver.GetStoreConnection(prewarmed);
        using var trace = new StatementTrace(connection);
        trace.Start();
        prewarmed.Dispose();

        session.InvalidateFreshnessCache();
        trace.Clear();
        var json = McpToolText.Of(tool.LurpContext(symbol: anchor, content_budget: 40_000));
        var first = trace.Statements.ToList();
        Assert.NotEmpty(first);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(6, document.RootElement.GetProperty("capsule").GetProperty("direct_callers").GetProperty("total").GetInt32());

        session.InvalidateFreshnessCache();
        trace.Clear();
        _ = McpToolText.Of(tool.LurpContext(symbol: anchor, content_budget: 40_000));
        var second = trace.Statements.ToList();
        Assert.Equal(first.Count, second.Count);
    }
}
