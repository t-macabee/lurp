using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class PageEnvelopeTests : IntegrationTestBase
{
    private const string ModelsPath = "src/EnvProj/Models.cs";
    private const string ModelsSource = """
        namespace EnvProj {
            public class Target { public void Hit() { } public void Miss() { } }
            public class CallerA { public void RunA() { new Target().Hit(); } }
            public class CallerB { public void RunB() { new Target().Hit(); } }
            internal static class DeadOne { internal static void Unused() { } }
            internal static class DeadTwo { internal static void Unused() { } }
        }
        """;
    private const string MoreSource = """
        namespace EnvProj {
            public class More {
                public void Alpha() { int unusedA = 1; }
                public void Beta() { int unusedB = 2; }
            }
        }
        """;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private static readonly string[] PageFields = ["next_cursor", "page_end", "remaining", "returned", "total"];
    private static readonly string[] SearchOracle = ["T:EnvProj.CallerA", "M:EnvProj.CallerA.RunA"];
    private static readonly string[] ImpactOracle = ["M:EnvProj.CallerA.RunA", "M:EnvProj.CallerB.RunB"];
    private static readonly string[] AnnotationOracle = ["v1", "v2", "v3"];
    private static readonly string[] CallsRelations = ["Calls"];
    private static readonly string[] ReadsRelations = ["Reads"];

    private sealed record Fixture(string SnapshotOne, string SnapshotTwo, string TargetId, string CallerAId, string CallerBId);

    private async Task<Fixture> IndexFixtureAsync()
    {
        CreateProject("EnvProj", new Dictionary<string, string>
        {
            ["Models.cs"] = ModelsSource,
            ["More.cs"] = MoreSource
        });
        var snapshotOne = await RunFullIndexAsync(DbPath);
        WriteFile("EnvProj", "More.cs", MoreSource + """

            namespace EnvProj {
                public class Added { public void NewMethod() { } }
            }
            """);
        var snapshotTwo = await RunIncrementalIndexAsync();
        var target = ResolveSymbolId(snapshotTwo, "global::EnvProj.Target.Hit");
        var callerA = ResolveSymbolId(snapshotTwo, "global::EnvProj.CallerA.RunA");
        var callerB = ResolveSymbolId(snapshotTwo, "global::EnvProj.CallerB.RunB");
        using var store = OpenStore(DbPath);
        store.SaveAnnotations(snapshotTwo,
        [
            new AnnotationRecord(target, "note", "v1"),
            new AnnotationRecord(target, "note", "v2"),
            new AnnotationRecord(target, "note", "v3")
        ]);
        Assert.NotEqual(snapshotOne, snapshotTwo);
        Assert.Equal(3, store.GetAnnotations(snapshotTwo, target).Count);
        return new Fixture(snapshotOne, snapshotTwo, target, callerA, callerB);
    }

    private McpServeProcess StartServer()
    {
        var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        server.Client.InitializeAsync("page-envelope", Timeout).GetAwaiter().GetResult();
        return server;
    }

    private static async Task<JsonElement> CallToolAsync(McpServeProcess server, string name, object arguments)
    {
        var result = await server.Client.CallToolAsync(name, arguments, Timeout);
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string ErrorText(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            return error.GetProperty("message").GetString() ?? error.ToString();
        if (response.TryGetProperty("result", out var result))
        {
            if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
                return result.GetProperty("content")[0].GetProperty("text").GetString() ?? result.ToString();
            return result.GetProperty("content")[0].GetProperty("text").GetString() ?? result.ToString();
        }
        return response.ToString();
    }

    private static void AssertPageShape(JsonElement page)
    {
        Assert.Equal(PageFields, page.EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(JsonValueKind.Number, page.GetProperty("returned").ValueKind);
        Assert.True(page.GetProperty("total").ValueKind is JsonValueKind.Number or JsonValueKind.Null);
        Assert.True(page.GetProperty("remaining").ValueKind is JsonValueKind.Number or JsonValueKind.Null);
        Assert.True(page.GetProperty("next_cursor").ValueKind is JsonValueKind.String or JsonValueKind.Null);
        Assert.True(page.GetProperty("page_end").ValueKind is JsonValueKind.String or JsonValueKind.Null);
    }

    private sealed record WalkCase(
        string Name,
        string Tool,
        Dictionary<string, object?> Arguments,
        Func<JsonElement, JsonElement> Page,
        Func<JsonElement, int> ItemCount,
        Func<JsonElement, IEnumerable<string>> ItemKeys,
        int? ExpectedTotal,
        Action<JsonElement, int>? PageCheck = null);

    private static async Task<List<JsonElement>> WalkAsync(McpServeProcess server, WalkCase walkCase)
    {
        var pages = new List<JsonElement>();
        var keys = new List<string>();
        string? cursor = null;
        var running = 0;
        var finished = false;
        for (var guard = 0; guard < 100; guard++)
        {
            var arguments = new Dictionary<string, object?>(walkCase.Arguments);
            if (cursor != null)
                arguments["cursor"] = cursor;
            var root = await CallToolAsync(server, walkCase.Tool, arguments);
            var page = walkCase.Page(root);
            AssertPageShape(page);
            var returned = page.GetProperty("returned").GetInt32();
            Assert.Equal(walkCase.ItemCount(root), returned);
            running += returned;
            var totalKind = page.GetProperty("total").ValueKind;
            if (totalKind == JsonValueKind.Null)
            {
                Assert.Equal(JsonValueKind.Null, page.GetProperty("remaining").ValueKind);
            }
            else
            {
                var total = page.GetProperty("total").GetInt32();
                if (walkCase.ExpectedTotal is { } expectedTotal)
                    Assert.Equal(expectedTotal, total);
                Assert.Equal(Math.Max(0, total - running), page.GetProperty("remaining").GetInt32());
            }
            walkCase.PageCheck?.Invoke(root, pages.Count);
            keys.AddRange(walkCase.ItemKeys(root));
            cursor = page.GetProperty("next_cursor").GetString();
            pages.Add(root);
            if (cursor is null)
            {
                Assert.Equal(JsonValueKind.Null, page.GetProperty("page_end").ValueKind);
                if (totalKind != JsonValueKind.Null)
                    Assert.Equal(0, page.GetProperty("remaining").GetInt32());
                finished = true;
                break;
            }
            Assert.Equal("limit", page.GetProperty("page_end").GetString());
        }
        Assert.True(finished, $"{walkCase.Name}: the cursor did not end within 100 pages.");
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        return pages;
    }

    private static int RawCount(string dbPath, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task EveryPagedToolHasPage()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = $"src/EnvProj/Models.cs";
        using var server = StartServer();

        var cases = new (string Name, string Tool, object Arguments, string? TierPage, string? OutlinePage, string[] OldFields)[]
        {
            ("grep", "lurp_grep", new { query = "Hit", limit = 1 }, null, null, ["match_count", "next_cursor"]),
            ("diagnostics", "lurp_diagnostics", new { limit = 1 }, null, null, ["diagnostic_count", "next_cursor"]),
            ("annotations", "lurp_get_annotations", new { limit = 1 }, null, null, ["annotation_count", "next_cursor"]),
            ("outline", "lurp_outline", new { document = documentPath, limit = 1 }, null, null, ["declaration_count", "next_cursor"]),
            ("diff", "lurp_diff", new { from_snapshot = fixture.SnapshotOne, to_snapshot = fixture.SnapshotTwo, limit = 1 }, null, null, ["change_count", "next_cursor"]),
            ("dead_candidates", "lurp_dead_candidates", new { limit = 1 }, null, null, ["candidate_count", "next_cursor", "page_end"]),
            ("search", "lurp_search", new { query = "CallerA", type = "symbol", limit = 1 }, null, null, ["next_cursor", "truncated"]),
            ("impact", "lurp_impact", new { symbol = fixture.TargetId, direction = "upstream", limit = 1 }, null, null, ["offset", "symbol_count_total", "truncated"]),
            ("query", "lurp_query", new { symbol = fixture.TargetId, direction = "incoming", limit = 1 }, null, null, ["next_cursor", "page_end"]),
            ("get_source", "lurp_get_source", new { document = documentPath, outline = true }, null, "outline_page", ["outline_next_cursor", "outline_declaration_count"]),
            ("context_tier", "lurp_context", new { symbol = fixture.TargetId, tier = "direct_callers", tier_limit = 1 }, "tier_page", null, ["total_items", "offset", "next_cursor", "page_end"])
        };

        var missing = new List<string>();
        foreach (var item in cases)
        {
            var root = await CallToolAsync(server, item.Tool, item.Arguments);
            JsonElement? page = null;
            if (item.TierPage != null)
            {
                if (root.TryGetProperty(item.TierPage, out var tierPage) && tierPage.TryGetProperty("page", out var tierEnvelope))
                    page = tierEnvelope;
            }
            else if (item.OutlinePage != null)
            {
                if (root.TryGetProperty(item.OutlinePage, out var outlineEnvelope))
                    page = outlineEnvelope;
            }
            else if (root.TryGetProperty("page", out var rootEnvelope))
            {
                page = rootEnvelope;
            }
            if (page is null || page.Value.ValueKind != JsonValueKind.Object)
            {
                missing.Add(item.Name);
                continue;
            }
            AssertPageShape(page.Value);
            var scoped = item.TierPage != null ? root.GetProperty("tier_page") : root;
            foreach (var oldField in item.OldFields)
            {
                if (item.Name == "context_tier")
                    Assert.False(scoped.TryGetProperty(oldField, out _), $"{item.Name}: tier_page still has {oldField}.");
                else
                    Assert.False(scoped.TryGetProperty(oldField, out _), $"{item.Name}: root still has {oldField}.");
            }
            Assert.True(page.Value.GetProperty("returned").GetInt32() >= 1, $"{item.Name}: first page is empty.");
        }
        Assert.True(missing.Count == 0, "Missing page envelope on: " + string.Join(", ", missing));
    }

    [Fact]
    public async Task WalkToEnd()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = "src/EnvProj/Models.cs";
        using var server = StartServer();

        var diagnosticsOracle = RawCount(DbPath,
            "SELECT COUNT(*) FROM diagnostics WHERE snapshot_id = @snapshot AND severity <> 'Hidden'",
            ("@snapshot", fixture.SnapshotTwo));
        Assert.True(diagnosticsOracle >= 2, $"Fixture produced {diagnosticsOracle} diagnostics.");
        var outlineOracle = RawCount(DbPath, """
            SELECT COUNT(DISTINCT d.symbol_id)
            FROM declarations d
            JOIN snapshot_declarations sdecl ON sdecl.declaration_id = d.declaration_id
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sdecl.snapshot_id = @snapshot AND doc.relative_path = @path AND COALESCE(d.is_generated, 0) = 0
            """, ("@snapshot", fixture.SnapshotTwo), ("@path", documentPath));
        Assert.True(outlineOracle >= 2, $"Fixture outline has {outlineOracle} declarations.");
        var diffOracle = RawCount(DbPath,
            "SELECT COUNT(*) FROM semantic_changes WHERE from_snapshot_id = @from AND to_snapshot_id = @to",
            ("@from", fixture.SnapshotOne), ("@to", fixture.SnapshotTwo));
        Assert.True(diffOracle >= 2, $"Fixture diff has {diffOracle} changes.");
        var grepOracle = CountOccurrences(ModelsSource, "Hit") + CountOccurrences(MoreSource, "Hit");
        Assert.Equal(3, grepOracle);

        var walkCases = new[]
        {
            new WalkCase("grep", "lurp_grep", new() { ["query"] = "Hit", ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("results").GetArrayLength(),
                static root => root.GetProperty("results").EnumerateArray().Select(static row =>
                    $"{row.GetProperty("document_path").GetString()}:{row.GetProperty("start_line").GetInt32()}:{row.GetProperty("start_column").GetInt32()}"),
                grepOracle),
            new WalkCase("diagnostics", "lurp_diagnostics", new() { ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("diagnostics").GetArrayLength(),
                static root => root.GetProperty("diagnostics").EnumerateArray().Select(static row => row.GetRawText()),
                diagnosticsOracle),
            new WalkCase("annotations", "lurp_get_annotations", new() { ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("annotations").GetArrayLength(),
                static root => root.GetProperty("annotations").EnumerateArray().Select(static row =>
                    $"{row.GetProperty("annotation_id").GetInt64()}:{row.GetProperty("value").GetString()}"),
                3),
            new WalkCase("outline", "lurp_outline", new() { ["document"] = documentPath, ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("declarations").GetArrayLength(),
                static root => root.GetProperty("declarations").EnumerateArray().Select(static row =>
                    row.GetProperty("symbol_id").GetString()!),
                outlineOracle),
            new WalkCase("diff", "lurp_diff", new() { ["from_snapshot"] = fixture.SnapshotOne, ["to_snapshot"] = fixture.SnapshotTwo, ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("changes").GetArrayLength(),
                static root => root.GetProperty("changes").EnumerateArray().Select(static row =>
                    row.GetProperty("change_id").GetString()!),
                diffOracle),
            new WalkCase("dead_candidates", "lurp_dead_candidates", new() { ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("candidates").GetArrayLength(),
                static root => root.GetProperty("candidates").EnumerateArray().Select(static row =>
                    row.GetProperty("symbol_id").GetString()!),
                4),
            new WalkCase("search", "lurp_search", new() { ["query"] = "CallerA", ["type"] = "symbol", ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("results").GetArrayLength(),
                static root => root.GetProperty("results").EnumerateArray().Select(static row =>
                    row.GetProperty("symbol_id").GetString()!),
                null),
            new WalkCase("impact", "lurp_impact", new() { ["symbol"] = fixture.TargetId, ["direction"] = "upstream", ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("symbols").GetArrayLength(),
                static root => root.GetProperty("symbols").EnumerateArray().Select(static row =>
                    row.GetProperty("symbol_id").GetString()!),
                2),
            new WalkCase("query", "lurp_query", new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["limit"] = 1 },
                static root => root.GetProperty("page"),
                static root => root.GetProperty("rows").GetArrayLength(),
                static root => root.GetProperty("rows").EnumerateArray().Select(static row =>
                    $"{row.GetProperty("direction").GetString()}:{row.GetProperty("relation").GetString()}:{row.GetProperty("relationship_source_id").GetString()}:{row.GetProperty("relationship_target_id").GetString()}"),
                2),
            new WalkCase("context_tier", "lurp_context", new() { ["symbol"] = fixture.TargetId, ["tier"] = "direct_callers", ["tier_limit"] = 1 },
                static root => root.GetProperty("tier_page").GetProperty("page"),
                static root => root.GetProperty("tier_page").GetProperty("items").GetArrayLength(),
                static root => root.GetProperty("tier_page").GetProperty("items").EnumerateArray().Select(static row =>
                    row.GetProperty("symbol_id").GetString()!),
                2)
        };

        foreach (var walkCase in walkCases)
        {
            var pages = await WalkAsync(server, walkCase);
            Assert.True(pages.Count >= 2, $"{walkCase.Name}: expected multiple pages.");
            var keys = pages.SelectMany(walkCase.ItemKeys).ToList();
            if (walkCase.Name == "search")
                Assert.Equal(
                    SearchOracle.Order(StringComparer.Ordinal),
                    keys.Select(SymbolId.DocCommentIdOf).Order(StringComparer.Ordinal));
            if (walkCase.Name == "impact")
                Assert.Equal(
                    ImpactOracle.Order(StringComparer.Ordinal),
                    keys.Select(SymbolId.DocCommentIdOf).Order(StringComparer.Ordinal));
            if (walkCase.Name == "annotations")
                Assert.Equal(AnnotationOracle, keys.Select(static key => key.Split(':')[1]).OrderBy(static value => value, StringComparer.Ordinal));
            if (walkCase.Name == "dead_candidates")
            {
                var deadTotal = pages[0].GetProperty("dead_count").GetInt32()
                                + pages[0].GetProperty("uncertain_count").GetInt32()
                                + pages[0].GetProperty("unresolved_count").GetInt32();
                Assert.Equal(deadTotal, pages[0].GetProperty("page").GetProperty("total").GetInt32());
            }
        }

        var outlinePage = await CallToolAsync(server, "lurp_get_source", new { document = documentPath, outline = true });
        var outlineEnvelope = outlinePage.GetProperty("outline_page");
        AssertPageShape(outlineEnvelope);
        Assert.Equal(outlinePage.GetProperty("outline").GetArrayLength(), outlineEnvelope.GetProperty("returned").GetInt32());
        Assert.Equal(outlineOracle, outlineEnvelope.GetProperty("total").GetInt32());
        Assert.Equal(0, outlineEnvelope.GetProperty("remaining").GetInt32());
        Assert.Equal(JsonValueKind.Null, outlineEnvelope.GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, outlineEnvelope.GetProperty("page_end").ValueKind);

        var overflow = await CallToolAsync(server, "lurp_search", new { query = "Caller", type = "all", limit = 1 });
        Assert.Equal("limit", overflow.GetProperty("page").GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.Null, overflow.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, overflow.GetProperty("page").GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.Null, overflow.GetProperty("page").GetProperty("remaining").ValueKind);
    }

    private static int CountOccurrences(string text, string query)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(query, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += query.Length;
        }
        return count;
    }

    [Fact]
    public async Task OldCursorStillWorks()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = "src/EnvProj/Models.cs";
        using var server = StartServer();

        var cases = new (string Name, string Tool, Dictionary<string, object?> Arguments, Func<JsonElement, JsonElement> Page, Func<JsonElement, JsonElement> Items)[]
        {
            ("grep", "lurp_grep", new() { ["query"] = "Hit", ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("results")),
            ("diagnostics", "lurp_diagnostics", new() { ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("diagnostics")),
            ("annotations", "lurp_get_annotations", new() { ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("annotations")),
            ("outline", "lurp_outline", new() { ["document"] = documentPath, ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("declarations")),
            ("dead_candidates", "lurp_dead_candidates", new() { ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("candidates")),
            ("search", "lurp_search", new() { ["query"] = "CallerA", ["type"] = "symbol", ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("results")),
            ("impact", "lurp_impact", new() { ["symbol"] = fixture.TargetId, ["direction"] = "upstream", ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("symbols")),
            ("query", "lurp_query", new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("rows")),
            ("diff", "lurp_diff", new() { ["from_snapshot"] = fixture.SnapshotOne, ["to_snapshot"] = fixture.SnapshotTwo, ["limit"] = 1 }, static root => root.GetProperty("page"), static root => root.GetProperty("changes")),
            ("context_tier", "lurp_context", new() { ["symbol"] = fixture.TargetId, ["tier"] = "direct_callers", ["tier_limit"] = 1 }, static root => root.GetProperty("tier_page").GetProperty("page"), static root => root.GetProperty("tier_page").GetProperty("items"))
        };

        foreach (var item in cases)
        {
            var first = await CallToolAsync(server, item.Tool, item.Arguments);
            var firstPage = item.Page(first);
            var newCursor = firstPage.GetProperty("next_cursor").GetString();
            Assert.False(string.IsNullOrEmpty(newCursor), $"{item.Name}: first page has no cursor.");
            var oldCursor = StripConsumed(newCursor!);
            var oldArguments = new Dictionary<string, object?>(item.Arguments) { ["cursor"] = oldCursor };
            var newArguments = new Dictionary<string, object?>(item.Arguments) { ["cursor"] = newCursor };
            var oldSecond = await CallToolAsync(server, item.Tool, oldArguments);
            var newSecond = await CallToolAsync(server, item.Tool, newArguments);
            Assert.Equal(item.Items(newSecond).GetRawText(), item.Items(oldSecond).GetRawText());
            Assert.Equal(
                CursorCore(item.Page(newSecond).GetProperty("next_cursor").GetString()),
                CursorCore(item.Page(oldSecond).GetProperty("next_cursor").GetString()));
            Assert.Equal(item.Page(newSecond).GetProperty("page_end").GetRawText(),
                item.Page(oldSecond).GetProperty("page_end").GetRawText());
        }
    }

    private static string? CursorCore(string? cursor)
    {
        if (cursor is null)
            return null;
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove("Consumed");
        return node.ToJsonString();
    }

    private static string StripConsumed(string cursor)
    {
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove("Consumed");
        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(node));
    }

    [Fact]
    public async Task StaleCursor()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = "src/EnvProj/Models.cs";
        using var server = StartServer();

        var cases = new (string Name, string Tool, Dictionary<string, object?> Base, Dictionary<string, object?> Wrong, Func<JsonElement, JsonElement> Page)[]
        {
            ("grep", "lurp_grep", new() { ["query"] = "Hit", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["query"] = "Miss", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("diagnostics", "lurp_diagnostics", new() { ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["limit"] = 1, ["id"] = "CS0001", ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("annotations", "lurp_get_annotations", new() { ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["limit"] = 1, ["kind"] = "todo", ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("outline", "lurp_outline", new() { ["document"] = documentPath, ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["document"] = documentPath, ["limit"] = 1, ["include_generated"] = true, ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("dead_candidates", "lurp_dead_candidates", new() { ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["limit"] = 1, ["kind"] = "Type", ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("search", "lurp_search", new() { ["query"] = "CallerA", ["type"] = "symbol", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["query"] = "CallerB", ["type"] = "symbol", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("impact", "lurp_impact", new() { ["symbol"] = fixture.TargetId, ["direction"] = "upstream", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["symbol"] = fixture.TargetId, ["direction"] = "downstream", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("query", "lurp_query", new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["relations"] = CallsRelations, ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["relations"] = ReadsRelations, ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("page")),
            ("diff", "lurp_diff", new() { ["from_snapshot"] = fixture.SnapshotOne, ["to_snapshot"] = fixture.SnapshotTwo, ["limit"] = 1 },
                new() { ["from_snapshot"] = fixture.SnapshotTwo, ["to_snapshot"] = fixture.SnapshotOne, ["limit"] = 1 }, static root => root.GetProperty("page")),
            ("context_tier", "lurp_context", new() { ["symbol"] = fixture.TargetId, ["tier"] = "direct_callers", ["tier_limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["symbol"] = fixture.TargetId, ["tier"] = "direct_callees", ["tier_limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }, static root => root.GetProperty("tier_page").GetProperty("page"))
        };

        foreach (var item in cases)
        {
            var first = await CallToolAsync(server, item.Tool, item.Base);
            var cursor = item.Page(first).GetProperty("next_cursor").GetString();
            Assert.False(string.IsNullOrEmpty(cursor), $"{item.Name}: first page has no cursor.");
            var wrong = new Dictionary<string, object?>(item.Wrong) { ["cursor"] = cursor };
            var response = await server.Client.SendAsync("tools/call", new { name = item.Tool, arguments = wrong }, Timeout);
            var message = ErrorText(response);
            Assert.True(
                message.Contains("Cursor", StringComparison.Ordinal) || message.Contains("cursor", StringComparison.Ordinal),
                $"{item.Name}: stale filter/order cursor was accepted: {message}");

            if (item.Base.TryGetValue("snapshot_id", out var snapshot) && snapshot is string snapshotId && snapshotId == fixture.SnapshotTwo)
            {
                var wrongSnapshot = new Dictionary<string, object?>(item.Base) { ["snapshot_id"] = fixture.SnapshotOne, ["cursor"] = cursor };
                var snapshotResponse = await server.Client.SendAsync("tools/call", new { name = item.Tool, arguments = wrongSnapshot }, Timeout);
                var snapshotMessage = ErrorText(snapshotResponse);
                Assert.True(
                    snapshotMessage.Contains("snapshot", StringComparison.OrdinalIgnoreCase) || snapshotMessage.Contains("Cursor", StringComparison.Ordinal),
                    $"{item.Name}: cursor from another snapshot was accepted: {snapshotMessage}");
            }
        }
    }

    [Theory]
    [InlineData("impact")]
    [InlineData("query")]
    [InlineData("dead_candidates")]
    public async Task SizeEnded(string tool)
    {
        if (tool == "query")
        {
            var literal = new string('x', 50_000);
            var snapshot = await IndexFullAsync("SizeQuery", new Dictionary<string, string>
            {
                ["Source.cs"] = "namespace SizeQuery;\npublic static class Target { public static void Hit() { } }\npublic class Caller { public void RunBig() { var text = \"" + literal + "\"; Target.Hit(); } }\n"
            });
            var target = ResolveSymbolId(snapshot, "global::SizeQuery.Target.Hit");
            using var server = StartServer();
            var first = await CallToolAsync(server, "lurp_query", new
            {
                symbol = target, direction = "incoming", relations = CallsRelations, evidence = "member_body", limit = 1
            });
            var page = first.GetProperty("page");
            Assert.Equal("size", page.GetProperty("page_end").GetString());
            var cursor = page.GetProperty("next_cursor").GetString();
            Assert.False(string.IsNullOrEmpty(cursor));
            var second = await CallToolAsync(server, "lurp_query", new
            {
                symbol = target, direction = "incoming", relations = CallsRelations, evidence = "member_body", limit = 1, cursor
            });
            var querySecondPage = second.GetProperty("page");
            if (querySecondPage.GetProperty("page_end").ValueKind == JsonValueKind.String)
                Assert.NotEqual(cursor, querySecondPage.GetProperty("next_cursor").GetString());
            return;
        }

        var pad = "WithAVeryLongDescriptiveNameThatMakesEachSymbolIdentifierLong";
        var longPad = string.Concat(Enumerable.Repeat(pad, 8));
        var callerClasses = string.Join("\n", Enumerable.Range(0, 30).Select(i =>
            $"public class Caller{i:D2}{longPad} {{ public void Run{i:D2}{longPad}() {{ Target.Hit(); }} }}"));
        var classes = string.Join("\n", Enumerable.Range(0, 60).Select(i =>
            $"internal static class Dead{i:D2}{pad} {{ internal static void Unused{i:D2}{pad}() {{ }} }}"));
        var snapshot2 = await IndexFullAsync("SizeProj", new Dictionary<string, string>
        {
            ["Size.cs"] = "namespace SizeProj;\npublic class Target { public static void Hit() { } }\n" + callerClasses + "\n" + classes
        });
        var target2 = ResolveSymbolId(snapshot2, "global::SizeProj.Target.Hit");
        using var server2 = StartServer();
        var arguments = tool == "impact"
            ? new Dictionary<string, object?> { ["symbol"] = target2, ["direction"] = "upstream", ["kinds"] = CallsRelations, ["limit"] = 50 }
            : new Dictionary<string, object?> { ["limit"] = 200 };
        var toolName = tool == "impact" ? "lurp_impact" : "lurp_dead_candidates";
        var firstRoot = await CallToolAsync(server2, toolName, arguments);
        var firstPage = firstRoot.GetProperty("page");
        Assert.Equal("size", firstPage.GetProperty("page_end").GetString());
        var firstCursor = firstPage.GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(firstCursor));
        Assert.True(firstPage.GetProperty("returned").GetInt32() >= 1);
        arguments["cursor"] = firstCursor;
        var secondRoot = await CallToolAsync(server2, toolName, arguments);
        var secondPage = secondRoot.GetProperty("page");
        Assert.True(secondPage.GetProperty("returned").GetInt32() >= 1);
        if (secondPage.GetProperty("next_cursor").ValueKind == JsonValueKind.String)
            Assert.NotEqual(firstCursor, secondPage.GetProperty("next_cursor").GetString());
    }
}
