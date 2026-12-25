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
using Lurp.Tests.Mcp;
using static Lurp.Tests.Mcp.McpReplyReader;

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

    private static async Task<string> CallTextAsync(string outputDir, object arguments)
    {
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={outputDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("batch-test", timeout);
        var response = await server.Client.SendAsync("tools/call", new { name = "lurp_get_symbol", arguments }, timeout);
        Assert.False(response.TryGetProperty("error", out var protocolError), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        var text = McpToolText.FromStdioResult(result);
        Assert.Equal(0, server.Close(5000));
        return text;
    }

    private static async Task<McpReplyReader.GetSymbolFacts> CallAsync(string outputDir, object arguments) =>
        McpReplyReader.ReadSymbol(await CallTextAsync(outputDir, arguments));

    [Fact]
    public async Task BatchErrorKeepsAllAliases()
    {
        CreateProject("BatchErr", new Dictionary<string, string>
        {
            ["I.cs"] = "namespace BatchErr { public interface IEmpty { void Run(); } }"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        string runId;
        using (var store = OpenStore(DbPath))
            runId = ResolveId(store, snapshot, "M:BatchErr.IEmpty.Run");
        var docId = runId.Split('|')[0];
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var result = ReadSymbol(CallDirect(
            session,
            new() { ["symbols"] = new[] { docId, runId }, ["view"] = "body" }));
        var item = Assert.Single(result.Items);
        Assert.True(item.IsError);
        Assert.Equal([docId, runId], item.Requested);
        Assert.Equal($"Source not found for symbol '{runId}' with view 'body'.", item.Error);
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

        const int cap = 1500;
        var text = await CallTextAsync(TestDir, new
        {
            symbols = new[] { barDocId, "BatchProj.Foo.Bar", "BatchProj.NoSuch", "BatchProj.Amb.Run", largeDocId },
            view = "source",
            max_bytes = cap
        });
        var root = ReadSymbol(text);
        Assert.Equal(snapshot, root.SnapshotId);
        Assert.True(root.IsActive);
        var items = root.Items;
        Assert.Equal(4, items.Length);

        Assert.Equal(barDocId, items[0].SymbolId);
        Assert.Equal([barDocId, "BatchProj.Foo.Bar"], items[0].Requested);
        Assert.Equal("public void Bar() {}", items[0].SourceText);
        Assert.False(items[0].SourceTruncated);

        Assert.Equal(["BatchProj.NoSuch"], items[1].Requested);
        Assert.Equal($"Symbol 'BatchProj.NoSuch' not found in snapshot '{snapshot}'. {HandlerBootstrap.AcceptedSymbolFormsText}",
            items[1].Error);
        Assert.True(items[1].IsError);
        Assert.Equal(string.Empty, items[1].SymbolId);
        Assert.Null(items[1].SourceText);

        Assert.Equal(["BatchProj.Amb.Run"], items[2].Requested);
        Assert.Contains("matches 2 symbols", items[2].Error, StringComparison.Ordinal);
        Assert.True(items[2].IsError);

        Assert.Equal(largeDocId, items[3].SymbolId);
        Assert.True(items[3].SourceTruncated);
        var continuation = items[3].Continue!;
        Assert.Equal("lurp_get_symbol", continuation.Tool);
        Assert.Equal("src/BatchProj/Foo.cs", continuation.RawArgs["file"]);
        var nextLine = int.Parse(continuation.RawArgs["start_line"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(nextLine, 8, 15);
        var cutSource = items[3].SourceText!;
        Assert.StartsWith(cutSource, LargeBody, StringComparison.Ordinal);

        var page = root.Page!;
        Assert.Equal(4, page.Returned);
        Assert.Equal(4, page.Total);
        Assert.True(page.Remaining is null or 0);
        Assert.Null(page.NextCursor);
        Assert.Null(page.PageEnd);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= cap);

        var resumed = ReadSourceFacts(await CallTextAsync(TestDir, new
        {
            file = continuation.RawArgs["file"],
            start_line = int.Parse(continuation.RawArgs["start_line"], System.Globalization.CultureInfo.InvariantCulture)
        }));
        Assert.Contains("return a + b + c + d + e + f + g + h;", resumed.SourceText, StringComparison.Ordinal);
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
            var batch = ReadSymbol(CallDirect(session, new() { ["symbols"] = new[] { barId }, ["view"] = view }));
            var single = ReadSymbol(CallDirect(session, new() { ["symbol"] = barId, ["view"] = view }));
            Assert.Equal(snapshot, batch.SnapshotId);
            Assert.NotEmpty(batch.FreshnessState);
            Assert.True(batch.IsActive);
            var batchItem = Assert.Single(batch.Items);
            var singleItem = Assert.Single(single.Items);
            Assert.Equal([barId], batchItem.Requested);
            Assert.Equal(singleItem.SymbolId, batchItem.SymbolId);
            Assert.Equal(singleItem.Kind, batchItem.Kind);
            Assert.Equal(singleItem.FullyQualifiedName, batchItem.FullyQualifiedName);
            Assert.Equal(singleItem.Project, batchItem.Project);
            Assert.Equal(singleItem.DeclarationCount, batchItem.DeclarationCount);
            Assert.Equal(singleItem.IsPartial, batchItem.IsPartial);
            Assert.Equal(singleItem.Locations, batchItem.Locations);
            Assert.Equal(singleItem.Signature, batchItem.Signature);
            Assert.Equal(singleItem.Meta.Count, batchItem.Meta.Count);
            foreach (var pair in singleItem.Meta)
                Assert.Equal(pair.Value, batchItem.Meta[pair.Key]);
            Assert.Equal(singleItem.Annotations, batchItem.Annotations);
            Assert.Equal(singleItem.SourceText, batchItem.SourceText);
            Assert.Equal(singleItem.SourceTruncated, batchItem.SourceTruncated);
            var expectedItem = expected[view]!.AsObject();
            Assert.Equal(McpReplyReader.CompactId(expectedItem["symbol_id"]!.GetValue<string>()), batchItem.SymbolId);
            Assert.Equal(expectedItem["kind"]!.GetValue<string>(), batchItem.Kind);
            Assert.Equal(McpReplyReader.StripGlobal(expectedItem["fully_qualified_name"]!.GetValue<string>()), batchItem.FullyQualifiedName);
            Assert.Equal(expectedItem["declaration_count"]!.GetValue<int>(), batchItem.DeclarationCount);
            Assert.Equal(expectedItem["is_partial"]!.GetValue<bool>(), batchItem.IsPartial);
            Assert.Equal(expectedItem["source"]?.GetValue<string>()?.TrimEnd('\n'), batchItem.SourceText);
            var page = batch.Page!;
            Assert.Equal(1, page.Returned);
            Assert.Equal(1, page.Total);
            Assert.True(page.Remaining is null or 0);
            Assert.Null(page.NextCursor);
            Assert.Null(page.PageEnd);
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
        const int cap = 700;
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
            var text = McpToolText.FromStdioResult(result);
            Assert.True(Encoding.UTF8.GetByteCount(text) <= cap);
            var root = ReadSymbol(text);
            var page = root.Page!;
            var items = root.Items;
            pages++;
            Assert.True(items.Length >= 1, "a page must make progress");
            Assert.Equal(20, page.Total);
            Assert.Equal(20 - (seen.Count + items.Length), page.Remaining ?? 0);
            Assert.Equal(items.Length, page.Returned);
            var pageIds = items.Select(item => item.SymbolId).ToList();
            Assert.All(pageIds, id => Assert.DoesNotContain(id, seen));
            seen.AddRange(pageIds);
            var next = page.NextCursor;
            if (next is null)
            {
                Assert.True(page.Remaining is null or 0);
                Assert.Null(page.PageEnd);
                break;
            }
            Assert.Equal("size", page.PageEnd);
            Assert.NotEqual(cursor, next);
            cursor = next;
        }
        Assert.Equal(ids.Select(McpReplyReader.CompactId), seen);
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
        var first = ReadSymbol(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 700 }));
        var cursor = first.Page!.NextCursor;
        Assert.False(string.IsNullOrEmpty(cursor));

        var otherView = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "signature", ["max_bytes"] = 700, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherView.ErrorCode);
        Assert.Contains("different request", otherView.Message, StringComparison.Ordinal);

        var otherList = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids[..^1], ["view"] = "summary", ["max_bytes"] = 700, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherList.ErrorCode);
        Assert.Contains("different request", otherList.Message, StringComparison.Ordinal);

        var otherContext = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 700, ["context_lines"] = 5, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherContext.ErrorCode);
        Assert.Contains("different request", otherContext.Message, StringComparison.Ordinal);

        var otherGenerated = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionA, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 700, ["include_generated"] = true, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, otherGenerated.ErrorCode);
        Assert.Contains("different request", otherGenerated.Message, StringComparison.Ordinal);

        fixture.WriteFile("BatchMany", "Many.cs", ManyFixture.ManySource);
        fixture.WriteFile("BatchMany", "Extra.cs", "namespace BatchMany { public class Extra { public void X() {} } }\n");
        var snapshotB = await fixture.RunIncrementalIndexAsync();
        Assert.NotEqual(snapshotA, snapshotB);
        await using var sessionB = McpSessionContext.Create([$"--solution={fixture.SolutionPath}", $"--output-dir={fixture.TestDir}"]);
        var otherSnapshot = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(sessionB, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 700, ["cursor"] = cursor })));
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
        {
            var atLimit = ReadSymbol(CallDirect(session, new() { ["symbols"] = fifty }));
            var item = Assert.Single(atLimit.Items);
            Assert.Equal(50, item.Requested.Length);
        }

        {
            var one = ReadSymbol(CallDirect(session, new() { ["symbols"] = singleId }));
            var item = Assert.Single(one.Items);
            Assert.Equal("BatchProj.Foo.Bar", item.Requested[0]);
        }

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

        {
            var off = ReadSymbol(CallDirect(session, new() { ["symbols"] = requested }));
            var items = off.Items;
            Assert.Equal(2, items.Length);
            Assert.Equal("BatchGen.GenOnly", items[0].Requested[0]);
            Assert.Contains("not found in snapshot", items[0].Error, StringComparison.Ordinal);
            Assert.True(items[0].IsError);
            Assert.Equal("M:BatchGen.Foo.Bar", items[1].SymbolId);
        }

        {
            var on = ReadSymbol(CallDirect(session, new() { ["symbols"] = requested, ["include_generated"] = true }));
            var items = on.Items;
            Assert.Equal(2, items.Length);
            Assert.Equal("T:BatchGen.GenOnly", items[0].SymbolId);
            var location = Assert.Single(items[0].Locations);
            Assert.Equal("src/BatchGen/Gen.g.cs", location.DocumentPath);
            Assert.True(location.IsGenerated);
            Assert.Equal("M:BatchGen.Foo.Bar", items[1].SymbolId);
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
            var fresh = ReadSymbol(CallDirect(session, new() { ["symbols"] = StaleOne }));
            Assert.Equal("fresh", fresh.FreshnessState);
        }

        WriteFile("BatchProj", "Foo.cs", FooSource + "\n// edited\n");
        Touch(Path.Combine(TestDir, "src", "BatchProj", "Foo.cs"));

        await using (var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]))
        {
            var stale = ReadSymbol(CallDirect(session, new() { ["symbols"] = StaleTwo }));
            Assert.Equal(snapshot, stale.SnapshotId);
            Assert.Equal("stale", stale.FreshnessState);
            Assert.Equal(2, stale.Items.Length);
            Assert.All(stale.Items, item => Assert.False(item.IsError));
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
        var root = ReadSymbol(CallDirect(session, new()
        {
            ["symbols"] = Pre3bRequest,
            ["snapshot_id"] = "s10"
        }));
        Assert.Equal("s10", root.SnapshotId);
        var items = root.Items;
        Assert.Equal(2, items.Length);
        Assert.Equal(McpReplyReader.CompactId("T:C1|asm"), items[0].SymbolId);
        Assert.Equal(["T:C1|asm", "global::C1"], items[0].Requested);
        var location = Assert.Single(items[0].Locations);
        Assert.Equal(("src/doc-2.cs", 1), (location.DocumentPath, location.StartLine));
        Assert.Equal("T:NoSuch|asm", items[1].Requested[0]);
        Assert.True(items[1].IsError);
        var page = root.Page!;
        Assert.Equal(2, page.Total);
        Assert.Null(page.NextCursor);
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
            var root = ReadSymbol(traced.Payload);
            var items = root.Items;
            Assert.Equal(count, items.Length);
            var requested = items.Select(item => item.Requested[0]).ToArray();
            Assert.Equal(expectedIds, requested);
            Assert.Equal(requested.Select(McpReplyReader.CompactId), items.Select(item => item.SymbolId));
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
        var first = ReadSymbol(CallDirect(session, new() { ["symbols"] = ids, ["view"] = "summary", ["max_bytes"] = 700 }));
        var cursor = first.Page!.NextCursor;
        Assert.False(string.IsNullOrEmpty(cursor));

        var lease = session.OpenReadStore();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(lease));
        trace.Start();
        lease.Dispose();
        var ex = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(CallDirect(session, new() { ["symbols"] = ids, ["view"] = "signature", ["max_bytes"] = 700, ["cursor"] = cursor })));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        var statements = trace.Statements.ToList();
        Assert.DoesNotContain(statements, sql => sql.Contains("FROM annotations", StringComparison.Ordinal));
        Assert.DoesNotContain(statements, sql => sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal));
        Assert.DoesNotContain(statements, sql => sql.Contains("dv.content, dv.line_starts", StringComparison.Ordinal));
    }

}
