using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests;

public sealed class GetSymbolBatchTests : IntegrationTestBase
{
    private const string FooSource = """
        namespace BatchProj
        {
            public class Foo
            {
                public void Bar() {}
                public void Small() {}
                public void Large()
                {
                    var a = 1;
                    var b = 2;
                    var c = 3;
                    var d = 4;
                    var e = 5;
                    var f = 6;
                    var g = 7;
                    var h = 8;
                    return a + b + c + d + e + f + g + h;
                }
            }
        }
        """;
    private const string AmbSource = "namespace BatchProj { public class Amb { public void Run() {} } }";

    private const string LargeBody =
        "public void Large()\n        {\n            var a = 1;\n            var b = 2;\n            var c = 3;\n            var d = 4;\n            var e = 5;\n            var f = 6;\n            var g = 7;\n            var h = 8;\n            return a + b + c + d + e + f + g + h;\n        }";

    private sealed class ManyFixture : IntegrationTestBase
    {
        public const string ManySource = """
            namespace BatchMany
            {
                public class C
                {
                    public void M01() {}
                    public void M02() {}
                    public void M03() {}
                    public void M04() {}
                    public void M05() {}
                    public void M06() {}
                    public void M07() {}
                    public void M08() {}
                    public void M09() {}
                    public void M10() {}
                    public void M11() {}
                    public void M12() {}
                    public void M13() {}
                    public void M14() {}
                    public void M15() {}
                    public void M16() {}
                    public void M17() {}
                    public void M18() {}
                    public void M19() {}
                    public void M20() {}
                }
            }
            """;

        public async Task<string> IndexAsync()
        {
            var files = new Dictionary<string, string> { ["Many.cs"] = ManySource };
            CreateProject("BatchMany", files);
            return await RunFullIndexAsync(DbPath);
        }
    }

    private async Task<string> IndexAsync()
    {
        CreateProject("BatchProj", new Dictionary<string, string> { ["Foo.cs"] = FooSource, ["Amb.cs"] = AmbSource });
        CreateProject("BatchProj.Other", new Dictionary<string, string> { ["Amb.cs"] = AmbSource });
        return await RunFullIndexAsync(DbPath);
    }

    private static string ResolveId(SqliteIndexStore store, string snapshotId, string docCommentId, bool includeGenerated = false) =>
        Assert.Single(store.FindSymbols(SymbolKey.DocCommentId, docCommentId, snapshotId, includeGenerated)).SymbolId.Value;

    private static CallToolResult CallDirect(McpSessionContext session, Dictionary<string, object?> arguments)
    {
        var tool = new GetSymbolTool(session);
        var method = typeof(GetSymbolTool).GetMethod(nameof(GetSymbolTool.LurpGetSymbol))!;
        var parameters = method.GetParameters();
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (parameter.ParameterType == typeof(CancellationToken))
            {
                values[i] = CancellationToken.None;
                continue;
            }
            values[i] = arguments.TryGetValue(parameter.Name!, out var value) ? value : null;
        }
        try
        {
            return (CallToolResult)method.Invoke(tool, values)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static async Task<JsonElement> CallAsync(string outputDir, object arguments)
    {
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={outputDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("batch-test", timeout);
        var response = await server.Client.SendAsync("tools/call", new { name = "lurp_get_symbol", arguments }, timeout);
        Assert.False(response.TryGetProperty("error", out var protocolError), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        var text = Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
        using var parsed = JsonDocument.Parse(text);
        Assert.Equal(0, server.Close(5000));
        return parsed.RootElement.Clone();
    }

    [Fact]
    public async Task BatchMixed()
    {
        var snapshot = await IndexAsync();
        string barId, largeId;
        using (var store = OpenStore(DbPath))
        {
            barId = ResolveId(store, snapshot, "M:BatchProj.Foo.Bar");
            largeId = ResolveId(store, snapshot, "M:BatchProj.Foo.Large");
        }
        var barDocId = barId.Split('|')[0];
        var largeDocId = largeId.Split('|')[0];

        const int cap = 3000;
        var root = await CallAsync(TestDir, new
        {
            symbols = new[] { barDocId, "BatchProj.Foo.Bar", "BatchProj.NoSuch", "BatchProj.Amb.Run", largeDocId },
            view = "source",
            max_bytes = cap
        });

        Assert.Equal(snapshot, root.GetProperty("snapshot_id").GetString());
        Assert.True(root.GetProperty("pinned").GetBoolean());
        var items = root.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, items.Count);

        Assert.Equal(barId, items[0].GetProperty("symbol_id").GetString());
        Assert.Equal([barDocId, "BatchProj.Foo.Bar"], items[0].GetProperty("requested").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("public void Bar() {}", items[0].GetProperty("source").GetString());
        Assert.False(items[0].TryGetProperty("source_truncated", out _));

        Assert.Equal(["BatchProj.NoSuch"], items[1].GetProperty("requested").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal($"Symbol 'BatchProj.NoSuch' not found in snapshot '{snapshot}'. {HandlerBootstrap.AcceptedSymbolFormsText}",
            items[1].GetProperty("error").GetString());
        Assert.False(items[1].TryGetProperty("symbol_id", out _));
        Assert.False(items[1].TryGetProperty("source", out _));

        Assert.Equal(["BatchProj.Amb.Run"], items[2].GetProperty("requested").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Contains("matches 2 symbols", items[2].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(items[2].TryGetProperty("symbol_id", out _));

        Assert.Equal(largeId, items[3].GetProperty("symbol_id").GetString());
        Assert.True(items[3].GetProperty("source_truncated").GetBoolean());
        var continuation = items[3].GetProperty("continue_with");
        Assert.Equal("lurp_get_symbol", continuation.GetProperty("tool").GetString());
        Assert.Equal("src/BatchProj/Foo.cs", continuation.GetProperty("file").GetString());
        Assert.Equal(11, continuation.GetProperty("start_line").GetInt32());
        var cutSource = items[3].GetProperty("source").GetString()!;
        Assert.Contains(cutSource, LargeBody, StringComparison.Ordinal);
        Assert.EndsWith("\n", cutSource, StringComparison.Ordinal);
        Assert.Equal(4, cutSource.Count(ch => ch == '\n'));

        var page = root.GetProperty("page");
        Assert.Equal(4, page.GetProperty("returned").GetInt32());
        Assert.Equal(4, page.GetProperty("total").GetInt32());
        Assert.Equal(0, page.GetProperty("remaining").GetInt32());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("page_end").ValueKind);
        Assert.True(Encoding.UTF8.GetByteCount(root.GetRawText()) <= cap);

        var resumed = await CallAsync(TestDir, new
        {
            file = continuation.GetProperty("file").GetString()!,
            start_line = continuation.GetProperty("start_line").GetInt32()
        });
        Assert.Contains("return a + b + c + d + e + f + g + h;", resumed.GetProperty("source").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SameAsSingle()
    {
        var snapshot = await IndexAsync();
        string barId;
        using (var store = OpenStore(DbPath))
            barId = ResolveId(store, snapshot, "M:BatchProj.Foo.Bar");
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "GetSymbolBatchBefore.json")))!.AsObject();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        foreach (var view in new[] { "summary", "source", "signature", "body", "declaration", "surrounding" })
        {
            var text = McpToolText.Of(CallDirect(session, new() { ["symbols"] = new[] { barId }, ["view"] = view }));
            var root = JsonNode.Parse(text)!.AsObject();
            Assert.Equal(snapshot, root["snapshot_id"]!.GetValue<string>());
            Assert.NotNull(root["freshness"]);
            Assert.True(root["pinned"]!.GetValue<bool>());
            var items = root["items"]!.AsArray();
            var item = Assert.Single(items)!.AsObject();
            Assert.Equal([barId], item["requested"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
            item.Remove("requested");
            var expectedItem = expected[view]!.AsObject();
            Assert.True(JsonNode.DeepEquals(expectedItem, item),
                $"View {view} differs from green-5.9 single-symbol payload: {item.ToJsonString()}");
            var page = root["page"]!.AsObject();
            Assert.Equal(1, page["returned"]!.GetValue<int>());
            Assert.Equal(1, page["total"]!.GetValue<int>());
            Assert.Equal(0, page["remaining"]!.GetValue<int>());
            Assert.Null(page["next_cursor"]);
            Assert.Null(page["page_end"]);
        }
    }

    [Fact]
    public async Task FillAndResume()
    {
        using var fixture = new ManyFixture();
        var snapshot = await fixture.IndexAsync();
        string[] ids;
        using (var store = IntegrationTestBase.OpenStore(fixture.DbPath))
            ids = Enumerable.Range(1, 20).Select(i => ResolveId(store, snapshot, $"M:BatchMany.C.M{i:D2}")).ToArray();

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={fixture.TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("fill-resume", timeout);
        const int cap = 2000;
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        while (true)
        {
            var arguments = new Dictionary<string, object?> { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = cap };
            if (cursor is not null)
                arguments["cursor"] = cursor;
            var response = await server.Client.SendAsync("tools/call", new { name = "lurp_get_symbol", arguments }, timeout);
            var result = response.GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
            var text = Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
            Assert.True(Encoding.UTF8.GetByteCount(text) <= cap);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var page = root.GetProperty("page");
            var items = root.GetProperty("items").EnumerateArray().ToList();
            pages++;
            Assert.True(items.Count >= 1, "a page must make progress");
            Assert.Equal(20, page.GetProperty("total").GetInt32());
            Assert.Equal(20 - (seen.Count + items.Count), page.GetProperty("remaining").GetInt32());
            Assert.Equal(items.Count, page.GetProperty("returned").GetInt32());
            var pageIds = items.Select(item => item.GetProperty("symbol_id").GetString()!).ToList();
            Assert.All(pageIds, id => Assert.DoesNotContain(id, seen));
            seen.AddRange(pageIds);
            var next = page.GetProperty("next_cursor").GetString();
            if (next is null)
            {
                Assert.Equal(0, page.GetProperty("remaining").GetInt32());
                Assert.Equal(JsonValueKind.Null, page.GetProperty("page_end").ValueKind);
                break;
            }
            Assert.Equal("size", page.GetProperty("page_end").GetString());
            Assert.NotEqual(cursor, next);
            cursor = next;
        }
        Assert.Equal(ids, seen);
        Assert.True(pages > 1);
        Assert.Equal(0, server.Close(5000));
    }

    [Fact]
    public async Task StaleCursor()
    {
        using var fixture = new ManyFixture();
        var snapshotA = await fixture.IndexAsync();
        string[] ids;
        using (var store = IntegrationTestBase.OpenStore(fixture.DbPath))
            ids = Enumerable.Range(1, 20).Select(i => ResolveId(store, snapshotA, $"M:BatchMany.C.M{i:D2}")).ToArray();

        await using var sessionA = McpSessionContext.Create([$"--solution={fixture.SolutionPath}", $"--output-dir={fixture.TestDir}"]);
        var first = JsonDocument.Parse(McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 2000 })));
        var cursor = first.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));

        var otherView = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "signature", ["max_bytes"] = 2000, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherView.ErrorCode);
        Assert.Contains("different request", otherView.Message, StringComparison.Ordinal);

        var otherList = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids[..^1], ["view"] = "summary", ["max_bytes"] = 2000, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherList.ErrorCode);
        Assert.Contains("different request", otherList.Message, StringComparison.Ordinal);

        var otherContext = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 2000, ["context_lines"] = 5, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherContext.ErrorCode);
        Assert.Contains("different request", otherContext.Message, StringComparison.Ordinal);

        var otherGenerated = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 2000, ["include_generated"] = true, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherGenerated.ErrorCode);
        Assert.Contains("different request", otherGenerated.Message, StringComparison.Ordinal);

        fixture.WriteFile("BatchMany", "Many.cs", ManyFixture.ManySource);
        fixture.WriteFile("BatchMany", "Extra.cs", "namespace BatchMany { public class Extra { public void X() {} } }\n");
        var snapshotB = await fixture.RunIncrementalIndexAsync();
        Assert.NotEqual(snapshotA, snapshotB);
        await using var sessionB = McpSessionContext.Create([$"--solution={fixture.SolutionPath}", $"--output-dir={fixture.TestDir}"]);
        var otherSnapshot = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionB, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 2000, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherSnapshot.ErrorCode);
        Assert.Contains(snapshotA, otherSnapshot.Message, StringComparison.Ordinal);
        Assert.Contains(snapshotB, otherSnapshot.Message, StringComparison.Ordinal);
        Assert.EndsWith("Omit cursor to start again on this snapshot.", otherSnapshot.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validation()
    {
        await IndexAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        string[] singleId = ["BatchProj.Foo.Bar"];
        var both = Assert.Throws<McpProtocolException>(() => McpToolText.Of(CallDirect(session, new() { ["symbol"] = "BatchProj.Foo.Bar", ["symbols"] = singleId })));
        Assert.Equal(McpErrorCode.InvalidParams, both.ErrorCode);
        Assert.Contains("symbol", both.Message, StringComparison.Ordinal);
        Assert.Contains("symbols", both.Message, StringComparison.Ordinal);

        Assert.Equal("Provide exactly one of symbol, symbols, or file.", both.Message);

        var neither = Assert.Throws<McpProtocolException>(() => McpToolText.Of(CallDirect(session, new())));
        Assert.Equal(McpErrorCode.InvalidParams, neither.ErrorCode);
        Assert.Equal("Provide exactly one of symbol, symbols, or file.", neither.Message);

        var empty = Assert.Throws<McpProtocolException>(() => McpToolText.Of(CallDirect(session, new() { ["symbols"] = Array.Empty<string>() })));
        Assert.Equal(McpErrorCode.InvalidParams, empty.ErrorCode);

        var emptySymbol = Assert.Throws<McpProtocolException>(() => McpToolText.Of(CallDirect(session, new() { ["symbol"] = "", ["symbols"] = singleId })));
        Assert.Equal(McpErrorCode.InvalidParams, emptySymbol.ErrorCode);
        Assert.Contains("symbol", emptySymbol.Message, StringComparison.Ordinal);

        var tooMany = Assert.Throws<McpProtocolException>(() => McpToolText.Of(CallDirect(session, new() { ["symbols"] = Enumerable.Repeat("BatchProj.Foo.Bar", 51).ToArray() })));
        Assert.Equal(McpErrorCode.InvalidParams, tooMany.ErrorCode);
        Assert.Contains("50", tooMany.Message, StringComparison.Ordinal);

        var fifty = Enumerable.Repeat("BatchProj.Foo.Bar", 50).ToArray();
        using (var atLimit = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new() { ["symbols"] = fifty }))))
        {
            var item = Assert.Single(atLimit.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(50, item.GetProperty("requested").GetArrayLength());
        }

        var one = McpToolText.Of(CallDirect(session, new() { ["symbols"] = singleId }));
        using var doc = JsonDocument.Parse(one);
        Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("BatchProj.Foo.Bar", doc.RootElement.GetProperty("items")[0].GetProperty("requested")[0].GetString());

        var singleUnknown = Assert.Throws<McpProtocolException>(() => McpToolText.Of(CallDirect(session, new() { ["symbol"] = "BatchProj.NoSuch" })));
        Assert.Equal(McpErrorCode.InvalidParams, singleUnknown.ErrorCode);
        Assert.Contains("not found in snapshot", singleUnknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratedOnlyFollowsIncludeGenerated()
    {
        CreateProject("BatchGen", new Dictionary<string, string>
        {
            ["Foo.cs"] = "namespace BatchGen { public class Foo { public void Bar() {} } }\n",
            ["Gen.g.cs"] = "namespace BatchGen { public class GenOnly { public void Run() {} } }\n"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM declarations d JOIN snapshot_declarations sd ON sd.declaration_id = d.declaration_id WHERE sd.snapshot_id = @s AND d.symbol_id LIKE 'T:BatchGen.GenOnly|%' AND d.is_generated = 1;",
            ("@s", snapshot)));
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        string[] requested = ["BatchGen.GenOnly", "BatchGen.Foo.Bar"];

        using (var off = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new() { ["symbols"] = requested }))))
        {
            var items = off.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.Equal("BatchGen.GenOnly", items[0].GetProperty("requested")[0].GetString());
            Assert.Contains("not found in snapshot", items[0].GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.False(items[0].TryGetProperty("symbol_id", out _));
            Assert.StartsWith("M:BatchGen.Foo.Bar|", items[1].GetProperty("symbol_id").GetString(), StringComparison.Ordinal);
        }

        using (var on = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new() { ["symbols"] = requested, ["include_generated"] = true }))))
        {
            var items = on.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.StartsWith("T:BatchGen.GenOnly|", items[0].GetProperty("symbol_id").GetString(), StringComparison.Ordinal);
            var location = Assert.Single(items[0].GetProperty("locations").EnumerateArray());
            Assert.Equal("src/BatchGen/Gen.g.cs", location.GetProperty("document_path").GetString());
            Assert.True(location.GetProperty("is_generated").GetBoolean());
            Assert.StartsWith("M:BatchGen.Foo.Bar|", items[1].GetProperty("symbol_id").GetString(), StringComparison.Ordinal);
        }
    }

    private static readonly string[] StaleOne = ["BatchProj.Foo.Bar"];
    private static readonly string[] StaleTwo = ["BatchProj.Foo.Bar", "BatchProj.Foo.Small"];
    private static readonly string[] Pre3bRequest = ["T:C1|asm", "global::C1", "T:NoSuch|asm"];

    [Fact]
    public async Task StaleTree()
    {
        var snapshot = await IndexAsync();
        await using (var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]))
        {
            using var fresh = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new() { ["symbols"] = StaleOne })));
            Assert.Equal("fresh", fresh.RootElement.GetProperty("freshness").GetProperty("state").GetString());
        }

        WriteFile("BatchProj", "Foo.cs", FooSource + "\n// edited\n");
        Touch(Path.Combine(TestDir, "src", "BatchProj", "Foo.cs"));

        await using (var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]))
        {
            using var stale = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new() { ["symbols"] = StaleTwo })));
            Assert.Equal(snapshot, stale.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal("stale", stale.RootElement.GetProperty("freshness").GetProperty("state").GetString());
            var items = stale.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.All(items, item => Assert.False(item.TryGetProperty("error", out _)));
        }
    }

    [Fact]
    public async Task Pre3bSnapshot()
    {
        var seeded = Path.Combine(TestDir, "index.db");
        Storage60PlanTests.CreateSeededDatabase(seeded, 60);
        using (var connection = TestDatabase.Open(seeded))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                PRAGMA foreign_keys = OFF;
                CREATE TEMP TABLE id_map AS SELECT symbol_id AS old_id, doc_comment_id || '|' || assembly_identity AS new_id FROM symbols;
                UPDATE snapshot_symbols SET symbol_id = (SELECT new_id FROM id_map WHERE old_id = snapshot_symbols.symbol_id);
                UPDATE declarations SET symbol_id = (SELECT new_id FROM id_map WHERE old_id = declarations.symbol_id);
                UPDATE edges SET source_symbol_id = (SELECT new_id FROM id_map WHERE old_id = edges.source_symbol_id),
                                 target_symbol_id = (SELECT new_id FROM id_map WHERE old_id = edges.target_symbol_id);
                UPDATE annotations SET symbol_id = (SELECT new_id FROM id_map WHERE old_id = annotations.symbol_id);
                UPDATE declarations SET full_start = 0, full_end = 5;
                UPDATE symbols SET symbol_id = doc_comment_id || '|' || assembly_identity;
                """;
            command.ExecuteNonQuery();
        }
        Assert.Equal(60L, Sql<long>("SELECT MAX(version) FROM schema_metadata;"));
        new MigrationRunner(seeded).RunMigrations();
        Assert.Equal(62L, Sql<long>("SELECT MAX(version) FROM schema_metadata;"));

        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"]);
        using var document = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new()
        {
            ["symbols"] = Pre3bRequest,
            ["snapshot_id"] = "s10"
        })));
        var root = document.RootElement;
        Assert.Equal("s10", root.GetProperty("snapshot_id").GetString());
        var items = root.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("T:C1|asm", items[0].GetProperty("symbol_id").GetString());
        Assert.Equal(["T:C1|asm", "global::C1"], items[0].GetProperty("requested").EnumerateArray().Select(static value => value.GetString()!).ToArray());
        var location = Assert.Single(items[0].GetProperty("locations").EnumerateArray());
        Assert.Equal(("src/doc-2.cs", 1), (location.GetProperty("document_path").GetString(), location.GetProperty("start_line").GetInt32()));
        Assert.Equal("T:NoSuch|asm", items[1].GetProperty("requested")[0].GetString());
        Assert.True(items[1].TryGetProperty("error", out _));
        var page = root.GetProperty("page");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
    }

    private static StatementTerms.Terms GetSymbolTerms(int count) =>
        new(0, 2, 2, count, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 5, 0, 0, 11 + count, 0, 1, 0);

    [Fact]
    public async Task Statements()
    {
        using (var connection = OpenDbConnection())
            McpStatementProbe.AssertZeroWindow(connection);
        using var fixture = new ManyFixture();
        var snapshot = await fixture.IndexAsync();
        string[] ids;
        using (var store = IntegrationTestBase.OpenStore(fixture.DbPath))
            ids = Enumerable.Range(1, 20).Select(i => ResolveId(store, snapshot, $"M:BatchMany.C.M{i:D2}")).ToArray();
        var assembly = AssemblyOf(ids[0]);
        var sessionArgs = McpStatementProbe.SessionArgs(fixture.SolutionPath, fixture.TestDir);
        const string symbolInfosSql = "COUNT(sdecl.declaration_id) AS decl_count";
        const string partsSql = "SELECT d.symbol_id, d.document_version_id, doc.relative_path";
        const string annotationsSql = "SELECT annotation_id, symbol_id, kind, value, document_path FROM";

        var singleArgs = new Dictionary<string, object?> { ["symbols"] = ids.Take(1).ToArray(), ["view"] = "source" };
        var manyArgs = new Dictionary<string, object?> { ["symbols"] = ids, ["view"] = "source" };
        TracedCall one, twenty;
        using (var probe = new McpStatementProbe(sessionArgs))
        {
            one = probe.Trace("lurp_get_symbol", singleArgs);
            twenty = probe.Trace("lurp_get_symbol", manyArgs);
        }

        void AssertTrace(TracedCall traced, int count, string[] expectedIds)
        {
            var terms = StatementTerms.Classify(traced.Statements);
            var expected = GetSymbolTerms(count);
            Assert.True(expected == terms, $"Expected {expected} actual {terms}\n{StatementTerms.Describe(traced.Statements)}");
            Assert.Equal(0, terms.Unknown);
            Assert.Contains(traced.Statements,
                sql => sql.Contains("SELECT snapshot_id FROM snapshots WHERE status = 'complete'", StringComparison.Ordinal));
            Assert.DoesNotContain(traced.Statements, sql => sql.Contains(symbolInfosSql, StringComparison.Ordinal) && sql.Contains("GROUP BY s.symbol_id", StringComparison.Ordinal));
            Assert.Single(traced.Statements, sql => sql.Contains(partsSql, StringComparison.Ordinal) && sql.Contains("dv.content, dv.line_starts", StringComparison.Ordinal));
            Assert.Single(traced.Statements, sql => sql.Contains(annotationsSql, StringComparison.Ordinal) && sql.Contains("symbol_id IN (SELECT value FROM json_each(", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(traced.Payload);
            var root = document.RootElement;
            var items = root.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(count, items.Count);
            var requested = items.Select(item => item.GetProperty("requested")[0].GetString()!).ToArray();
            Assert.Equal(expectedIds, requested);
            Assert.Equal(requested, items.Select(item => item.GetProperty("symbol_id").GetString()!).ToArray());
        }

        AssertTrace(one, 1, ids.Take(1).ToArray());
        AssertTrace(twenty, 20, ids);
        await McpStatementProbe.AssertMcpParityAsync("lurp_get_symbol", sessionArgs, singleArgs, one.Payload);
        await McpStatementProbe.AssertMcpParityAsync("lurp_get_symbol", sessionArgs, manyArgs, twenty.Payload);

        var unrelatedIds = Enumerable.Range(0, 4001).Select(index => SyntheticId("Unrelated", index, assembly)).ToList();
        fixture.InsertSyntheticSymbols(snapshot, unrelatedIds, assembly);
        AnnotationSeed.InsertAnnotations(fixture.DbPath, snapshot, 1,
            unrelatedIds.Select(static id => (id, "note", "unrelated", (string?)null)).ToList());
        Assert.Equal(4001L, fixture.Sql<long>(
            "SELECT COUNT(*) FROM annotations WHERE snapshot_id = @s;", ("@s", snapshot)));

        TracedCall afterOne, afterTwenty;
        using (var probe = new McpStatementProbe(sessionArgs))
        {
            afterOne = probe.Trace("lurp_get_symbol", singleArgs);
            afterTwenty = probe.Trace("lurp_get_symbol", manyArgs);
        }
        AssertTrace(afterOne, 1, ids.Take(1).ToArray());
        AssertTrace(afterTwenty, 20, ids);
        Assert.Equal(one.Statements.Count, afterOne.Statements.Count);
        Assert.Equal(twenty.Statements.Count, afterTwenty.Statements.Count);
        Assert.Equal(one.Statements.Count + 19, twenty.Statements.Count);
        Assert.Equal(StatementTerms.Normalize(one.Statements), StatementTerms.Normalize(afterOne.Statements));
        Assert.Equal(StatementTerms.Normalize(twenty.Statements), StatementTerms.Normalize(afterTwenty.Statements));
        await McpStatementProbe.AssertMcpParityAsync("lurp_get_symbol", sessionArgs, singleArgs, afterOne.Payload);
        await McpStatementProbe.AssertMcpParityAsync("lurp_get_symbol", sessionArgs, manyArgs, afterTwenty.Payload);
    }

    [Fact]
    public async Task StaleCursorSkipsBatchReads()
    {
        using var fixture = new ManyFixture();
        var snapshot = await fixture.IndexAsync();
        string[] ids;
        using (var store = IntegrationTestBase.OpenStore(fixture.DbPath))
            ids = Enumerable.Range(1, 20).Select(i => ResolveId(store, snapshot, $"M:BatchMany.C.M{i:D2}")).ToArray();
        await using var session = McpSessionContext.Create([$"--solution={fixture.SolutionPath}", $"--output-dir={fixture.TestDir}"]);
        var first = JsonDocument.Parse(McpToolText.Of(CallDirect(session, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 2000 })));
        var cursor = first.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));

        var lease = session.OpenReadStore();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(lease));
        trace.Start();
        lease.Dispose();
        var ex = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(session, new() { ["symbols"] = ids, ["view"] = "signature", ["max_bytes"] = 2000, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        var statements = trace.Statements.ToList();
        Assert.DoesNotContain(statements, sql => sql.Contains("FROM annotations", StringComparison.Ordinal));
        Assert.DoesNotContain(statements, sql => sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal));
        Assert.DoesNotContain(statements, sql => sql.Contains("dv.content, dv.line_starts", StringComparison.Ordinal));
    }

}
