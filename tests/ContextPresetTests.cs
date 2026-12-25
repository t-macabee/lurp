using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using Lurp.Tests.Mcp;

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

    private static async Task<McpReplyReader.ContextFacts> CallContextAsync(McpServeProcess server, object arguments)
    {
        var result = await server.Client.CallToolAsync("lurp_context", arguments, Timeout);
        return McpReplyReader.ReadContext(McpToolText.FromStdioResult(result));
    }

    private static McpReplyReader.ContextSectionFact Section(McpReplyReader.ContextFacts capsule, string name) =>
        capsule.Sections.TryGetValue(name, out var section)
            ? section
            : new McpReplyReader.ContextSectionFact(name, 0, 0, 0, false, [], [], []);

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

    private static Dictionary<string, object?> ArgumentsOf(McpReplyReader.ContinueFact continuation) =>
        continuation.ToMcpArguments();

    private static async Task<List<McpReplyReader.QueryRowFact>> WalkQueryAsync(McpServeProcess server, Dictionary<string, object?> arguments)
    {
        var rows = new List<McpReplyReader.QueryRowFact>();
        var current = new Dictionary<string, object?>(arguments);
        while (true)
        {
            var result = await server.Client.CallToolAsync("lurp_query", current, Timeout);
            var facts = McpReplyReader.ReadQuery(McpToolText.FromStdioResult(result));
            if (facts.Rows is { Length: > 0 })
                rows.AddRange(facts.Rows);
            if (facts.Page.NextCursor == null)
                return rows;
            current["cursor"] = facts.Page.NextCursor;
        }
    }

    [Fact]
    public async Task AssemblyAttributeIsADirectCallerOfItsConstructor()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                [assembly: Core.Mark(1)]
                namespace Core;
                public class MarkAttribute : System.Attribute { public MarkAttribute(int level) { } }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var constructor = ResolveSymbolId(snapshot, "global::Core.MarkAttribute.MarkAttribute");

        using var server = await StartAsync();
        var capsule = await CallContextAsync(server, new { symbol = constructor, sections = "all" });
        var caller = Assert.Single(Section(capsule, "direct_callers").Rows);
        Assert.StartsWith("assembly://Core,", caller.SymbolId, StringComparison.Ordinal);
        Assert.Equal("Assembly", caller.SymbolKind);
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
        var handlerCapsule = await CallContextAsync(server,
            new { symbol = handler, sections = "all", content_budget = 90_000, max_bytes = 120_000 });
        var handlerCallers = Section(handlerCapsule, "direct_callers").Rows;
        Assert.DoesNotContain(handlerCallers, row => row.Relation is "Handles" or "RoutesTo");
        var bridgedHandle = Assert.Single(handlerCallers);
        Assert.Equal(McpReplyReader.CompactId(sender), bridgedHandle.SymbolId);
        Assert.Equal("Calls", bridgedHandle.Relation);
        var registered = Section(handlerCapsule, "registered_implementations").Rows;
        Assert.Contains(registered, row => row.SymbolId == McpReplyReader.CompactId(request));

        var endpointCapsule = await CallContextAsync(server,
            new { symbol = endpoint, sections = "all", content_budget = 90_000, max_bytes = 120_000 });
        var endpointCallers = Section(endpointCapsule, "direct_callers").Rows;
        Assert.DoesNotContain(endpointCallers, row => row.Relation is "Handles" or "RoutesTo");
        var bridgedRoute = Assert.Single(endpointCallers);
        Assert.Equal(McpReplyReader.CompactId(client), bridgedRoute.SymbolId);
        Assert.Equal("Calls", bridgedRoute.Relation);

        var relations = new[] { "Calls", "Constructs", "MethodGroupRef", "Reads", "Writes" };
        var dispatch = new[] { "direct", "polymorphic" };
        var queryRows = await WalkQueryAsync(server, new Dictionary<string, object?>
        {
            ["symbol"] = handler,
            ["direction"] = "incoming",
            ["relations"] = relations,
            ["dispatch"] = dispatch,
            ["evidence"] = "site_line",
            ["limit"] = 50
        });
        Assert.Equal([McpReplyReader.CompactId(sender)], queryRows.Select(static row => row.SymbolId).ToList());
    }

    [Fact]
    public async Task DirectCalleesExcludesStaticallyCallsMarker()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                namespace Core;
                public interface IRunner { void Run(); }
                public class RunnerImpl : IRunner { public void Run() { } }
                public class BaseWorker { public virtual void Work() { } }
                public class DerivedWorker : BaseWorker { public override void Work() { } }
                public static class Helper { public static void Plain() { } }
                public static class Caller
                {
                    public static void Go(IRunner runner, BaseWorker worker)
                    {
                        runner.Run();
                        worker.Work();
                        Helper.Plain();
                    }
                }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Caller.Go");
        var expected = new[]
        {
            ("Calls", McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.IRunner.Run"))),
            ("Calls", McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.RunnerImpl.Run"))),
            ("Calls", McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.BaseWorker.Work"))),
            ("Calls", McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.DerivedWorker.Work"))),
            ("Calls", McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.Helper.Plain")))
        };

        using var server = await StartAsync();
        var capsule = await CallContextAsync(server,
            new { symbol = anchor, sections = "all", content_budget = 90_000, max_bytes = 120_000 });
        var callees = Section(capsule, "direct_callees");
        var actual = callees.Rows
            .Select(static row => (row.Relation, row.SymbolId))
            .ToArray();
        Assert.Equal(expected.Order().ToArray(), actual.Order().ToArray());
        Assert.Equal(5, callees.Total);
    }

    [Fact]
    public async Task RegisteredImplementationsIncludesOutgoingHandlesAndDeclaringTypeRegisters()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                namespace Core;
                public interface IService { void Work(); }
                public class ServiceImpl : IService { public void Work() { } }
                public class Other { }
                public class MyQuery { }
                public class MyHandler { public void Handle(MyQuery query) { } }
                public static class Setup
                {
                    public static void AddService() { }
                    public static void AddOther() { }
                    public static void AddNothing() { }
                }
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var service = ResolveSymbolId(snapshot, "global::Core.IService");
        var serviceWork = ResolveSymbolId(snapshot, "global::Core.IService.Work");
        var impl = ResolveSymbolId(snapshot, "global::Core.ServiceImpl");
        var implWork = ResolveSymbolId(snapshot, "global::Core.ServiceImpl.Work");
        var other = ResolveSymbolId(snapshot, "global::Core.Other");
        var query = ResolveSymbolId(snapshot, "global::Core.MyQuery");
        var handle = ResolveSymbolId(snapshot, "global::Core.MyHandler.Handle");
        var addService = ResolveSymbolId(snapshot, "global::Core.Setup.AddService");
        var addOther = ResolveSymbolId(snapshot, "global::Core.Setup.AddOther");
        var addNothing = ResolveSymbolId(snapshot, "global::Core.Setup.AddNothing");
        SeedBridgeEdges(snapshot,
            (service, impl, "Registers"),
            (addService, impl, "Registers"),
            (addOther, other, "Registers"),
            (query, handle, "Handles"));

        string C(string id) => McpReplyReader.CompactId(id);
        var expected = new (string Anchor, (string Direction, string Relation, string Symbol)[] Rows)[]
        {
            (C(query), [("outgoing", "Handles", C(handle))]),
            (C(service), [("outgoing", "MayDispatchTo", C(implWork)), ("outgoing", "Registers", C(impl))]),
            (C(serviceWork), [("outgoing", "MayDispatchTo", C(implWork)), ("outgoing", "Registers", C(impl))]),
            (C(implWork), [("incoming", "Registers", C(addService)), ("incoming", "Registers", C(service))]),
            (C(addService), [("outgoing", "Registers", C(impl))]),
            (C(addNothing), [])
        };

        using var server = await StartAsync();
        foreach (var (anchor, rows) in expected)
        {
            var capsule = await CallContextAsync(server,
                new { symbol = anchor, sections = "all", content_budget = 90_000, max_bytes = 120_000 });
            var section = Section(capsule, "registered_implementations");
            var actual = section.Rows
                .Select(static row => (row.Direction, row.Relation, row.SymbolId))
                .Order().ToArray();
            Assert.Equal(rows.Order().ToArray(), actual);
            Assert.Equal(rows.Length, section.Total);
            Assert.Equal(rows.Length == 0, capsule.OmittedTiers.Any(static entry =>
                entry.Category == "registered_implementations"));
        }
    }

    [Fact]
    public async Task DeclaringTypeRegistrationsContinueAfterTheLastShownRow()
    {
        const int count = 40;
        var targets = string.Join('\n', Enumerable.Range(0, count).Select(static i =>
            $"public class T{i:D2}A {{ }}\npublic class T{i:D2}B {{ }}"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Service
                {
                    public void Work() { }
                    public void Configure() { }
                }
                {{targets}}
                """
        });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var type = ResolveSymbolId(snapshot, "global::Core.Service");
        var work = ResolveSymbolId(snapshot, "global::Core.Service.Work");
        var configure = ResolveSymbolId(snapshot, "global::Core.Service.Configure");
        var own = Enumerable.Range(0, count).Select(i => ResolveSymbolId(snapshot, $"global::Core.T{i:D2}B")).ToList();
        SeedBridgeEdges(snapshot, own.Select(target => (type, target, "Registers"))
            .Concat(Enumerable.Range(0, count).Select(i =>
                (configure, ResolveSymbolId(snapshot, $"global::Core.T{i:D2}A"), "Registers")))
            .ToArray());

        using var server = await StartAsync();
        var capsule = await CallContextAsync(server,
            new { symbol = work, sections = "all", content_budget = 3_000, max_bytes = 40_000 });
        var section = Section(capsule, "registered_implementations");
        Assert.Equal(count, section.Total);
        var shown = section.Rows.Select(static row => row.SymbolId).ToList();
        Assert.InRange(shown.Count, 1, count - 1);
        var continuation = Assert.Single(section.Continuations);
        Assert.Equal(McpReplyReader.CompactId(type), continuation.ToMcpArguments()["symbol"]);
        var continued = (await WalkQueryAsync(server, ArgumentsOf(continuation)))
            .Where(row => McpReplyReader.CompactId(row.RelationshipSourceId!) == McpReplyReader.CompactId(type))
            .Select(static row => row.SymbolId);
        Assert.Equal(own.Select(McpReplyReader.CompactId).Order(StringComparer.Ordinal), shown.Concat(continued));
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
        var capsule = await CallContextAsync(server,
            new { symbol = anchor, sections = "all", intent = "diagnose", scope, content_budget = 4_000, max_bytes = 40_000 });
        var callers = Section(capsule, "direct_callers");
        Assert.Equal(60, callers.Total);
        Assert.True(callers.Returned < 60);
        Assert.All(callers.Rows, row => Assert.StartsWith("M:Core.CoreCallers.", row.SymbolId));
        var continuation = Assert.Single(callers.Continuations);
        Assert.Equal(scope, continuation.ToMcpArguments()["scope"]);
        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        Assert.Equal(60 - callers.Returned, continued.Count);
        Assert.All(continued, row => Assert.StartsWith("M:Core.CoreCallers.", row.SymbolId));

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
        Assert.All(queryRows, row => Assert.StartsWith("M:Core.CoreCallers.", row.SymbolId));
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
        var queryFacts = McpReplyReader.ReadQuery(json);
        Assert.Empty(queryFacts.Rows ?? []);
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
        var capsule = await CallContextAsync(server,
            new { symbol = handler, sections = "all", intent = "modify", content_budget = 3_000, max_bytes = 40_000 });
        var contracts = Section(capsule, "contracts");
        Assert.True(contracts.Returned < contracts.Total);
        var continuation = Assert.Single(contracts.Continuations,
            entry => entry.ToMcpArguments().TryGetValue("relations", out var relations)
                     && relations is string[] values
                     && values.Contains("MayDispatchTo"));
        var dispatch = Assert.IsType<string[]>(continuation.ToMcpArguments()["dispatch"]);
        Assert.Equal(["polymorphic"], dispatch);
    }

    [Fact]
    public async Task SectionsContinueWithQuery()
    {
        var (snapshot, anchor, interfaceMethod) = await IndexAsync();
        var oracle = OracleCallers(snapshot, anchor, interfaceMethod).Select(McpReplyReader.CompactId).ToList();
        Assert.Equal(13, oracle.Count);

        using var server = await StartAsync();
        var capsule = await CallContextAsync(server, new { symbol = anchor, sections = "all", content_budget = 3_000, max_bytes = 40_000 });
        var section = Section(capsule, "direct_callers");
        var rows = section.Rows.Select(static row => row.SymbolId).ToList();
        Assert.InRange(rows.Count, 1, oracle.Count - 1);
        Assert.NotEmpty(section.Continuations);
        var continuation = section.Continuations[0];
        Assert.Equal("lurp_query", continuation.Tool);

        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        var union = rows.Concat(continued.Select(static row => row.SymbolId)).ToList();
        Assert.Equal(oracle.Count, union.Count);
        Assert.Equal(oracle, union.Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task SectionsMatchQuery()
    {
        var (snapshot, anchor, _) = await IndexAsync();
        using var server = await StartAsync();
        var capsule = await CallContextAsync(server, new { symbol = anchor, sections = "all", content_budget = 90_000, max_bytes = 120_000 });

        var mappings = new (string Section, string Direction, string[] Relations, string[] Dispatch, string Evidence, string? QueryAnchor)[]
        {
            ("contracts", "outgoing", ["Overrides", "Inherits", "Implements"], ["direct"], "signature", null),
            ("contracts", "incoming", ["MayDispatchTo"], ["polymorphic"], "signature", null),
            ("direct_callers", "incoming", ["Calls", "Constructs", "MethodGroupRef", "Reads", "Writes"], ["direct", "polymorphic"], "site_line", null),
            ("direct_callees", "outgoing", ["Calls", "Catches", "Constructs", "MethodGroupRef", "Reads", "Throws", "Writes"], ["direct", "polymorphic"], "signature", null),
            ("registered_implementations", "outgoing", ["Handles", "MayDispatchTo", "Registers"], ["direct", "polymorphic"], "site_line", null),
            ("registered_implementations", "incoming", ["Handles", "Registers"], ["direct", "polymorphic"], "site_line", null),
            ("registered_implementations", "outgoing", ["Registers"], ["direct"], "site_line", "containing"),
            ("registered_implementations", "incoming", ["Registers"], ["direct"], "site_line", "containing"),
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
            var queryIds = queryRows.Select(static row => row.SymbolId).ToList();
            if (!expectedBySection.TryGetValue(mapping.Section, out var list))
                expectedBySection[mapping.Section] = list = [];
            list.AddRange(queryIds);
        }
        foreach (var (sectionName, expectedIds) in expectedBySection)
        {
            var sectionRows = Section(capsule, sectionName).Rows
                .Select(static row => row.SymbolId).ToList();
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

    private static async Task<McpReplyReader.ContextFacts?> TryCapsuleAsync(McpServeProcess server, object arguments)
    {
        var result = await RawCallAsync(server, "lurp_context", arguments);
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
            return null;
        var text = McpToolText.FromStdioResult(result);
        return McpReplyReader.ReadContext(text);
    }

    [Fact]
    public async Task IntentOrder()
    {
        var (snapshot, method, type) = await IndexIntentAsync();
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
        foreach (var (anchor, intent, order) in orders)
        {
            var full = await TryCapsuleAsync(server, new { symbol = anchor, intent, sections = "all", content_budget = 40_000, max_bytes = 40_000 });
            Assert.NotNull(full);
            Assert.All(order, name => Assert.True(Section(full!, name).Total > 0,
                $"{intent} {anchor}: section {name} is empty in the fixture."));

            var low = 1;
            var high = 40_000;
            while (low < high)
            {
                var middle = low + ((high - low) / 2);
                if (await TryCapsuleAsync(server, new { symbol = anchor, intent, sections = "all", content_budget = middle, max_bytes = 40_000 }) is null)
                    low = middle + 1;
                else
                    high = middle;
            }

            var shownBefore = new HashSet<string>(StringComparer.Ordinal);
            var partialSeen = false;
            for (var budget = low; ; budget += step)
            {
                Assert.True(budget <= 40_000, $"{intent} {anchor}: round 1 never completed.");
                var capsule = await TryCapsuleAsync(server, new { symbol = anchor, intent, sections = "all", content_budget = budget, max_bytes = 40_000 });
                Assert.NotNull(capsule);
                var returned = order.ToDictionary(name => name, name => Section(capsule!, name).Returned, StringComparer.Ordinal);
                var shown = order.Where(name => returned[name] > 0).ToHashSet(StringComparer.Ordinal);
                foreach (var name in shown.Where(name => !thresholds.ContainsKey((anchor, intent, name))))
                    thresholds[(anchor, intent, name)] = budget;
                shownBefore.UnionWith(shown);
                if (shownBefore.Count == order.Length)
                    break;
                partialSeen |= shown.Count > 0;
            }
            Assert.True(partialSeen, $"{intent} {anchor}: no budget showed a partial round 1.");
        }

        Assert.True(thresholds[(method, "diagnose", "direct_callers")] < thresholds[(method, "inspect", "direct_callers")],
            "direct_callers first under diagnose does not show earlier than third under inspect.");
        var o01 = McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.OtherCallers.O01"));
        var c01 = McpReplyReader.CompactId(ResolveSymbolId(snapshot, "global::Core.Callers.C01"));
        foreach (var intent in new[] { "inspect", "modify", "diagnose" })
        {
            var unscoped = await TryCapsuleAsync(server, new { symbol = method, intent, sections = "all", content_budget = 40_000, max_bytes = 40_000 });
            var scoped = await TryCapsuleAsync(server, new { symbol = method, intent, sections = "all", scope = "src/Core/Core.cs", content_budget = 40_000, max_bytes = 40_000 });
            var unscopedRows = MappedSections.SelectMany(name => Section(unscoped!, name).Rows)
                .Select(static row => row.SymbolId).ToList();
            var scopedRows = MappedSections.SelectMany(name => Section(scoped!, name).Rows)
                .Select(static row => row.SymbolId).ToList();
            Assert.Contains(o01, unscopedRows);
            Assert.DoesNotContain(scopedRows, static id => id.StartsWith("M:Core.OtherCallers.", StringComparison.Ordinal));
            Assert.Contains(c01, scopedRows);
        }
    }

    [Fact]
    public void FillOrder_MatchesDocumentedOrder()
    {
        var cases = new (ContextIntent Intent, bool IsType, string[] Expected)[]
        {
            (ContextIntent.Inspect, false, ["contracts", "direct_callees", "direct_callers", "relevant_tests", "registered_implementations", "surrounding_source"]),
            (ContextIntent.Inspect, true, ["contracts", "direct_callees", "direct_callers", "relevant_tests", "registered_implementations", "surrounding_source"]),
            (ContextIntent.Modify, false, ["contracts", "direct_callers", "relevant_tests", "registered_implementations", "direct_callees", "surrounding_source"]),
            (ContextIntent.Modify, true, ["contracts", "direct_callers", "relevant_tests", "registered_implementations", "surrounding_source", "direct_callees"]),
            (ContextIntent.Diagnose, false, ["direct_callers", "relevant_tests", "registered_implementations", "contracts", "direct_callees", "surrounding_source"]),
            (ContextIntent.Diagnose, true, ["direct_callers", "relevant_tests", "registered_implementations", "contracts", "direct_callees", "surrounding_source"])
        };
        foreach (var (intent, isType, expected) in cases)
            Assert.Equal(expected, ContextAssembler.FillOrder(intent, isType));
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
        var briefingResult = await RawCallAsync(server, "lurp_context", new { symbol = anchor });
        var briefingText = McpToolText.FromStdioResult(briefingResult);
        var briefing = McpReplyReader.ReadContext(briefingText);
        Assert.True(briefing.EnvelopeBytes <= 8_000, $"briefing capsule is {briefing.EnvelopeBytes} bytes");
        Assert.Equal(8_000, briefing.Budget);
        var briefingCallers = briefing.Sections["direct_callers"];
        Assert.Equal(703, briefingCallers.Total);
        Assert.Equal(0, briefingCallers.Returned);
        Assert.NotEmpty(briefingCallers.Continuations);

        var allResult = await RawCallAsync(server, "lurp_context", new { symbol = anchor, sections = "all" });
        var allText = McpToolText.FromStdioResult(allResult);
        var capsule = McpReplyReader.ReadContext(allText);
        Assert.True(capsule.EnvelopeBytes <= 16_000, $"capsule is {capsule.EnvelopeBytes} bytes");
        Assert.Equal(16_000, capsule.Budget);
        var callers = capsule.Sections["direct_callers"];
        Assert.Equal(703, callers.Total);
        Assert.InRange(callers.Returned, 1, 702);
        Assert.NotEmpty(callers.Continuations);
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
        var result = await server.Client.CallToolAsync("lurp_context", new { symbol = anchor, sections = "all", content_budget = 40_000, max_bytes = 40_000 }, Timeout);
        var text = TextOf(result);
        var facts = McpReplyReader.ReadContext(text);
        var before = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "CapsuleOnlyBefore.json")))!.AsObject();
        Assert.False(facts.Truncated);
        Assert.Equal(CapsuleOnlyParts, before.Select(static pair => pair.Key).ToArray());

        var anchorBefore = before["anchor"]!.AsObject();
        Assert.Equal(McpReplyReader.CompactId(anchorBefore["symbol_id"]!.GetValue<string>()), facts.AnchorSymbolId);
        Assert.Equal(McpReplyReader.StripGlobal(anchorBefore["fully_qualified_name"]!.GetValue<string>()), facts.AnchorFqn);
        Assert.Equal(anchorBefore["kind"]!.GetValue<string>(), facts.AnchorKind);
        Assert.Equal(anchorBefore["intent"]!.GetValue<string>(), facts.Intent);
        Assert.Equal(anchorBefore["max_hops"]!.GetValue<int>(), facts.AnchorMaxHops);
        Assert.Equal(anchorBefore["source"]!.GetValue<string>(), facts.AnchorSource);
        Assert.Equal(snapshot, facts.SnapshotId);

        var topologyBefore = before["topology"]!["current"]!.AsObject();
        Assert.NotNull(facts.Topology);
        Assert.Equal(topologyBefore["incoming_symbol_count"]!.GetValue<int>(), facts.Topology!.InSymbols);
        Assert.Equal(topologyBefore["outgoing_symbol_count"]!.GetValue<int>(), facts.Topology.OutSymbols);
        Assert.Equal(topologyBefore["incoming_witness_path_count"]!.GetValue<int>(), facts.Topology.InPaths);
        Assert.Equal(topologyBefore["outgoing_witness_path_count"]!.GetValue<int>(), facts.Topology.OutPaths);
        Assert.Equal(topologyBefore["total_hop_count"]!.GetValue<int>(), facts.Topology.TotalHops);
        Assert.Equal(before["incoming_paths"]!.AsArray().Count, facts.IncomingPaths.Length);
        Assert.Equal(before["outgoing_paths"]!.AsArray().Count, facts.OutgoingPaths.Length);
        for (var index = 0; index < facts.IncomingPaths.Length; index++)
        {
            var oldPath = before["incoming_paths"]!.AsArray()[index]!.AsObject();
            var oldHop = oldPath["hops"]!.AsArray()[0]!.AsObject();
            var hop = facts.IncomingPaths[index].Hops[0];
            Assert.Equal(McpReplyReader.CompactId(oldHop["source_symbol_id"]!.GetValue<string>()), hop.SourceSymbolId);
            Assert.Equal(McpReplyReader.CompactId(oldHop["target_symbol_id"]!.GetValue<string>()), hop.TargetSymbolId);
            Assert.Equal(oldHop["edge_kind"]!.GetValue<string>(), hop.EdgeKind);
            Assert.Equal(oldHop["provenance"]!.GetValue<string>(), hop.Provenance);
        }

        Assert.Empty(facts.SemanticCauses);
        Assert.Empty(facts.Constraints);
        Assert.Empty(facts.RelevantTestItems);
        Assert.Empty(facts.SuggestedVerification);
        var uncertaintiesBefore = before["uncertainties"]!.AsArray();
        Assert.Equal(uncertaintiesBefore.Count, facts.Uncertainties.Length);
        for (var index = 0; index < uncertaintiesBefore.Count; index++)
        {
            var oldGroup = uncertaintiesBefore[index]!.AsObject();
            var group = facts.Uncertainties[index];
            Assert.Equal(oldGroup["kind"]!.GetValue<string>(), group.Kind);
            Assert.Equal(oldGroup["count"]!.GetValue<int>(), group.Count);
            var oldItem = oldGroup["items"]!.AsArray()[0]!.AsObject();
            var item = group.Items[0];
            Assert.Equal(oldItem["relationship_kind"]!.GetValue<string>(), item.RelationshipKind);
            Assert.Equal(oldItem["description"]!.GetValue<string>(), item.Description);
            Assert.Equal(McpReplyReader.CompactId(oldItem["symbol_ids"]!.AsArray()[0]!.GetValue<string>()), item.SymbolIds[0]);
        }
        Assert.NotNull(facts.Completeness);
        var completenessBefore = before["completeness"]!.AsObject();
        var tfmsBefore = completenessBefore["active_tfms"]!.AsObject();
        Assert.Equal(tfmsBefore.Count, facts.Completeness!.Tfms.Count);
        foreach (var pair in tfmsBefore)
            Assert.Equal(pair.Value!.GetValue<string>(), facts.Completeness.Tfms[pair.Key]);

        var expectedChangeSites = before["likely_change_sites"]!.AsArray()
            .Select(node => (
                Path: node!["path"]!.GetValue<string>(),
                Rank: node["rank"]!.GetValue<int>(),
                Role: node["role"]!.GetValue<string>(),
                SymbolId: McpReplyReader.CompactId(node["symbol_id"]!.GetValue<string>())))
            .ToList();
        if (!expectedChangeSites.Contains(("src/Core/Core.cs", 1, "direct caller", "M:Core.Callers.InterfaceCall(Core.IService)")))
            expectedChangeSites.Add(("src/Core/Core.cs", 1, "direct caller", "M:Core.Callers.InterfaceCall(Core.IService)"));
        var actualChangeSites = facts.LikelyChangeSites
            .Select(site => (Path: site.Path, Rank: site.Rank, Role: site.Role, SymbolId: site.SymbolId))
            .ToList();
        Assert.Equal(expectedChangeSites, actualChangeSites);

        var expectedSurfaces = before["affected_public_surfaces"]!.AsArray()
            .Select(node => (
                SymbolId: McpReplyReader.CompactId(node!["symbol_id"]!.GetValue<string>()),
                Kind: node["kind"]!.GetValue<string>(),
                FromTier: node["from_tier"]!.GetValue<string>(),
                Document: node["document_path"]?.GetValue<string>(),
                StartLine: node["start_line"]?.GetValue<int>(),
                EndLine: node["end_line"]?.GetValue<int>()))
            .ToList();
        if (!expectedSurfaces.Contains(("M:Core.Callers.InterfaceCall(Core.IService)", "Method", "direct_callers", "src/Core/Core.cs", 12, 12)))
            expectedSurfaces.Add(("M:Core.Callers.InterfaceCall(Core.IService)", "Method", "direct_callers", "src/Core/Core.cs", 12, 12));
        var actualSurfaces = facts.AffectedSurfaceItems
            .Select(surface => (
                SymbolId: surface.SymbolId,
                Kind: surface.Kind,
                FromTier: surface.FromTier,
                Document: surface.Document,
                StartLine: surface.StartLine,
                EndLine: surface.EndLine))
            .ToList();
        Assert.Equal(expectedSurfaces, actualSurfaces);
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
        const int spans = 4;
        var siteReads = 2 * sites + 1;
        var documentReads = separateFiles ? 2 : 1;
        var assemblies = assemblyPasses;
        const int incomingRequests = 4;
        const int outgoingRequests = 5;
        var perAssembly = 3 + spans + documentReads + incomingRequests + pages + later + 3 + outgoingRequests + 4 + siteReads + 1 + 1 + 1 + 1;
        return new StatementTerms.Terms(0, 2, 2, 1, 3 * assemblies, spans * assemblies, documentReads * assemblies,
            incomingRequests * assemblies, pages * assemblies, later * assemblies, 3 * assemblies, outgoingRequests * assemblies, 4 * assemblies,
            siteReads * assemblies, 5 + 3 * assemblies, assemblies, 0, 10 + assemblies * (3 + perAssembly),
            0, assemblies, assemblies, assemblies, 0);
    }

    private static StatementTerms.Terms SectionTerms(string section, int callers)
    {
        if (section == "direct_callers")
        {
            var pages = Math.Max(1, (callers + 255) / 256) + 2;
            var later = callers > 256 ? 1 : 0;
            var sites = Math.Max(1, (callers + 1999) / 2000);
            return new StatementTerms.Terms(0, 2, 2, 1, 2, 2, 2, 1, pages, later, 2, 0, 2, sites, 8, 1, 0,
                25 + pages + later + sites, 0, 0, 0);
        }
        if (section == "surrounding_source")
            return new StatementTerms.Terms(0, 2, 2, 1, 2, 2, 2, 0, 2, 0, 2, 1, 3, 1, 8, 1, 0, 29, 0, 0, 0);
        if (section is "contracts-outgoing" or "direct_callees" or "registered_implementations-outgoing")
            return new StatementTerms.Terms(0, 2, 2, 1, 1, 1, 1, 0, 2, 0, 1, 1, 3, 0, 8, 1, 0, 24, 0, 0, 0);
        return new StatementTerms.Terms(0, 2, 2, 1, 1, 1, 1, 1, 3, 0, 1, 0, 2, 0, 8, 1, 0, 24, 0, 0, 0);
    }

    private static readonly (string Section, string Direction, string[] Relations, string[] Dispatch, string Evidence, string? QueryAnchor)[] SectionMappings =
    [
        ("contracts-outgoing", "outgoing", ["Overrides", "Inherits", "Implements"], ["direct"], "signature", null),
        ("contracts-incoming", "incoming", ["MayDispatchTo"], ["polymorphic"], "signature", null),
        ("direct_callers", "incoming", ["Calls", "Constructs", "MethodGroupRef", "Reads", "Writes"], ["direct", "polymorphic"], "site_line", null),
        ("direct_callees", "outgoing", ["Calls", "Catches", "Constructs", "MethodGroupRef", "Reads", "Throws", "Writes"], ["direct", "polymorphic"], "signature", null),
        ("registered_implementations-outgoing", "outgoing", ["Handles", "MayDispatchTo", "Registers"], ["direct", "polymorphic"], "site_line", null),
        ("registered_implementations-incoming", "incoming", ["Handles", "Registers"], ["direct", "polymorphic"], "site_line", null),
        ("surrounding_source", "outgoing", ["Declares"], ["direct"], "signature", "containing")
    ];

    [Theory]
    [InlineData(1, false, false, 1)]
    [InlineData(1, true, true, 1)]
    [InlineData(4001, false, false, 1)]
    [InlineData(4001, true, true, 1)]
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
        var contextArgs = new Dictionary<string, object?> { ["symbol"] = symbolArg, ["sections"] = "all", ["content_budget"] = 40_000, ["max_bytes"] = 40_000 };
        TracedCall contextBefore;
        var sectionQueries = new List<(string Section, TracedCall Call)>();
        using (var probe = new McpStatementProbe(sessionArgs))
        {
        contextBefore = probe.Trace("lurp_context", contextArgs);
        var briefingTrace = probe.Trace("lurp_context", new Dictionary<string, object?> { ["symbol"] = symbolArg });
        Assert.True(briefingTrace.Statements.Count < contextBefore.Statements.Count,
            $"briefing used {briefingTrace.Statements.Count} statements, full sections used {contextBefore.Statements.Count}.");
        var contextTerms = StatementTerms.Classify(contextBefore.Statements);
        Assert.True(ContextTerms(count, separateFiles, assemblyPasses) == contextTerms,
            $"Context expected {ContextTerms(count, separateFiles, assemblyPasses)} actual {contextTerms}\n{StatementTerms.Describe(contextBefore.Statements)}");
        Assert.Equal(0, contextTerms.Unknown);
        Assert.Equal(count, McpReplyReader.ReadContext(contextBefore.Payload).Sections["direct_callers"].Total);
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
        Assert.Equal(count, McpReplyReader.ReadContext(contextAfterIncident.Payload).Sections["direct_callers"].Total);
    }
}
