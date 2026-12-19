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

    private void SeedBridgeEdges(string snapshotId, params (string Source, string Target, string Kind)[] edges)
    {
        using var store = OpenStore(DbPath);
        var records = new List<EdgeRecord>();
        for (var index = 0; index < edges.Length; index++)
        {
            records.Add(new EdgeRecord
            {
                SourceSymbolId = edges[index].Source,
                TargetSymbolId = edges[index].Target,
                Kind = edges[index].Kind,
                Provenance = edges[index].Kind is "Handles" or "RoutesTo" ? "framework_derived" : "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/Core/Core.cs",
                SourceStartLine = index + 1,
                SourceStartColumn = 1,
                SourceEndLine = index + 1,
                SourceEndColumn = 5
            });
        }
        store.SaveEdges(snapshotId, records);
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
    public async Task DirectCallersKeepFrameworkKindsBridgeOnly()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                namespace Core;
                public class Sender { public void Send() { } }
                public class Request { }
                public class Handler { public void Handle() { } }
                public class Client { public void Call() { } }
                public class Route { }
                public class Endpoint { public void Run() { } }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var sender = ResolveSymbolId(snapshot, "global::Core.Sender.Send");
        var request = ResolveSymbolId(snapshot, "global::Core.Request");
        var handler = ResolveSymbolId(snapshot, "global::Core.Handler.Handle");
        var client = ResolveSymbolId(snapshot, "global::Core.Client.Call");
        var route = ResolveSymbolId(snapshot, "global::Core.Route");
        var endpoint = ResolveSymbolId(snapshot, "global::Core.Endpoint.Run");
        SeedBridgeEdges(snapshot,
            (sender, request, "Calls"),
            (request, handler, "Handles"),
            (client, route, "Calls"),
            (route, endpoint, "RoutesTo"));

        using var server = await StartAsync();
        var handlerCapsule = (await CallAsync(server, "lurp_context",
            new { symbol = handler, content_budget = 90_000, max_bytes = 120_000 })).GetProperty("capsule");
        var handlerCallers = handlerCapsule.GetProperty("direct_callers").GetProperty("rows").EnumerateArray().ToList();
        Assert.DoesNotContain(handlerCallers, row => row.GetProperty("relation").GetString() is "Handles" or "RoutesTo");
        var bridgedHandle = Assert.Single(handlerCallers);
        Assert.Equal(sender, bridgedHandle.GetProperty("symbol").GetProperty("symbol_id").GetString());
        Assert.Equal("Calls", bridgedHandle.GetProperty("relation").GetString());
        var registered = handlerCapsule.GetProperty("registered_implementations").GetProperty("rows").EnumerateArray().ToList();
        Assert.Contains(registered, row => row.GetProperty("symbol").GetProperty("symbol_id").GetString() == request);

        var endpointCapsule = (await CallAsync(server, "lurp_context",
            new { symbol = endpoint, content_budget = 90_000, max_bytes = 120_000 })).GetProperty("capsule");
        var endpointCallers = endpointCapsule.GetProperty("direct_callers").GetProperty("rows").EnumerateArray().ToList();
        Assert.DoesNotContain(endpointCallers, row => row.GetProperty("relation").GetString() is "Handles" or "RoutesTo");
        var bridgedRoute = Assert.Single(endpointCallers);
        Assert.Equal(client, bridgedRoute.GetProperty("symbol").GetProperty("symbol_id").GetString());
        Assert.Equal("Calls", bridgedRoute.GetProperty("relation").GetString());

        var relations = new[] { "Calls", "Constructs", "MethodGroupRef", "Reads", "Writes" };
        var dispatch = new[] { "direct", "polymorphic" };
        var queryRows = await WalkQueryAsync(server, new Dictionary<string, object?>
        {
            ["symbol"] = handler,
            ["direction"] = "incoming",
            ["relations"] = relations,
            ["dispatch"] = dispatch,
            ["evidence"] = "member_body",
            ["limit"] = 50
        });
        Assert.Equal([sender], queryRows.Select(row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!).ToList());
    }

    [Fact]
    public async Task ScopeFiltersQueryAndContinueWith()
    {
        var coreCallers = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"    public void C{i:D2}(Target t) => t.Hit();"));
        var otherCallers = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"    public void O{i:D2}(Target t) => t.Hit();"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target { public void Hit() { } }
                public class CoreCallers
                {
                {{coreCallers}}
                }
                """,
            ["Other.cs"] = $$"""
                namespace Core;
                public class OtherCallers
                {
                {{otherCallers}}
                }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        const string scope = "src/Core/Core.cs";

        using var server = await StartAsync();
        var capsule = (await CallAsync(server, "lurp_context",
            new { symbol = anchor, intent = "diagnose", scope, content_budget = 12_000, max_bytes = 40_000 })).GetProperty("capsule");
        var callers = capsule.GetProperty("direct_callers");
        Assert.Equal(60, callers.GetProperty("total").GetInt32());
        Assert.True(callers.GetProperty("returned").GetInt32() < 60);
        Assert.All(callers.GetProperty("rows").EnumerateArray(),
            row => Assert.StartsWith("global::Core.CoreCallers.", row.GetProperty("symbol").GetProperty("fqn").GetString()!));
        var continuation = Assert.Single(callers.GetProperty("continue_with").EnumerateArray());
        Assert.Equal(scope, continuation.GetProperty("arguments").GetProperty("scope").GetString());
        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        Assert.Equal(60 - callers.GetProperty("returned").GetInt32(), continued.Count);
        Assert.All(continued,
            row => Assert.StartsWith("global::Core.CoreCallers.", row.GetProperty("symbol").GetProperty("fqn").GetString()!));

        var relations = new[] { "Calls" };
        var dispatch = new[] { "direct" };
        var queryRows = await WalkQueryAsync(server, new Dictionary<string, object?>
        {
            ["symbol"] = anchor,
            ["direction"] = "incoming",
            ["relations"] = relations,
            ["dispatch"] = dispatch,
            ["scope"] = scope
        });
        Assert.Equal(60, queryRows.Count);
        Assert.All(queryRows,
            row => Assert.StartsWith("global::Core.CoreCallers.", row.GetProperty("symbol").GetProperty("fqn").GetString()!));
    }

    [Fact]
    public async Task ScopedQueryBatchesDeclarationLookups()
    {
        var coreCallers = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"    public void C{i:D2}(Target t) => t.Hit();"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target { public void Hit() { } }
                public class Callers
                {
                {{coreCallers}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
        var tool = new QueryTool(session);
        var prewarmed = session.OpenReadStore();
        var connection = WriteObserver.GetStoreConnection(prewarmed);
        using var trace = new StatementTrace(connection);
        trace.Start();
        prewarmed.Dispose();

        session.InvalidateFreshnessCache();
        trace.Clear();
        var json = McpToolText.Of(tool.LurpQuery(
            symbol: anchor,
            direction: "incoming",
            relations: ["Calls"],
            dispatch: ["direct", "polymorphic"],
            scope: "nonexistent/scope"));
        using var document = JsonDocument.Parse(json);
        Assert.Empty(document.RootElement.GetProperty("rows").EnumerateArray());
        var statements = trace.Statements;
        var partsReads = statements.Count(sql => sql.Contains("SELECT d.symbol_id, d.document_version_id, doc.relative_path", StringComparison.Ordinal));
        var documentReads = statements.Count(sql => sql.Contains("WITH requested AS (", StringComparison.Ordinal));
        Assert.Equal(2, partsReads);
        Assert.Equal(1, documentReads);
    }

    [Fact]
    public async Task ContractsIncomingUsesPolymorphicDispatch()
    {
        var methods = string.Join('\n', Enumerable.Range(0, 40).Select(i => $"    public void S{i:D2}() {{ }}"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Handler { public void Handle() { } }
                public class Sources
                {
                {{methods}}
                }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var handler = ResolveSymbolId(snapshot, "global::Core.Handler.Handle");
        var edges = Enumerable.Range(0, 40)
            .Select(i => (ResolveSymbolId(snapshot, $"global::Core.Sources.S{i:D2}"), handler, "MayDispatchTo"))
            .ToArray();
        SeedBridgeEdges(snapshot, edges);

        using var server = await StartAsync();
        var capsule = (await CallAsync(server, "lurp_context",
            new { symbol = handler, intent = "modify", content_budget = 12_000, max_bytes = 40_000 })).GetProperty("capsule");
        var contracts = capsule.GetProperty("contracts");
        Assert.True(contracts.GetProperty("returned").GetInt32() < contracts.GetProperty("total").GetInt32());
        var continuation = Assert.Single(contracts.GetProperty("continue_with").EnumerateArray(),
            entry => entry.GetProperty("arguments").GetProperty("relations").EnumerateArray()
                .Any(relation => relation.GetString() == "MayDispatchTo"));
        var dispatch = continuation.GetProperty("arguments").GetProperty("dispatch").EnumerateArray()
            .Select(static item => item.GetString()!).ToArray();
        Assert.Equal(["polymorphic"], dispatch);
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
            ("contracts", "incoming", ["MayDispatchTo"], ["polymorphic"], "signature", null),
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
            if (!expectedBySection.TryGetValue(mapping.Section, out var list))
                expectedBySection[mapping.Section] = list = [];
            list.AddRange(queryIds);
        }
        foreach (var (sectionName, expectedIds) in expectedBySection)
        {
            var sectionRows = capsule.GetProperty(sectionName).GetProperty("rows").EnumerateArray()
                .Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!).ToList();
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
