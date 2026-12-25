using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Tests.Mcp;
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
    private static readonly string[] SearchOracle = ["global::EnvProj.CallerA", "global::EnvProj.CallerA.RunA"];
    private static readonly string[] DeadOracle =
        ["global::EnvProj.DeadOne", "global::EnvProj.DeadOne.Unused", "global::EnvProj.DeadTwo", "global::EnvProj.DeadTwo.Unused"];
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

    private sealed record Reply(
        string Text,
        McpReplyReader.DiagnosticsFacts? DiagnosticsFacts = null,
        McpReplyReader.OutlineFacts? OutlineFacts = null,
        McpReplyReader.DiffFacts? DiffFacts = null,
        McpReplyReader.DeadCandidatesFacts? DeadCandidatesFacts = null,
        McpReplyReader.SearchFacts? SearchFacts = null,
        McpReplyReader.ImpactFacts? ImpactFacts = null,
        McpReplyReader.QueryFacts? QueryFacts = null)
    {
        public McpReplyReader.PageFact Page =>
            DiagnosticsFacts?.Page ?? OutlineFacts?.Page ?? DiffFacts?.Page
            ?? DeadCandidatesFacts?.Page ?? SearchFacts?.Page ?? ImpactFacts?.Page ?? QueryFacts!.Page;
    }

    private static async Task<Reply> CallToolAsync(McpServeProcess server, string name, object arguments)
    {
        var result = await server.Client.CallToolAsync(name, arguments, Timeout);
        var text = McpToolText.FromStdioResult(result);
        return name switch
        {
            "lurp_diagnostics" => new Reply(text, DiagnosticsFacts: McpReplyReader.ReadDiagnostics(text)),
            "lurp_get_symbol" => new Reply(text, OutlineFacts: McpReplyReader.ReadOutline(text)),
            "lurp_diff" => new Reply(text, DiffFacts: McpReplyReader.ReadDiff(text)),
            "lurp_dead_candidates" => new Reply(text, DeadCandidatesFacts: McpReplyReader.ReadDeadCandidates(text)),
            "lurp_search" => new Reply(text, SearchFacts: McpReplyReader.ReadSearch(text)),
            "lurp_impact" => new Reply(text, ImpactFacts: McpReplyReader.ReadImpact(text)),
            "lurp_query" => new Reply(text, QueryFacts: McpReplyReader.ReadQuery(text)),
            _ => throw new InvalidOperationException($"Unexpected tool {name}")
        };
    }

    private static string ErrorText(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            return error.GetProperty("message").GetString()!;
        var result = response.GetProperty("result");
        Assert.True(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            $"Expected an error, got a successful result: {response.GetRawText()}");
        return Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
    }

    private static int? Remaining(McpReplyReader.PageFact page) =>
        page.Remaining ?? (page.Total.HasValue ? 0 : null);

    private static void AssertPageShape(McpReplyReader.PageFact page)
    {
        Assert.True(page.Returned >= 0);
        if (page.Total is null)
            Assert.Null(Remaining(page));
        if (page.NextCursor is null)
            Assert.Null(page.PageEnd);
        else
            Assert.True(page.PageEnd is "limit" or "size");
    }

    private sealed record WalkCase(
        string Name,
        string Tool,
        Dictionary<string, object?> Arguments,
        Func<Reply, McpReplyReader.PageFact> Page,
        Func<Reply, int> ItemCount,
        Func<Reply, IEnumerable<string>> ItemKeys,
        int? ExpectedTotal,
        IReadOnlyList<string> Oracle);

    private static async Task<List<Reply>> WalkAsync(McpServeProcess server, WalkCase walkCase)
    {
        var pages = new List<Reply>();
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
            var returned = page.Returned;
            Assert.Equal(walkCase.ItemCount(root), returned);
            running += returned;
            if (page.Total is null)
            {
                Assert.Null(Remaining(page));
            }
            else
            {
                var total = page.Total.Value;
                if (walkCase.ExpectedTotal is { } expectedTotal)
                    Assert.Equal(expectedTotal, total);
                Assert.Equal(Math.Max(0, total - running), Remaining(page) ?? 0);
            }
            keys.AddRange(walkCase.ItemKeys(root));
            cursor = page.NextCursor;
            pages.Add(root);
            if (cursor is null)
            {
                Assert.Null(page.PageEnd);
                if (page.Total is not null)
                    Assert.Equal(0, Remaining(page) ?? 0);
                finished = true;
                break;
            }
            Assert.Equal("limit", page.PageEnd);
        }
        Assert.True(finished, $"{walkCase.Name}: the cursor did not end within 100 pages.");
        Assert.True(keys.Count == keys.Distinct(StringComparer.Ordinal).Count(),
            $"{walkCase.Name}: duplicate keys: {string.Join(", ", keys)}");
        return pages;
    }

    private static List<string> RawRows(string dbPath, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    private static IEnumerable<string> Occurrences(string path, string text, string query)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var line = 0; line < lines.Length; line++)
        {
            var column = 0;
            while ((column = lines[line].IndexOf(query, column, StringComparison.Ordinal)) >= 0)
            {
                yield return $"{path}:{line + 1}:{column}";
                column += query.Length;
            }
        }
    }

    [Fact]
    public async Task EveryPagedToolHasPage()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = $"src/EnvProj/Models.cs";
        using var server = StartServer();

        var cases = new (string Name, string Tool, object Arguments)[]
        {
            ("diagnostics", "lurp_diagnostics", new { limit = 1 }),
            ("outline", "lurp_get_symbol", new { file = documentPath, limit = 1 }),
            ("diff", "lurp_diff", new { from_snapshot = fixture.SnapshotOne, to_snapshot = fixture.SnapshotTwo, limit = 1 }),
            ("dead_candidates", "lurp_dead_candidates", new { limit = 1 }),
            ("search", "lurp_search", new { query = "CallerA", type = "symbol", limit = 1 }),
            ("impact", "lurp_impact", new { symbol = fixture.TargetId, direction = "upstream", limit = 1 }),
            ("query", "lurp_query", new { symbol = fixture.TargetId, direction = "incoming", limit = 1 })
        };

        var missing = new List<string>();
        foreach (var item in cases)
        {
            var reply = await CallToolAsync(server, item.Tool, item.Arguments);
            var page = reply.Page;
            AssertPageShape(page);
            if (page.Returned < 1)
            {
                missing.Add(item.Name);
                continue;
            }
            Assert.Contains(reply.Text.Split('\n'), static line => line.StartsWith("page: ", StringComparison.Ordinal));
        }
        Assert.True(missing.Count == 0, "Missing page envelope on: " + string.Join(", ", missing));
    }

    [Fact]
    public async Task WalkToEnd()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = "src/EnvProj/Models.cs";
        using var server = StartServer();

        var diagnosticsOracle = RawRows(DbPath,
            "SELECT document_path || '|' || id || '|' || message FROM diagnostics WHERE snapshot_id = @snapshot AND severity <> 'Hidden'",
            ("@snapshot", fixture.SnapshotTwo));
        Assert.True(diagnosticsOracle.Count >= 2, $"Fixture produced {diagnosticsOracle.Count} diagnostics.");
        var outlineOracle = RawRows(DbPath, """
            SELECT DISTINCT d.symbol_id
            FROM declarations d
            JOIN snapshot_declarations sdecl ON sdecl.declaration_id = d.declaration_id
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sdecl.snapshot_id = @snapshot AND doc.relative_path = @path AND COALESCE(d.is_generated, 0) = 0
            """, ("@snapshot", fixture.SnapshotTwo), ("@path", documentPath))
            .Select(McpReplyReader.CompactId).ToList();
        Assert.True(outlineOracle.Count >= 2, $"Fixture outline has {outlineOracle.Count} declarations.");
        var diffOracle = RawRows(DbPath,
            "SELECT change_type || char(31) || symbol_id || char(31) || COALESCE(detail_json, '') FROM semantic_changes WHERE from_snapshot_id = @from AND to_snapshot_id = @to",
            ("@from", fixture.SnapshotOne), ("@to", fixture.SnapshotTwo))
            .Select(static row =>
            {
                var parts = row.Split('\u001f');
                var detail = string.Empty;
                if (parts.Length > 2 && parts[2].Length > 0)
                {
                    using var parsed = JsonDocument.Parse(parts[2]);
                    detail = Lurp.Mcp.Formatting.McpTextPrimitives.FormatCompactDetail(parsed.RootElement);
                }
                return $"{parts[0]}|{McpReplyReader.CompactId(parts[1])}|{detail}";
            }).ToList();
        Assert.True(diffOracle.Count >= 2, $"Fixture diff has {diffOracle.Count} changes.");
        var queryOracle = new[] { fixture.CallerAId, fixture.CallerBId }
            .Select(source => $"incoming:Calls:{McpReplyReader.CompactId(source)}:{McpReplyReader.CompactId(fixture.TargetId)}").ToList();
        var searchIds = SearchOracle.Select(fqn => McpReplyReader.CompactId(ResolveSymbolId(fixture.SnapshotTwo, fqn))).ToList();
        var impactIds = new[] { fixture.CallerAId, fixture.CallerBId }.Select(McpReplyReader.CompactId).ToList();
        var deadOracle = DeadOracle.Select(fqn => McpReplyReader.CompactId(ResolveSymbolId(fixture.SnapshotTwo, fqn))).ToList();

        var walkCases = new[]
        {
            new WalkCase("diagnostics", "lurp_diagnostics", new() { ["limit"] = 1 },
                static reply => reply.DiagnosticsFacts!.Page,
                static reply => reply.DiagnosticsFacts!.Diagnostics.Length,
                static reply => reply.DiagnosticsFacts!.Diagnostics.Select(static row =>
                    $"{row.Document}|{row.Id}|{row.Message}"),
                diagnosticsOracle.Count, diagnosticsOracle),
            new WalkCase("outline", "lurp_get_symbol", new() { ["file"] = documentPath, ["limit"] = 1 },
                static reply => reply.OutlineFacts!.Page,
                static reply => reply.OutlineFacts!.Declarations.Length,
                static reply => reply.OutlineFacts!.Declarations.Select(static row => row.SymbolId),
                outlineOracle.Count, outlineOracle),
            new WalkCase("diff", "lurp_diff", new() { ["from_snapshot"] = fixture.SnapshotOne, ["to_snapshot"] = fixture.SnapshotTwo, ["limit"] = 1 },
                static reply => reply.DiffFacts!.Page,
                static reply => reply.DiffFacts!.Changes.Length,
                static reply => reply.DiffFacts!.Changes.Select(static row =>
                    $"{row.ChangeType}|{McpReplyReader.CompactId(row.SymbolId)}|{row.Detail}"),
                diffOracle.Count, diffOracle),
            new WalkCase("dead_candidates", "lurp_dead_candidates", new() { ["limit"] = 1 },
                static reply => reply.DeadCandidatesFacts!.Page,
                static reply => reply.DeadCandidatesFacts!.Candidates.Length,
                static reply => reply.DeadCandidatesFacts!.Candidates.Select(static row => row.SymbolId),
                deadOracle.Count, deadOracle),
            new WalkCase("search", "lurp_search", new() { ["query"] = "CallerA", ["type"] = "symbol", ["limit"] = 1 },
                static reply => reply.SearchFacts!.Page,
                static reply => reply.SearchFacts!.Symbols.Length,
                static reply => reply.SearchFacts!.Symbols.Select(static row => row.SymbolId),
                null, searchIds),
            new WalkCase("impact", "lurp_impact", new() { ["symbol"] = fixture.TargetId, ["direction"] = "upstream", ["limit"] = 1 },
                static reply => reply.ImpactFacts!.Page,
                static reply => reply.ImpactFacts!.Symbols.Length,
                static reply => reply.ImpactFacts!.Symbols.Select(static row => row.SymbolId),
                2, impactIds),
            new WalkCase("query", "lurp_query", new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["limit"] = 1 },
                static reply => reply.QueryFacts!.Page,
                static reply => reply.QueryFacts!.Rows!.Length,
                static reply => reply.QueryFacts!.Rows!.Select(static row =>
                    $"{row.Direction}:{row.Relation}:{row.RelationshipSourceId ?? row.SymbolId}:{row.RelationshipTargetId ?? row.SymbolId}"),
                queryOracle.Count, queryOracle)
        };

        foreach (var walkCase in walkCases)
        {
            var pages = await WalkAsync(server, walkCase);
            Assert.True(pages.Count >= 2, $"{walkCase.Name}: expected multiple pages.");
            var keys = pages.SelectMany(walkCase.ItemKeys).ToList();
            Assert.Equal(walkCase.Oracle.Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
            if (walkCase.Name == "dead_candidates")
            {
                var dead = pages[0].DeadCandidatesFacts!;
                var deadTotal = dead.DeadCount + dead.UncertainCount + dead.UnresolvedCount;
                Assert.Equal(deadTotal, pages[0].Page.Total);
            }
        }

        var overflow = await CallToolAsync(server, "lurp_search", new { query = "Caller", type = "all", limit = 1 });
        Assert.Equal("limit", overflow.SearchFacts!.Page.PageEnd);
        Assert.Null(overflow.SearchFacts!.Page.NextCursor);
        Assert.Null(overflow.SearchFacts.Page.Total);
        Assert.Null(Remaining(overflow.SearchFacts.Page));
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

        var cases = new (string Name, string Tool, Dictionary<string, object?> Arguments, Func<Reply, IEnumerable<string>> Items)[]
        {
            ("diagnostics", "lurp_diagnostics", new() { ["limit"] = 1 },
                static reply => reply.DiagnosticsFacts!.Diagnostics.Select(static row => $"{row.Severity}|{row.Id}|{row.Document}|{row.Message}")),
            ("outline", "lurp_get_symbol", new() { ["file"] = documentPath, ["limit"] = 1 },
                static reply => reply.OutlineFacts!.Declarations.Select(static row => $"{row.SymbolId}|{row.Kind}|{row.StartLine}|{row.EndLine}|{row.IsPartial}|{row.IsGenerated}")),
            ("dead_candidates", "lurp_dead_candidates", new() { ["limit"] = 1 },
                static reply => reply.DeadCandidatesFacts!.Candidates.Select(static row => $"{row.SymbolId}|{row.Status}|{row.Reason}|{row.Kind}|{row.DeclarationCount}|{row.Document}|{row.StartLine}|{row.EndLine}")),
            ("search", "lurp_search", new() { ["query"] = "CallerA", ["type"] = "symbol", ["limit"] = 1 },
                static reply => reply.SearchFacts!.Symbols.Select(static row => $"{row.SymbolId}|{row.Kind}|{row.DocumentPath}|{row.StartLine}|{row.IsGenerated}")),
            ("impact", "lurp_impact", new() { ["symbol"] = fixture.TargetId, ["direction"] = "upstream", ["limit"] = 1 },
                static reply => reply.ImpactFacts!.Symbols.Select(static row => $"{row.SymbolId}|{row.Depth}|{row.ShortestPathCount}|{row.Frontier}|{string.Join(",", row.HopIndexes)}")),
            ("query", "lurp_query", new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["limit"] = 1 },
                static reply => reply.QueryFacts!.Rows!.Select(static row => $"{row.Direction}|{row.Relation}|{row.SymbolId}|{row.SiteCount}|{row.RelationshipSourceId}|{row.RelationshipTargetId}")),
            ("diff", "lurp_diff", new() { ["from_snapshot"] = fixture.SnapshotOne, ["to_snapshot"] = fixture.SnapshotTwo, ["limit"] = 1 },
                static reply => reply.DiffFacts!.Changes.Select(static row => $"{row.ChangeType}|{row.SymbolId}|{row.Detail}"))
        };

        foreach (var item in cases)
        {
            var first = await CallToolAsync(server, item.Tool, item.Arguments);
            var newCursor = first.Page.NextCursor;
            Assert.False(string.IsNullOrEmpty(newCursor), $"{item.Name}: first page has no cursor.");
            var oldCursor = StripConsumed(newCursor!);
            var oldArguments = new Dictionary<string, object?>(item.Arguments) { ["cursor"] = oldCursor };
            var newArguments = new Dictionary<string, object?>(item.Arguments) { ["cursor"] = newCursor };
            var oldSecond = await CallToolAsync(server, item.Tool, oldArguments);
            var newSecond = await CallToolAsync(server, item.Tool, newArguments);
            Assert.Equal(item.Items(newSecond).ToList(), item.Items(oldSecond).ToList());
            Assert.Equal(CursorCore(newSecond.Page.NextCursor), CursorCore(oldSecond.Page.NextCursor));
            Assert.Equal(newSecond.Page.PageEnd, oldSecond.Page.PageEnd);
            Assert.Equal(Remaining(newSecond.Page), Remaining(oldSecond.Page));
            Assert.Equal(CursorConsumed(newSecond.Page.NextCursor), CursorConsumed(oldSecond.Page.NextCursor));
        }
    }

    private static int? CursorConsumed(string? cursor)
    {
        if (cursor is null)
            return null;
        var json = CursorText.DecodeText(cursor);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("Consumed", out var consumed) && consumed.ValueKind == JsonValueKind.Number
            ? consumed.GetInt32()
            : null;
    }

    private static string? CursorCore(string? cursor)
    {
        if (cursor is null)
            return null;
        var json = CursorText.DecodeText(cursor);
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove("Consumed");
        return node.ToJsonString();
    }

    private static string StripConsumed(string cursor)
    {
        var json = CursorText.DecodeText(cursor);
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove("Consumed");
        return CursorText.Encode(node);
    }

    private static string Reissue(string cursor, string fromSnapshot, string toSnapshot)
    {
        var json = CursorText.DecodeText(cursor);
        var node = JsonNode.Parse(json)!.AsObject();
        var replaced = 0;
        foreach (var name in node.Select(static property => property.Key).ToList())
        {
            if (node[name] is JsonValue value && value.TryGetValue<string>(out var text) && text == fromSnapshot)
            {
                node[name] = toSnapshot;
                replaced++;
            }
        }
        Assert.True(replaced > 0, $"cursor does not name snapshot {fromSnapshot}: {json}");
        return CursorText.Encode(node);
    }

    [Fact]
    public async Task StaleCursor()
    {
        var fixture = await IndexFixtureAsync();
        var documentPath = "src/EnvProj/Models.cs";
        using var server = StartServer();

        var cases = new (string Name, string Tool, Dictionary<string, object?> Base, Dictionary<string, object?> Wrong)[]
        {
            ("diagnostics", "lurp_diagnostics", new() { ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["limit"] = 1, ["id"] = "CS0001", ["snapshot_id"] = fixture.SnapshotTwo }),
            ("outline", "lurp_get_symbol", new() { ["file"] = documentPath, ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["file"] = documentPath, ["limit"] = 1, ["include_generated"] = true, ["snapshot_id"] = fixture.SnapshotTwo }),
            ("dead_candidates", "lurp_dead_candidates", new() { ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["limit"] = 1, ["kind"] = "Type", ["snapshot_id"] = fixture.SnapshotTwo }),
            ("search", "lurp_search", new() { ["query"] = "CallerA", ["type"] = "symbol", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["query"] = "CallerB", ["type"] = "symbol", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }),
            ("impact", "lurp_impact", new() { ["symbol"] = fixture.TargetId, ["direction"] = "upstream", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["symbol"] = fixture.TargetId, ["direction"] = "downstream", ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }),
            ("query", "lurp_query", new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["relations"] = CallsRelations, ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo },
                new() { ["symbol"] = fixture.TargetId, ["direction"] = "incoming", ["relations"] = ReadsRelations, ["limit"] = 1, ["snapshot_id"] = fixture.SnapshotTwo }),
            ("diff", "lurp_diff", new() { ["from_snapshot"] = fixture.SnapshotOne, ["to_snapshot"] = fixture.SnapshotTwo, ["limit"] = 1 },
                new() { ["from_snapshot"] = fixture.SnapshotTwo, ["to_snapshot"] = fixture.SnapshotOne, ["limit"] = 1 })
        };

        foreach (var item in cases)
        {
            var first = await CallToolAsync(server, item.Tool, item.Base);
            var cursor = first.Page.NextCursor;
            Assert.False(string.IsNullOrEmpty(cursor), $"{item.Name}: first page has no cursor.");
            var wrong = new Dictionary<string, object?>(item.Wrong) { ["cursor"] = cursor };
            var response = await server.Client.SendAsync("tools/call", new { name = item.Tool, arguments = wrong }, Timeout);
            var message = ErrorText(response);
            Assert.True(message.StartsWith("Cursor ", StringComparison.Ordinal),
                $"{item.Name}: stale filter/order cursor was not rejected as a cursor mismatch: {message}");

            var wrongSnapshot = new Dictionary<string, object?>(item.Base) { ["cursor"] = Reissue(cursor!, fixture.SnapshotTwo, fixture.SnapshotOne) };
            var snapshotResponse = await server.Client.SendAsync("tools/call", new { name = item.Tool, arguments = wrongSnapshot }, Timeout);
            var snapshotMessage = ErrorText(snapshotResponse);
            Assert.True(snapshotMessage.StartsWith("Cursor ", StringComparison.Ordinal),
                $"{item.Name}: cursor from another snapshot was not rejected as a cursor mismatch: {snapshotMessage}");
        }
    }

    private static async Task<List<Reply>> WalkSizedAsync(McpServeProcess server, string tool, Dictionary<string, object?> arguments)
    {
        var pages = new List<Reply>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var current = new Dictionary<string, object?>(arguments);
        for (var guard = 0; guard < 100; guard++)
        {
            var root = await CallToolAsync(server, tool, current);
            var page = root.Page;
            AssertPageShape(page);
            Assert.True(page.Returned >= 1, $"{tool}: page {pages.Count} made no progress.");
            pages.Add(root);
            var next = page.NextCursor;
            if (next is null)
            {
                Assert.Null(page.PageEnd);
                return pages;
            }
            Assert.True(cursors.Add(next), $"{tool}: page {pages.Count} repeated a cursor.");
            current["cursor"] = next;
        }
        Assert.Fail($"{tool}: the cursor did not end within 100 pages.");
        return pages;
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
            var bodyLines = new List<string> { "    public void RunBig()", "    {" };
            bodyLines.AddRange(Enumerable.Range(0, 8).Select(i => $"        var text{i} = \"{literal[..6_000]}\";"));
            bodyLines.Add("        Target.Hit();");
            bodyLines.Add("    }");
            var snapshot = await IndexFullAsync("SizeQuery", new Dictionary<string, string>
            {
                ["Source.cs"] = "namespace SizeQuery;\npublic static class Target { public static void Hit() { } }\npublic class Caller\n{\n" + string.Join("\n", bodyLines) + "\n}\n"
            });
            var target = ResolveSymbolId(snapshot, "global::SizeQuery.Target.Hit");
            using var server = StartServer();
            var pages = await WalkSizedAsync(server, "lurp_query", new Dictionary<string, object?>
            {
                ["symbol"] = target, ["direction"] = "incoming", ["relations"] = CallsRelations, ["evidence"] = "member_body", ["limit"] = 1
            });
            Assert.True(pages.Count >= 2, $"query: expected a size-ended first page, got {pages.Count} page(s).");
            Assert.All(pages.SkipLast(1), root => Assert.Equal("size", root.Page.PageEnd));
            var ranges = pages.SelectMany(static root => root.QueryFacts!.Sources ?? [])
                .Select(static source => (Start: source.StartLine, End: source.EndLine))
                .ToList();
            Assert.True(ranges.Count >= 2, $"query: expected the body in several parts, got {ranges.Count}.");
            for (var index = 1; index < ranges.Count; index++)
                Assert.Equal(ranges[index - 1].End + 1, ranges[index].Start);
            Assert.Equal(16, ranges[^1].End);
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
            : new Dictionary<string, object?> { ["limit"] = 200, ["max_bytes"] = 5000 };
        var toolName = tool == "impact" ? "lurp_impact" : "lurp_dead_candidates";
        var walked = await WalkSizedAsync(server2, toolName, arguments);
        Assert.True(walked.Count >= 2, $"{tool}: expected a size-ended first page.");
        Assert.Equal("size", walked[0].Page.PageEnd);
        var ids = (tool == "impact"
            ? walked.SelectMany(static root => root.ImpactFacts!.Symbols).Select(static item => item.SymbolId)
            : walked.SelectMany(static root => root.DeadCandidatesFacts!.Candidates).Select(static item => item.SymbolId)).ToList();
        var expected = (tool == "impact"
            ? Enumerable.Range(0, 30).Select(i => ResolveSymbolId(snapshot2, $"global::SizeProj.Caller{i:D2}{longPad}.Run{i:D2}{longPad}"))
            : Enumerable.Range(0, 60).SelectMany(i => new[]
            {
                ResolveSymbolId(snapshot2, $"global::SizeProj.Dead{i:D2}{pad}"),
                ResolveSymbolId(snapshot2, $"global::SizeProj.Dead{i:D2}{pad}.Unused{i:D2}{pad}")
            })).Select(McpReplyReader.CompactId);
        Assert.Equal(expected.Order(StringComparer.Ordinal), ids.Order(StringComparer.Ordinal));
    }
}
