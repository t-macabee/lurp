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

    private static readonly string[] MappedSections =
        ["contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source"];

    private async Task<(string Snapshot, string Method, string Type)> IndexIntentAsync()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                namespace Core;
                public interface IService { void Run(); }
                public class Impl : IService
                {
                    public void Run() { Helper(); }
                    public void Helper() { }
                }
                public static class Callers
                {
                    public static void C01(Impl x) => x.Run();
                    public static void C02(Impl x) => x.Run();
                    public static void Register() { }
                }
                """,
            ["Other.cs"] = """
                namespace Core;
                public static class OtherCallers
                {
                    public static void O01(Impl x) => x.Run();
                }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var method = ResolveSymbolId(snapshot, "global::Core.Impl.Run");
        var type = ResolveSymbolId(snapshot, "global::Core.Impl");
        var register = ResolveSymbolId(snapshot, "global::Core.Callers.Register");
        var c01 = ResolveSymbolId(snapshot, "global::Core.Callers.C01");
        var c02 = ResolveSymbolId(snapshot, "global::Core.Callers.C02");
        SeedBridgeEdges(snapshot,
            (register, method, "Handles"),
            (register, type, "Registers"),
            (c02, type, "Constructs"),
            (type, c01, "Calls"));
        return (snapshot, method, type);
    }

    private static async Task<JsonElement?> TryCapsuleAsync(McpServeProcess server, object arguments)
    {
        var result = await RawCallAsync(server, "lurp_context", arguments);
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
            return null;
        return result.GetProperty("structuredContent").GetProperty("capsule").Clone();
    }

    [Fact]
    public async Task IntentOrder()
    {
        var (_, method, type) = await IndexIntentAsync();
        using var server = await StartAsync();
        var orders = new (string Anchor, string Intent, string[] Order)[]
        {
            (method, "inspect", ["contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source"]),
            (method, "modify", ["contracts", "direct_callers", "registered_implementations", "direct_callees", "surrounding_source"]),
            (method, "diagnose", ["direct_callers", "registered_implementations", "contracts", "direct_callees", "surrounding_source"]),
            (type, "inspect", ["contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source"]),
            (type, "modify", ["contracts", "direct_callers", "registered_implementations", "surrounding_source", "direct_callees"]),
            (type, "diagnose", ["direct_callers", "registered_implementations", "contracts", "direct_callees", "surrounding_source"])
        };

        const int step = 50;
        var thresholds = new Dictionary<(string Anchor, string Intent, string Section), int>();
        var lostRows = new List<string>();
        foreach (var (anchor, intent, order) in orders)
        {
            var full = await TryCapsuleAsync(server, new { symbol = anchor, intent, content_budget = 40_000 });
            Assert.NotNull(full);
            Assert.All(order, name => Assert.True(full.Value.GetProperty(name).GetProperty("total").GetInt32() > 0,
                $"{intent} {anchor}: section {name} is empty in the fixture."));

            var low = 1;
            var high = 40_000;
            while (low < high)
            {
                var middle = low + ((high - low) / 2);
                if (await TryCapsuleAsync(server, new { symbol = anchor, intent, content_budget = middle }) is null)
                    low = middle + 1;
                else
                    high = middle;
            }

            var shownBefore = new HashSet<string>(StringComparer.Ordinal);
            var previous = new HashSet<string>(StringComparer.Ordinal);
            var partialSeen = false;
            for (var budget = low; ; budget += step)
            {
                Assert.True(budget <= 40_000, $"{intent} {anchor}: round 1 never completed.");
                var capsule = await TryCapsuleAsync(server, new { symbol = anchor, intent, content_budget = budget });
                Assert.NotNull(capsule);
                var returned = order.ToDictionary(name => name, name => capsule.Value.GetProperty(name).GetProperty("returned").GetInt32(), StringComparer.Ordinal);
                var shown = order.Where(name => returned[name] > 0).ToHashSet(StringComparer.Ordinal);
                if (!previous.IsSubsetOf(shown))
                    lostRows.Add($"{intent} {anchor} at {budget}: [{string.Join(",", previous.Except(shown))}] lost its row as the budget grew.");
                foreach (var name in shown.Where(name => !thresholds.ContainsKey((anchor, intent, name))))
                    thresholds[(anchor, intent, name)] = budget;
                previous = shown;
                shownBefore.UnionWith(shown);
                if (shownBefore.Count == order.Length)
                    break;
                partialSeen |= shown.Count > 0;
            }
            Assert.True(partialSeen, $"{intent} {anchor}: no budget showed a partial round 1.");
        }

        Assert.True(lostRows.Count == 0, string.Join("\n", lostRows));
        const int labelSlack = 2;
        foreach (var a in orders)
        foreach (var b in orders)
        {
            if (a.Anchor != b.Anchor || a.Intent == b.Intent)
                continue;
            foreach (var section in MappedSections)
            {
                var before = a.Order.TakeWhile(name => name != section).ToHashSet(StringComparer.Ordinal);
                var beforeOther = b.Order.TakeWhile(name => name != section).ToHashSet(StringComparer.Ordinal);
                if (!before.IsProperSubsetOf(beforeOther))
                    continue;
                Assert.True(thresholds[(a.Anchor, a.Intent, section)] <= thresholds[(b.Anchor, b.Intent, section)] + step + labelSlack,
                    $"{section}: {a.Intent} places it after fewer sections than {b.Intent} but needs a larger budget " +
                    $"({thresholds[(a.Anchor, a.Intent, section)]} > {thresholds[(b.Anchor, b.Intent, section)]}).");
            }
        }
        Assert.True(thresholds[(method, "diagnose", "direct_callers")] < thresholds[(method, "inspect", "direct_callers")],
            "direct_callers first under diagnose does not show earlier than third under inspect.");
        Assert.True(thresholds[(type, "modify", "surrounding_source")] < thresholds[(type, "inspect", "surrounding_source")],
            "type anchors do not move surrounding_source ahead of direct_callees under modify.");

        foreach (var intent in new[] { "inspect", "modify", "diagnose" })
        {
            var unscoped = await TryCapsuleAsync(server, new { symbol = method, intent, content_budget = 40_000 });
            var scoped = await TryCapsuleAsync(server, new { symbol = method, intent, scope = "src/Core/Core.cs", content_budget = 40_000 });
            var unscopedRows = MappedSections.SelectMany(name => unscoped!.Value.GetProperty(name).GetProperty("rows").EnumerateArray())
                .Select(static row => row.GetProperty("symbol").GetProperty("fqn").GetString()!).ToList();
            var scopedRows = MappedSections.SelectMany(name => scoped!.Value.GetProperty(name).GetProperty("rows").EnumerateArray())
                .Select(static row => row.GetProperty("symbol").GetProperty("fqn").GetString()!).ToList();
            Assert.Contains("global::Core.OtherCallers.O01", unscopedRows);
            Assert.DoesNotContain(scopedRows, static fqn => fqn.StartsWith("global::Core.OtherCallers.", StringComparison.Ordinal));
            Assert.Contains("global::Core.Callers.C01", scopedRows);
        }
    }

    [Fact]
    public async Task HubDefault()
    {
        CreateProject("Hub", new Dictionary<string, string>
        {
            ["Hub.cs"] = BuildHubSource(703)
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Target.Hit");
        using var server = await StartAsync();
        var result = await RawCallAsync(server, "lurp_context", new { symbol = anchor });
        var text = TextOf(result);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 40_000, $"reply is {Encoding.UTF8.GetByteCount(text)} bytes");
        using var document = JsonDocument.Parse(text);
        var capsule = document.RootElement.GetProperty("capsule");
        var capsuleBytes = Encoding.UTF8.GetByteCount(capsule.GetRawText());
        Assert.True(capsuleBytes <= 24_000, $"capsule is {capsuleBytes} bytes");
        Assert.Equal(24_000, capsule.GetProperty("budget").GetInt32());
        foreach (var section in new[] { "contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source" })
        {
            var value = capsule.GetProperty(section);
            foreach (var field in new[] { "total", "returned", "remaining", "rows", "continue_with" })
                Assert.True(value.TryGetProperty(field, out _), $"{section} lacks {field}");
        }
        var callers = capsule.GetProperty("direct_callers");
        Assert.Equal(703, callers.GetProperty("total").GetInt32());
        Assert.InRange(callers.GetProperty("returned").GetInt32(), 1, 702);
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
        var result = await server.Client.CallToolAsync("lurp_context", new { symbol = anchor, content_budget = 40_000 }, Timeout);
        var text = TextOf(result).Replace(snapshot, "<snapshot>", StringComparison.Ordinal).Replace(TestDir, "<root>", StringComparison.Ordinal);
        var capsule = System.Text.Json.Nodes.JsonNode.Parse(text)!["capsule"]!.AsObject();
        var before = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "CapsuleOnlyBefore.json")))!.AsObject();
        Assert.False(capsule["truncated"]!.GetValue<bool>());
        Assert.Equal(CapsuleOnlyParts, before.Select(static pair => pair.Key).ToArray());
        const string interfaceCall = "M:Core.Callers.InterfaceCall(Core.IService)|Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
        before["likely_change_sites"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
        {
            ["path"] = "src/Core/Core.cs", ["rank"] = 1, ["role"] = "direct caller", ["symbol_id"] = interfaceCall
        });
        before["affected_public_surfaces"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
        {
            ["symbol_id"] = interfaceCall, ["fully_qualified_name"] = "global::Core.Callers.InterfaceCall", ["kind"] = "Method",
            ["provenance"] = "compiler_proved", ["document_path"] = "src/Core/Core.cs", ["start_line"] = 12, ["start_column"] = 4,
            ["end_line"] = 12, ["end_column"] = 60, ["from_tier"] = "direct_callers"
        });
        var differing = CapsuleOnlyParts
            .Where(part => !System.Text.Json.Nodes.JsonNode.DeepEquals(before[part], capsule[part]))
            .Select(part => $"{part}:\n  before {before[part]?.ToJsonString()}\n  now    {capsule[part]?.ToJsonString()}")
            .ToList();
        Assert.True(differing.Count == 0, string.Join("\n", differing));
        Assert.False(capsule.ContainsKey("second_degree_context"));
    }

    internal static readonly string[] CapsuleOnlyParts =
    [
        "anchor", "topology", "incoming_paths", "outgoing_paths", "semantic_causes", "constraints",
        "likely_change_sites", "affected_public_surfaces", "completeness", "uncertainties",
        "suggested_verification", "relevant_tests"
    ];

    private static StatementTerms.Terms ContextTerms(int callers, bool separateFiles, int assemblyPasses)
    {
        var pages = Math.Max(1, (callers + 255) / 256) + 3;
        var later = callers > 256 ? 1 : 0;
        var sites = Math.Max(1, (callers + 1999) / 2000);
        var spans = 3 + sites;
        var siteReads = 2 * sites + 1;
        var documentReads = separateFiles ? callers == 1 ? 2 : 3 : 1;
        var assemblies = assemblyPasses;
        var perAssembly = 3 + spans + documentReads + 3 + pages + later + 3 + 3 + 4 + siteReads + 1 + 1 + 1 + 1 + 1;
        return new StatementTerms.Terms(0, 2, 0, 1, 3 * assemblies, spans * assemblies, documentReads * assemblies,
            3 * assemblies, pages * assemblies, later * assemblies, 3 * assemblies, 3 * assemblies, 4 * assemblies,
            siteReads * assemblies, 4 + 3 * assemblies, assemblies, 0, 8 + assemblies * (3 + perAssembly),
            1, assemblies, assemblies, assemblies, assemblies);
    }

    private static StatementTerms.Terms SectionTerms(string section, int callers)
    {
        if (section == "direct_callers")
        {
            var pages = Math.Max(1, (callers + 255) / 256) + 2;
            var later = callers > 256 ? 1 : 0;
            var sites = Math.Max(1, (callers + 1999) / 2000);
            return new StatementTerms.Terms(0, 2, 0, 1, 2, 3, 2, 1, pages, later, 2, 0, 2, sites, 7, 1, 0,
                24 + pages + later + sites, 1, 0, 0);
        }
        if (section == "surrounding_source")
            return new StatementTerms.Terms(0, 2, 0, 1, 2, 2, 2, 0, 2, 0, 2, 1, 3, 1, 7, 1, 0, 27, 1, 0, 0);
        if (section is "contracts-outgoing" or "direct_callees")
            return new StatementTerms.Terms(0, 2, 0, 1, 1, 1, 1, 0, 2, 0, 1, 1, 3, 0, 7, 1, 0, 22, 1, 0, 0);
        return new StatementTerms.Terms(0, 2, 0, 1, 1, 1, 1, 1, 3, 0, 1, 0, 2, 0, 7, 1, 0, 22, 1, 0, 0);
    }

    private static readonly (string Section, string Direction, string[] Relations, string[] Dispatch, string Evidence, string? QueryAnchor)[] SectionMappings =
    [
        ("contracts-outgoing", "outgoing", ["Overrides", "Inherits", "Implements"], ["direct"], "signature", null),
        ("contracts-incoming", "incoming", ["MayDispatchTo"], ["polymorphic"], "signature", null),
        ("direct_callers", "incoming", ["Calls", "Constructs", "MethodGroupRef", "Reads", "Writes"], ["direct", "polymorphic"], "member_body", null),
        ("direct_callees", "outgoing", ["Calls", "Catches", "Constructs", "MethodGroupRef", "Reads", "StaticallyCalls", "Throws", "Writes"], ["direct", "polymorphic"], "signature", null),
        ("registered_implementations", "incoming", ["Handles", "Registers"], ["direct", "polymorphic"], "site_line", null),
        ("surrounding_source", "outgoing", ["Declares"], ["direct"], "signature", "containing")
    ];

    [Theory]
    [InlineData(1, false, false, 1)]
    [InlineData(1, true, true, 1)]
    [InlineData(4001, false, false, 1)]
    [InlineData(4001, true, true, 2)]
    public async Task Statements(int count, bool separateFiles, bool reversed, int assemblyPasses)
    {
        using (var connection = OpenDbConnection())
            McpStatementProbe.AssertZeroWindow(connection);
        CreateProject("Hub", HubStatementTests.Fixture(count, separateFiles, reversed));
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Anchor.Go");
        var containingType = ResolveSymbolId(snapshot, "global::Hub.Anchor");
        var assembly = AssemblyOf(anchor);
        const string symbolArg = "global::Hub.Anchor.Go";
        var sessionArgs = McpStatementProbe.SessionArgs(SolutionPath, Path.GetDirectoryName(DbPath)!);
        var contextArgs = new Dictionary<string, object?> { ["symbol"] = symbolArg, ["content_budget"] = 40_000 };
        TracedCall contextBefore;
        var sectionQueries = new List<(string Section, TracedCall Call)>();
        using (var probe = new McpStatementProbe(sessionArgs))
        {
        contextBefore = probe.Trace("lurp_context", contextArgs);
        var contextTerms = StatementTerms.Classify(contextBefore.Statements);
        Assert.True(ContextTerms(count, separateFiles, assemblyPasses) == contextTerms,
            $"Context expected {ContextTerms(count, separateFiles, assemblyPasses)} actual {contextTerms}\n{StatementTerms.Describe(contextBefore.Statements)}");
        Assert.Equal(0, contextTerms.Unknown);
        using (var document = JsonDocument.Parse(contextBefore.Payload))
        {
            var capsule = document.RootElement.GetProperty("capsule");
            Assert.Equal(count, capsule.GetProperty("direct_callers").GetProperty("total").GetInt32());
        }
        await McpStatementProbe.AssertMcpParityAsync("lurp_context", sessionArgs, contextArgs, contextBefore.Payload);

        foreach (var mapping in SectionMappings)
        {
            var queryArgs = new Dictionary<string, object?>
            {
                ["symbol"] = mapping.QueryAnchor == "containing" ? containingType : anchor,
                ["direction"] = mapping.Direction,
                ["relations"] = mapping.Relations,
                ["dispatch"] = mapping.Dispatch,
                ["evidence"] = mapping.Evidence,
                ["limit"] = 50
            };
            var traced = probe.Trace("lurp_query", queryArgs);
            var terms = StatementTerms.Classify(traced.Statements);
            var expected = SectionTerms(mapping.Section, count);
            Assert.True(expected == terms,
                $"Section {mapping.Section} expected {expected} actual {terms}\n{StatementTerms.Describe(traced.Statements)}");
            Assert.Equal(0, terms.Unknown);
            sectionQueries.Add((mapping.Section, traced));
        }

        }
        var separateSum = sectionQueries.Sum(static item => item.Call.Statements.Count);
        Assert.True(contextBefore.Statements.Count <= separateSum,
            $"Context used {contextBefore.Statements.Count} statements, separate queries used {separateSum}.");

        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Other", index, assembly), SyntheticId("Dest", index, assembly))).ToList(),
            assembly);
        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Unrelated", index, assembly), SyntheticId("Other", index, assembly))).ToList(),
            assembly, kind: "TestedBy");
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id NOT IN (SELECT value FROM json_each(@ids));",
            ("@s", snapshot), ("@ids", JsonSerializer.Serialize(new[] { anchor }))));
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'TestedBy' AND target_symbol_id NOT IN (SELECT value FROM json_each(@ids));",
            ("@s", snapshot), ("@ids", JsonSerializer.Serialize(new[] { anchor }))));

        TracedCall contextAfterUnrelated;
        using (var probe = new McpStatementProbe(sessionArgs))
            contextAfterUnrelated = probe.Trace("lurp_context", contextArgs);
        var afterUnrelatedTerms = StatementTerms.Classify(contextAfterUnrelated.Statements);
        Assert.True(ContextTerms(count, separateFiles, assemblyPasses) == afterUnrelatedTerms,
            $"Context after unrelated expected {ContextTerms(count, separateFiles, assemblyPasses)} actual {afterUnrelatedTerms}\n{StatementTerms.Describe(contextAfterUnrelated.Statements)}");
        Assert.Equal(StatementTerms.Normalize(contextBefore.Statements), StatementTerms.Normalize(contextAfterUnrelated.Statements));

        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Incident", index, assembly), anchor)).ToList(),
            assembly, kind: "TestedBy");
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'TestedBy';",
            ("@s", snapshot), ("@a", anchor)));
        TracedCall contextAfterIncident;
        using (var probe = new McpStatementProbe(sessionArgs))
            contextAfterIncident = probe.Trace("lurp_context", contextArgs);
        var incidentTerms = StatementTerms.Classify(contextAfterIncident.Statements);
        var baseTerms = ContextTerms(count, separateFiles, assemblyPasses);
        var assemblies = assemblyPasses;
        var expectedIncident = baseTerms with
        {
            GeneratedBatches = baseTerms.GeneratedBatches + assemblies,
            Total = baseTerms.Total + assemblies
        };
        Assert.True(expectedIncident == incidentTerms,
            $"Context after incident expected {expectedIncident} actual {incidentTerms}\n{StatementTerms.Describe(contextAfterIncident.Statements)}");
        Assert.Equal(contextBefore.Statements.Count + assemblies, contextAfterIncident.Statements.Count);
        using (var document = JsonDocument.Parse(contextAfterIncident.Payload))
        {
            var capsule = document.RootElement.GetProperty("capsule");
            Assert.Equal(count, capsule.GetProperty("direct_callers").GetProperty("total").GetInt32());
        }
    }
}
