using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class DefaultByteCapTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    private const int DefaultCap = 40_000;
    private const int MaxContextLines = 475;

    private static int Utf8(string text) => Encoding.UTF8.GetByteCount(text);

    private async Task<McpServeProcess> StartServerAsync()
    {
        var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("default-byte-cap", Timeout);
        return server;
    }

    private static async Task<JsonElement> SendRawAsync(McpServeProcess server, string name, object arguments) =>
        (await server.Client.SendAsync("tools/call", new { name, arguments }, Timeout)).Clone();

    private static async Task<(string Text, JsonElement Structured)> CallOkAsync(McpServeProcess server, string name, object arguments)
    {
        var response = await SendRawAsync(server, name, arguments);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        var text = Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
        return (text, result.GetProperty("structuredContent").Clone());
    }

    private static async Task<string> CallErrorAsync(McpServeProcess server, string name, object arguments)
    {
        var response = await SendRawAsync(server, name, arguments);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.True(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        return Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
    }

    private static string WithoutFreshness(string text)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
        node.Remove("freshness");
        return node.ToJsonString();
    }

    private static string[] HugeLines(int count)
    {
        var line = "// " + new string('x', 96);
        return Enumerable.Repeat(line, count).Select(static l => l + "\n").ToArray();
    }

    private static int ExpectedCutLines(JsonElement freshness, string snapshotId, string document, string[] lines)
    {
        var candidates = lines.Select((_, index) => string.Concat(lines.Take(index + 1))).ToList();
        var totalLines = lines.Length + 1;
        int Fits(int count)
        {
            var payload = new
            {
                snapshot_id = snapshotId,
                freshness,
                pinned = true,
                source = candidates[count - 1],
                document,
                start_line = 1,
                end_line = count,
                total_lines = totalLines,
                truncated = count < totalLines,
                outline = (object?)null,
                outline_page = (object?)null
            };
            return Utf8(JsonSerializer.Serialize(payload, LurpJsonOptions.Compact));
        }
        var best = 0;
        for (var count = 1; count <= totalLines; count++)
        {
            if (Fits(count) <= DefaultCap)
                best = count;
            else
                break;
        }
        return best;
    }

    [Fact]
    public async Task GetSourceCutsByDefault()
    {
        var lines = HugeLines(600);
        CreateProject("CapCut", new Dictionary<string, string> { ["Huge.cs"] = string.Concat(lines) });
        var snapshotId = await RunFullIndexAsync(DbPath);
        const string document = "src/CapCut/Huge.cs";
        using var server = await StartServerAsync();

        var firstLine = await CallOkAsync(server, "lurp_get_source", new { document, start_line = 1, end_line = 1 });
        var freshness = firstLine.Structured.GetProperty("freshness").Clone();
        var expectedEnd = ExpectedCutLines(freshness, snapshotId, document, lines);
        Assert.InRange(expectedEnd, 1, 599);
        Assert.True(Utf8(firstLine.Text) <= DefaultCap);

        var (text, structured) = await CallOkAsync(server, "lurp_get_source", new { document });
        Assert.True(Utf8(text) <= DefaultCap, $"whole document reply is {Utf8(text)} bytes");
        Assert.True(structured.GetProperty("truncated").GetBoolean());
        Assert.Equal(1, structured.GetProperty("start_line").GetInt32());
        Assert.Equal(expectedEnd, structured.GetProperty("end_line").GetInt32());
        Assert.Equal(lines.Length + 1, structured.GetProperty("total_lines").GetInt32());
        Assert.Equal(string.Concat(lines.Take(expectedEnd)), structured.GetProperty("source").GetString());

        var second = await CallOkAsync(server, "lurp_get_source", new { document, start_line = expectedEnd + 1 });
        Assert.Equal(string.Concat(lines.Skip(expectedEnd)), second.Structured.GetProperty("source").GetString());
        Assert.Equal(expectedEnd + 1, second.Structured.GetProperty("start_line").GetInt32());
        Assert.Equal(lines.Length + 1, second.Structured.GetProperty("end_line").GetInt32());
        Assert.Equal(0, server.Close(5000));
    }

    [Fact]
    public async Task ContextLinesCap()
    {
        CreateProject("CapLines", new Dictionary<string, string>
        {
            ["Small.cs"] = "namespace CapLines {\n    public class Target {\n        public void Hit() { }\n        public void Caller() { Hit(); }\n    }\n}\n"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        const string document = "src/CapLines/Small.cs";
        var symbol = ResolveSymbolId(snapshotId, "global::CapLines.Target.Hit");
        using var server = await StartServerAsync();

        var getSourceTooBig = await CallErrorAsync(server, "lurp_get_source", new { document, start_line = 1, context_lines = MaxContextLines + 1 });
        Assert.Contains("context_lines", getSourceTooBig, StringComparison.Ordinal);
        Assert.Contains(MaxContextLines.ToString(System.Globalization.CultureInfo.InvariantCulture), getSourceTooBig, StringComparison.Ordinal);
        var getSymbolTooBig = await CallErrorAsync(server, "lurp_get_symbol", new { symbol, view = "source", context_lines = MaxContextLines + 1 });
        Assert.Contains("context_lines", getSymbolTooBig, StringComparison.Ordinal);
        Assert.Contains(MaxContextLines.ToString(System.Globalization.CultureInfo.InvariantCulture), getSymbolTooBig, StringComparison.Ordinal);

        var sourceAtCap = await CallOkAsync(server, "lurp_get_source", new { document, start_line = 1, context_lines = MaxContextLines });
        Assert.NotEmpty(sourceAtCap.Structured.GetProperty("source").GetString()!);
        var symbolAtCap = await CallOkAsync(server, "lurp_get_symbol", new { symbol, view = "source", context_lines = MaxContextLines });
        Assert.NotEmpty(symbolAtCap.Structured.GetProperty("items")[0].GetProperty("source").GetString()!);

        async Task AssertCliRejected(string mode, string[] args)
        {
            var wrapped = await Assert.ThrowsAsync<InvalidOperationException>(() => CliModeRunner.RunAsync(mode, args));
            var exit = Assert.IsType<CliExitException>(wrapped.InnerException);
            Assert.Equal(1, exit.ExitCode);
            Assert.Contains("--context-lines", exit.Message, StringComparison.Ordinal);
            Assert.Contains(MaxContextLines.ToString(System.Globalization.CultureInfo.InvariantCulture), exit.Message, StringComparison.Ordinal);
        }

        await AssertCliRejected("get-source", [$"--output-dir={TestDir}", $"--document={document}", "--start-line=1", $"--context-lines={MaxContextLines + 1}"]);
        await AssertCliRejected("get-symbol", [$"--output-dir={TestDir}", $"--symbol={symbol}", "--view=surrounding", $"--context-lines={MaxContextLines + 1}"]);
        await AssertCliRejected("get-symbol", [$"--output-dir={TestDir}", $"--symbol={symbol}", "--view=metadata", $"--context-lines={MaxContextLines + 1}"]);

        var cliAtCap = await CliModeRunner.RunAsync("get-source",
            [$"--output-dir={TestDir}", $"--document={document}", "--start-line=1", $"--context-lines={MaxContextLines}"]);
        Assert.NotEmpty(cliAtCap);
        Assert.Equal(0, server.Close(5000));
    }

    private async Task<(string SnapshotOne, string SnapshotTwo, string TargetId, string BigMethodId, string Document)> IndexOversizedAsync()
    {
        var sb = new StringBuilder();
        sb.AppendLine("namespace CapProj;");
        sb.AppendLine("public static class Target { public static void Hit() { } }");
        sb.AppendLine("public class Holder");
        sb.AppendLine("{");
        sb.AppendLine("    public void BigMethod()");
        sb.AppendLine("    {");
        for (var i = 0; i < 700; i++)
            sb.Append("        // ").Append(new string('x', 80)).Append('\n');
        sb.AppendLine("    }");
        sb.AppendLine("}");
        for (var i = 0; i < 260; i++)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"public class Caller{i:D3}");
            sb.AppendLine("{");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    public void Run() {{ int unused{i:D3} = 0; Target.Hit(); }}");
            sb.AppendLine("}");
        }
        for (var i = 0; i < 260; i++)
            sb.AppendLine(CultureInfo.InvariantCulture, $"internal static class Dead{i:D3} {{ internal static void Unused{i:D3}() {{ }} }}");

        CreateProject("CapProj", new Dictionary<string, string>
        {
            ["Big.cs"] = sb.ToString(),
            ["OneLine.cs"] = "// " + new string('y', 50_000) + "\n"
        });
        var snapshotOne = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            var targetId = ResolveSymbolId(snapshotOne, "global::CapProj.Target.Hit");
            var annotations = Enumerable.Range(0, 300)
                .Select(i => new AnnotationRecord(targetId, "note", $"n{i:D3}-" + new string('a', 200)))
                .ToList();
            store.SaveAnnotations(snapshotOne, annotations);
        }

        var extra = new StringBuilder("namespace CapProj;\n");
        for (var i = 0; i < 220; i++)
            extra.AppendLine(CultureInfo.InvariantCulture, $"public class Extra{i:D3} {{ public void Added{i:D3}() {{ }} }}");
        WriteFile("CapProj", "Extra.cs", extra.ToString());
        var snapshotTwo = await RunIncrementalIndexAsync();
        Assert.NotEqual(snapshotOne, snapshotTwo);
        var target = ResolveSymbolId(snapshotTwo, "global::CapProj.Target.Hit");
        var bigMethod = ResolveSymbolId(snapshotTwo, "global::CapProj.Holder.BigMethod");
        return (snapshotOne, snapshotTwo, target, bigMethod, "src/CapProj/Big.cs");
    }

    [Fact]
    public async Task EveryToolUnderCap()
    {
        var (snapshotOne, snapshotTwo, target, bigMethod, document) = await IndexOversizedAsync();
        using var server = await StartServerAsync();

        void AssertPageFields(JsonElement root, string tool)
        {
            Assert.True(root.TryGetProperty("page", out var page), $"{tool}: missing page");
            Assert.Equal(JsonValueKind.Object, page.ValueKind);
            Assert.True(page.TryGetProperty("total", out _), $"{tool}: missing page.total");
            Assert.True(page.TryGetProperty("returned", out _), $"{tool}: missing page.returned");
            Assert.Equal("size", page.GetProperty("page_end").GetString());
            Assert.False(string.IsNullOrEmpty(page.GetProperty("next_cursor").GetString()), $"{tool}: a size-ended page has no cursor");
        }

        void AssertSizeError(string message, int ceiling)
        {
            var match = System.Text.RegularExpressions.Regex.Match(message,
                @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the (\d+)-byte ceiling\. Narrow the scope or raise max_bytes\.$");
            Assert.True(match.Success, message);
            Assert.True(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) > ceiling, message);
            Assert.Equal(ceiling, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        var (getSourceText, getSource) = await CallOkAsync(server, "lurp_get_source", new { document });
        Assert.True(Utf8(getSourceText) <= DefaultCap);
        Assert.True(getSource.GetProperty("truncated").GetBoolean());
        Assert.True(getSource.GetProperty("end_line").GetInt32() < getSource.GetProperty("total_lines").GetInt32());

        var (outlineText, outline) = await CallOkAsync(server, "lurp_outline", new { document, limit = 500 });
        Assert.True(Utf8(outlineText) <= DefaultCap);
        AssertPageFields(outline, "outline");
        Assert.True(outline.GetProperty("page").GetProperty("total").GetInt32() > outline.GetProperty("declarations").GetArrayLength());

        var (grepText, grep) = await CallOkAsync(server, "lurp_grep", new { query = "xxxx", limit = 500 });
        Assert.True(Utf8(grepText) <= DefaultCap);
        AssertPageFields(grep, "grep");
        Assert.True(grep.GetProperty("page").GetProperty("total").GetInt32() > grep.GetProperty("results").GetArrayLength());

        var (searchText, search) = await CallOkAsync(server, "lurp_search", new { query = "Caller", type = "symbol", limit = 500 });
        Assert.True(Utf8(searchText) <= DefaultCap);
        AssertPageFields(search, "search");
        Assert.True(search.GetProperty("results").GetArrayLength() > 0);

        foreach (var type in new[] { "all", "source" })
        {
            var (typedText, typed) = await CallOkAsync(server, "lurp_search", new { query = "Caller", type, limit = 500 });
            Assert.True(Utf8(typedText) <= DefaultCap, $"search type={type}: {Utf8(typedText)} bytes");
            var typedPage = typed.GetProperty("page");
            Assert.Equal(JsonValueKind.Null, typedPage.GetProperty("next_cursor").ValueKind);
            Assert.True(typed.GetProperty("results").GetArrayLength() > 0, $"search type={type} returned nothing");
            if (type == "all")
                Assert.Equal("truncated", typedPage.GetProperty("page_end").GetString());
        }

        var (diagnosticsText, diagnostics) = await CallOkAsync(server, "lurp_diagnostics", new { limit = 500 });
        Assert.True(Utf8(diagnosticsText) <= DefaultCap);
        AssertPageFields(diagnostics, "diagnostics");
        Assert.True(diagnostics.GetProperty("page").GetProperty("total").GetInt32() > diagnostics.GetProperty("diagnostics").GetArrayLength());

        var (annotationsText, annotations) = await CallOkAsync(server, "lurp_get_annotations", new { limit = 500 });
        Assert.True(Utf8(annotationsText) <= DefaultCap);
        AssertPageFields(annotations, "annotations");
        Assert.True(annotations.GetProperty("page").GetProperty("total").GetInt32() > annotations.GetProperty("annotations").GetArrayLength());

        var (deadText, dead) = await CallOkAsync(server, "lurp_dead_candidates", new { limit = 200 });
        Assert.True(Utf8(deadText) <= DefaultCap);
        AssertPageFields(dead, "dead_candidates");
        Assert.True(dead.GetProperty("page").GetProperty("total").GetInt32() > dead.GetProperty("candidates").GetArrayLength());

        var (impactText, impact) = await CallOkAsync(server, "lurp_impact", new { symbol = target, direction = "upstream", limit = 500 });
        Assert.True(Utf8(impactText) <= DefaultCap);
        AssertPageFields(impact, "impact");
        Assert.True(impact.GetProperty("page").GetProperty("total").GetInt32() > impact.GetProperty("symbols").GetArrayLength());

        var (queryText, query) = await CallOkAsync(server, "lurp_query", new { symbol = target, direction = "incoming", limit = 500 });
        Assert.True(Utf8(queryText) <= DefaultCap);
        AssertPageFields(query, "query");
        Assert.True(query.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object);
        Assert.Equal(260, query.GetProperty("page").GetProperty("total").GetInt32());
        Assert.True(query.GetProperty("rows").GetArrayLength() < 260);

        var (diffText, diff) = await CallOkAsync(server, "lurp_diff", new { from_snapshot = snapshotOne, to_snapshot = snapshotTwo, limit = 500 });
        Assert.True(Utf8(diffText) <= DefaultCap);
        AssertPageFields(diff, "diff");
        Assert.True(diff.GetProperty("page").GetProperty("total").GetInt32() > diff.GetProperty("changes").GetArrayLength());

        var (symbolText, symbol) = await CallOkAsync(server, "lurp_get_symbol", new { symbol = bigMethod, view = "source" });
        Assert.True(Utf8(symbolText) <= DefaultCap);
        var item = Assert.Single(symbol.GetProperty("items").EnumerateArray());
        Assert.True(item.GetProperty("source_truncated").GetBoolean());
        Assert.Contains("\"tool\":\"lurp_get_source\"", item.GetProperty("continue_with").GetRawText(), StringComparison.Ordinal);
        Assert.True(item.GetProperty("continue_with").GetProperty("start_line").GetInt32() > 1);

        var (contextText, context) = await CallOkAsync(server, "lurp_context", new { symbol = bigMethod });
        Assert.True(Utf8(contextText) <= DefaultCap);
        Assert.Equal(JsonValueKind.Object, context.GetProperty("capsule").ValueKind);

        var contextTooBig = await CallErrorAsync(server, "lurp_context", new { symbol = bigMethod, content_budget = 50_000 });
        Assert.Contains("content_budget", contextTooBig, StringComparison.Ordinal);
        Assert.Contains("max_bytes", contextTooBig, StringComparison.Ordinal);
        Assert.Contains("50000", contextTooBig, StringComparison.Ordinal);
        Assert.Contains("40000", contextTooBig, StringComparison.Ordinal);

        var oneLine = await CallErrorAsync(server, "lurp_get_source", new { document = "src/CapProj/OneLine.cs" });
        AssertSizeError(oneLine, DefaultCap);

        var (navigateText, _) = await CallOkAsync(server, "lurp_navigate", new { file = document, line = 3 });
        Assert.True(Utf8(navigateText) <= DefaultCap);
        var (timingsText, _) = await CallOkAsync(server, "lurp_timings", new { });
        Assert.True(Utf8(timingsText) <= DefaultCap);
        var (refreshText, _) = await CallOkAsync(server, "lurp_refresh", new { });
        Assert.True(Utf8(refreshText) <= DefaultCap);
        AssertSizeError(await CallErrorAsync(server, "lurp_navigate", new { file = document, line = 3, max_bytes = 10 }), 10);
        AssertSizeError(await CallErrorAsync(server, "lurp_timings", new { max_bytes = 10 }), 10);
        AssertSizeError(await CallErrorAsync(server, "lurp_refresh", new { max_bytes = 10 }), 10);

        Assert.Equal(0, server.Close(5000));
    }

    [Fact]
    public async Task SizeErrorNamesTheSmallestOneLineReply()
    {
        var longLine = "// " + new string('z', 3000) + "\n";
        CreateProject("CapMin", new Dictionary<string, string>
        {
            ["Long.cs"] = "namespace CapMin {\n    public class Holder {\n        public void Long() {\n            " + longLine + "            " + longLine + "        }\n    }\n}\n"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var symbol = ResolveSymbolId(snapshot, "global::CapMin.Holder.Long");
        using var server = await StartServerAsync();

        var tooSmall = await CallErrorAsync(server, "lurp_get_symbol", new { symbol, view = "source", max_bytes = 100 });
        var reported = int.Parse(System.Text.RegularExpressions.Regex.Match(tooSmall, @"the payload is (\d+) UTF-8 bytes").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.True(reported > 100, tooSmall);

        var (text, structured) = await CallOkAsync(server, "lurp_get_symbol", new { symbol, view = "source", max_bytes = reported });
        Assert.Equal(reported, Utf8(text));
        var item = Assert.Single(structured.GetProperty("items").EnumerateArray());
        Assert.True(item.TryGetProperty("source_truncated", out var truncated) && truncated.GetBoolean(), text);
        Assert.Equal("public void Long() {\n", item.GetProperty("source").GetString());
        Assert.Equal(4, item.GetProperty("continue_with").GetProperty("start_line").GetInt32());

        var belowReported = await CallErrorAsync(server, "lurp_get_symbol", new { symbol, view = "source", max_bytes = reported - 1 });
        Assert.Contains($"the payload is {reported} UTF-8 bytes", belowReported, StringComparison.Ordinal);
        Assert.Equal(0, server.Close(5000));
    }

    [Fact]
    public async Task SmallRepliesUnchanged()
    {
        CreateProject("CapSmall", new Dictionary<string, string>
        {
            ["Small.cs"] = "namespace CapSmall {\n    public class Foo {\n        public void Bar() { }\n        public void Caller() { Bar(); }\n    }\n}\n"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        const string document = "src/CapSmall/Small.cs";
        var symbol = ResolveSymbolId(snapshot, "global::CapSmall.Foo.Bar");
        using var server = await StartServerAsync();

        var calls = new (string Name, object Arguments)[]
        {
            ("lurp_get_source", new { document }),
            ("lurp_get_symbol", new { symbol, view = "source" }),
            ("lurp_outline", new { document }),
            ("lurp_grep", new { query = "Bar" }),
            ("lurp_search", new { query = "Foo" }),
            ("lurp_diagnostics", new { }),
            ("lurp_get_annotations", new { }),
            ("lurp_dead_candidates", new { }),
            ("lurp_impact", new { symbol, direction = "upstream" }),
            ("lurp_query", new { symbol, direction = "incoming" }),
            ("lurp_diff", new { from_snapshot = snapshot, to_snapshot = snapshot }),
            ("lurp_context", new { symbol }),
            ("lurp_navigate", new { file = document, line = 3 }),
            ("lurp_timings", new { }),
            ("lurp_refresh", new { })
        };

        var before = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "SmallRepliesBefore.json")))!.AsObject();
        var differing = new List<string>();
        foreach (var (name, arguments) in calls)
        {
            var reply = await CallOkAsync(server, name, arguments);
            var actual = JsonNode.Parse(WithoutFreshness(reply.Text).Replace(snapshot, "<snapshot>", StringComparison.Ordinal).Replace(TestDir, "<root>", StringComparison.Ordinal))!;
            var expected = before[name]!.DeepClone();
            if (name == "lurp_timings")
            {
                actual = MaskNumbers(actual);
                expected = MaskNumbers(expected);
            }
            if (name == "lurp_context")
            {
                actual = CapsuleOnly(actual);
                expected = CapsuleOnly(expected);
            }
            if (!JsonNode.DeepEquals(expected, actual))
                differing.Add($"{name}:\n  before {expected.ToJsonString()}\n  now    {actual.ToJsonString()}");
        }
        Assert.True(differing.Count == 0, string.Join("\n", differing));
        Assert.Equal(0, server.Close(5000));
    }

    private static JsonObject CapsuleOnly(JsonNode reply)
    {
        var capsule = reply["capsule"]!.AsObject();
        var kept = new JsonObject();
        foreach (var part in ContextPresetTests.CapsuleOnlyParts)
            kept[part] = capsule[part]?.DeepClone();
        return kept;
    }

    private static JsonNode MaskNumbers(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(static pair => pair.Key).ToList())
                    obj[key] = obj[key] is { } child ? MaskNumbers(child.DeepClone()) : null;
                return obj;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                    array[index] = array[index] is { } child ? MaskNumbers(child.DeepClone()) : null;
                return array;
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
                return JsonValue.Create(0);
            default:
                return node;
        }
    }

    private static StatementTerms.Terms QueryStatementTerms(int callers)
    {
        var pages = Math.Max(1, (callers + 255) / 256) + 2;
        var later = callers > 256 ? 1 : 0;
        var sites = Math.Max(1, (callers + 1999) / 2000);
        return new StatementTerms.Terms(0, 2, 0, 1, 2, 1, 1, 1, pages, later, 2, 0, 2, sites, 8, 1, 0,
            22 + pages + later + sites, 1, 0, 0);
    }

    private static async Task WalkAsync(McpServeProcess server, int callers, string tool, object baseArgs, string itemsProperty, bool nestedSymbol)
    {
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pages = 0;
        for (var guard = 0; guard < 100; guard++)
        {
            var args = new Dictionary<string, object?>();
            foreach (var p in baseArgs.GetType().GetProperties())
                args[p.Name] = p.GetValue(baseArgs);
            if (cursor != null)
                args["cursor"] = cursor;
            var (text, root) = await CallOkAsync(server, tool, args);
            Assert.True(Utf8(text) <= DefaultCap, $"{tool} page {pages} has {Utf8(text)} bytes");
            var page = root.GetProperty("page");
            var returned = page.GetProperty("returned").GetInt32();
            Assert.True(returned >= 1, $"{tool} page {pages} made no progress");
            if (pages == 0)
            {
                Assert.Equal("size", page.GetProperty("page_end").GetString());
                Assert.Equal(callers, page.GetProperty("total").GetInt32());
            }
            foreach (var item in root.GetProperty(itemsProperty).EnumerateArray())
            {
                var id = nestedSymbol
                    ? item.GetProperty("symbol").GetProperty("symbol_id").GetString()!
                    : item.GetProperty("symbol_id").GetString()!;
                Assert.True(seen.Add(id), $"{tool}: duplicate symbol {id}");
            }
            cursor = page.GetProperty("next_cursor").GetString();
            pages++;
            if (cursor is null)
            {
                Assert.Equal(JsonValueKind.Null, page.GetProperty("page_end").ValueKind);
                Assert.Equal(callers, seen.Count);
                Assert.True(pages > 1);
                return;
            }
        }
        Assert.Fail($"{tool}: cursor did not end");
    }

    [Fact]
    public async Task HubAtDefault()
    {
        const int callers = 4001;
        var snapshot = await IndexFullAsync("Hub", HubStatementTests.Fixture(callers, separateFiles: false, reversed: false));
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Anchor.Go");
        using var server = await StartServerAsync();
        await WalkAsync(server, callers, "lurp_impact", new { symbol = anchor, direction = "upstream", limit = 500 }, "symbols", false);
        await WalkAsync(server, callers, "lurp_query", new { symbol = anchor, direction = "incoming", limit = 500 }, "rows", true);
        Assert.Equal(0, server.Close(5000));
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, true)]
    public Task HubStatementsSmall(int callers, bool separateFiles, bool reversed) =>
        HubStatementsAsync(callers, separateFiles, reversed);

    [Theory]
    [InlineData(4001, false, false)]
    [InlineData(4001, true, true)]
    [Trait("Category", "Slow")]
    public Task HubStatements(int callers, bool separateFiles, bool reversed) =>
        HubStatementsAsync(callers, separateFiles, reversed);

    private async Task HubStatementsAsync(int callers, bool separateFiles, bool reversed)
    {
        using (var connection = OpenDbConnection())
            McpStatementProbe.AssertZeroWindow(connection);
        var snapshot = await IndexFullAsync("Hub", HubStatementTests.Fixture(callers, separateFiles, reversed));
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Anchor.Go");
        var assembly = AssemblyOf(anchor);
        var sessionArgs = McpStatementProbe.SessionArgs(SolutionPath, TestDir);

        var impactArgs = new Dictionary<string, object?>
        {
            ["symbol"] = anchor, ["direction"] = "upstream", ["limit"] = 500
        };
        var queryArgs = new Dictionary<string, object?>
        {
            ["symbol"] = anchor, ["direction"] = "incoming", ["limit"] = 500
        };
        TracedCall impactBefore, queryBefore;
        using (var probe = new McpStatementProbe(sessionArgs))
        {
            impactBefore = probe.Trace("lurp_impact", impactArgs);
            queryBefore = probe.Trace("lurp_query", queryArgs);
        }
        AssertTerms("Impact", StatementTerms.ImpactTerms(callers), impactBefore);
        AssertTerms("Query", QueryStatementTerms(callers), queryBefore);
        AssertFirstPage(impactBefore.Payload, "symbols");
        AssertFirstPage(queryBefore.Payload, "rows");
        await McpStatementProbe.AssertMcpParityAsync("lurp_impact", sessionArgs, impactArgs, impactBefore.Payload);
        await McpStatementProbe.AssertMcpParityAsync("lurp_query", sessionArgs, queryArgs, queryBefore.Payload);

        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Unrelated", index, assembly), anchor)).ToList(),
            assembly, kind: "TestedBy");
        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Other", index, assembly), SyntheticId("Dest", index, assembly))).ToList(),
            assembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'TestedBy';",
            ("@s", snapshot), ("@a", anchor)));
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id NOT IN (SELECT value FROM json_each(@ids));",
            ("@s", snapshot), ("@ids", JsonSerializer.Serialize(new[] { anchor }))));

        TracedCall impactAfter, queryAfter;
        using (var probe = new McpStatementProbe(sessionArgs))
        {
            impactAfter = probe.Trace("lurp_impact", impactArgs);
            queryAfter = probe.Trace("lurp_query", queryArgs);
        }
        AssertTerms("Impact after", StatementTerms.ImpactTerms(callers), impactAfter);
        AssertTerms("Query after", QueryStatementTerms(callers), queryAfter);
        AssertFirstPage(impactAfter.Payload, "symbols");
        AssertFirstPage(queryAfter.Payload, "rows");
        Assert.Equal(StatementTerms.Normalize(impactBefore.Statements), StatementTerms.Normalize(impactAfter.Statements));
        Assert.Equal(StatementTerms.Normalize(queryBefore.Statements), StatementTerms.Normalize(queryAfter.Statements));

        void AssertTerms(string label, StatementTerms.Terms expected, TracedCall traced)
        {
            var actual = StatementTerms.Classify(traced.Statements);
            Assert.True(expected == actual, $"{label} expected {expected} actual {actual}\n{StatementTerms.Describe(traced.Statements)}");
            Assert.Equal(0, actual.Unknown);
        }

        void AssertFirstPage(string payload, string itemsProperty)
        {
            Assert.True(Utf8(payload) <= DefaultCap);
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var page = root.GetProperty("page");
            var returned = page.GetProperty("returned").GetInt32();
            Assert.Equal(callers, page.GetProperty("total").GetInt32());
            Assert.Equal(returned, root.GetProperty(itemsProperty).GetArrayLength());
            Assert.InRange(returned, 1, callers);
            var pageEnd = page.GetProperty("page_end");
            Assert.Equal(callers > returned ? "size" : null, pageEnd.ValueKind == JsonValueKind.Null ? null : pageEnd.GetString());
        }
    }

    [Fact]
    public async Task BothFields()
    {
        CreateProject("CapFields", new Dictionary<string, string>
        {
            ["Small.cs"] = "namespace CapFields {\n    public class Foo {\n        public void Bar() { }\n        public void Caller() { Bar(); }\n    }\n}\n"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        const string document = "src/CapFields/Small.cs";
        var symbol = ResolveSymbolId(snapshot, "global::CapFields.Foo.Bar");
        using var server = await StartServerAsync();

        var calls = new (string Name, object Arguments)[]
        {
            ("lurp_context", new { symbol }),
            ("lurp_dead_candidates", new { }),
            ("lurp_diagnostics", new { }),
            ("lurp_diff", new { from_snapshot = snapshot, to_snapshot = snapshot }),
            ("lurp_get_annotations", new { }),
            ("lurp_get_source", new { document }),
            ("lurp_get_symbol", new { symbol }),
            ("lurp_grep", new { query = "Bar" }),
            ("lurp_impact", new { symbol, direction = "upstream" }),
            ("lurp_navigate", new { file = document, line = 3 }),
            ("lurp_outline", new { document }),
            ("lurp_query", new { symbol, direction = "incoming" }),
            ("lurp_refresh", new { }),
            ("lurp_search", new { query = "Foo" }),
            ("lurp_status", new { sections = "freshness" }),
            ("lurp_timings", new { })
        };

        foreach (var (name, arguments) in calls)
        {
            var response = await SendRawAsync(server, name, arguments);
            var result = response.GetProperty("result");
            var text = Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
            var structured = result.GetProperty("structuredContent");
            Assert.Equal(JsonSerializer.Serialize(structured, LurpJsonOptions.Compact), text);
        }
        Assert.Equal(0, server.Close(5000));
    }
}
