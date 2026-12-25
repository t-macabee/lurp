using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Formatting;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Tests.Mcp;
using Lurp.Workspace;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests;

public sealed class DefaultByteCapTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    private const int DefaultCap = McpLimits.DefaultPayloadBytes;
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

    private static async Task<string> CallOkAsync(McpServeProcess server, string name, object arguments)
    {
        var response = await SendRawAsync(server, name, arguments);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        return McpToolText.FromStdioResult(result);
    }

    private static async Task<string> CallErrorAsync(McpServeProcess server, string name, object arguments)
    {
        var response = await SendRawAsync(server, name, arguments);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.True(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), response.GetRawText());
        return Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
    }

    private static string[] HugeLines(int count)
    {
        var line = "// " + new string('x', 96);
        return Enumerable.Repeat(line, count).Select(static l => l + "\n").ToArray();
    }

    private static int ExpectedCutLines(FreshnessStamp freshness, string snapshotId, string document, string[] lines)
    {
        var candidates = lines.Select((_, index) => string.Concat(lines.Take(index + 1))).ToList();
        var totalLines = lines.Length + 1;
        var best = 0;
        for (var count = 1; count <= totalLines; count++)
        {
            var rendered = McpGetSymbolFormatter.FormatLineWindow(snapshotId, freshness, true, document,
                1, count, totalLines, candidates[count - 1], count < totalLines, count < totalLines ? count + 1 : null, null);
            if (Utf8(rendered) <= DefaultCap)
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

        var firstLineText = await CallOkAsync(server, "lurp_get_symbol", new { file = document, start_line = 1, end_line = 1 });
        var firstFacts = McpReplyReader.ReadSourceFacts(firstLineText);
        var freshness = new FreshnessStamp(firstFacts.FreshnessState, "stat", 0, [], DateTime.MinValue, snapshotId, "documents_only");
        var expectedEnd = ExpectedCutLines(freshness, snapshotId, document, lines);
        Assert.InRange(expectedEnd, 1, 599);
        Assert.True(Utf8(firstLineText) <= DefaultCap);

        var pages = new List<string>();
        var next = 1;
        while (true)
        {
            var pageText = await CallOkAsync(server, "lurp_get_symbol", new { file = document, start_line = next });
            Assert.True(Utf8(pageText) <= DefaultCap, $"whole document page is {Utf8(pageText)} bytes");
            var page = McpReplyReader.ReadSourceFacts(pageText);
            pages.Add(page.SourceText);
            if (pages.Count == 1)
                Assert.Equal(expectedEnd, page.EndLine);
            Assert.Equal(lines.Length + 1, page.TotalLines);
            if (!page.Truncated)
                break;
            Assert.Equal("lurp_get_symbol", page.Continue!.Tool);
            next = int.Parse(page.Continue.RawArgs["start_line"], CultureInfo.InvariantCulture);
            Assert.Equal(page.EndLine + 1, next);
        }
        Assert.True(pages.Count >= 2);
        Assert.Equal(string.Concat(lines).TrimEnd('\n'), string.Join("\n", pages));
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

        var getSourceTooBig = await CallErrorAsync(server, "lurp_get_symbol", new { file = document, start_line = 1, context_lines = MaxContextLines + 1 });
        Assert.Contains("context_lines", getSourceTooBig, StringComparison.Ordinal);
        Assert.Contains(MaxContextLines.ToString(System.Globalization.CultureInfo.InvariantCulture), getSourceTooBig, StringComparison.Ordinal);
        var getSymbolTooBig = await CallErrorAsync(server, "lurp_get_symbol", new { symbol, view = "source", context_lines = MaxContextLines + 1 });
        Assert.Contains("context_lines", getSymbolTooBig, StringComparison.Ordinal);
        Assert.Contains(MaxContextLines.ToString(System.Globalization.CultureInfo.InvariantCulture), getSymbolTooBig, StringComparison.Ordinal);

        var sourceAtCapText = await CallOkAsync(server, "lurp_get_symbol", new { file = document, start_line = 1, context_lines = MaxContextLines });
        Assert.NotEmpty(McpReplyReader.ReadSourceFacts(sourceAtCapText).SourceText);
        var symbolAtCapText = await CallOkAsync(server, "lurp_get_symbol", new { symbol, view = "source", context_lines = MaxContextLines });
        Assert.NotEmpty(Assert.Single(McpReplyReader.ReadSymbol(symbolAtCapText).Items).SourceText!);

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
        for (var i = 0; i < 800; i++)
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

        void AssertPageFields(McpReplyReader.PageFact page, string tool)
        {
            Assert.True(page.Returned > 0, $"{tool}: missing page.returned");
            Assert.Equal("size", page.PageEnd);
            Assert.False(string.IsNullOrEmpty(page.NextCursor), $"{tool}: a size-ended page has no cursor");
        }

        void AssertSizeError(string message, int ceiling)
        {
            var match = System.Text.RegularExpressions.Regex.Match(message,
                @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the (\d+)-byte ceiling\. Narrow the scope or raise max_bytes\.$");
            Assert.True(match.Success, message);
            Assert.True(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) > ceiling, message);
            Assert.Equal(ceiling, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        var getSourceText = await CallOkAsync(server, "lurp_get_symbol", new { file = document, start_line = 1 });
        var getSource = McpReplyReader.ReadSourceFacts(getSourceText);
        Assert.True(Utf8(getSourceText) <= DefaultCap);
        Assert.True(getSource.Truncated);
        Assert.True(getSource.EndLine < getSource.TotalLines);

        var overDefault = await CallOkAsync(server, "lurp_get_symbol", new { file = document, start_line = 1, max_bytes = 50_000 });
        Assert.True(Utf8(overDefault) > DefaultCap);
        Assert.True(Utf8(overDefault) <= 50_000);

        var outlineText = await CallOkAsync(server, "lurp_get_symbol", new { file = document, limit = 500, max_bytes = 8_000 });
        var outline = McpReplyReader.ReadOutline(outlineText);
        Assert.True(Utf8(outlineText) <= DefaultCap);
        AssertPageFields(outline.Page, "outline");
        Assert.True(outline.Page.Total > outline.Declarations.Length);

        var searchText = await CallOkAsync(server, "lurp_search", new { query = "Caller", type = "symbol", limit = 500, max_bytes = 8_000 });
        var search = McpReplyReader.ReadSearch(searchText);
        Assert.True(Utf8(searchText) <= DefaultCap);
        AssertPageFields(search.Page, "search");
        Assert.True(search.Symbols.Length > 0);

        foreach (var type in new[] { "all", "source" })
        {
            var typedText = await CallOkAsync(server, "lurp_search", new { query = "Caller", type, limit = 500, max_bytes = 8_000 });
            var typed = McpReplyReader.ReadSearch(typedText);
            Assert.True(Utf8(typedText) <= DefaultCap, $"search type={type}: {Utf8(typedText)} bytes");
            Assert.Null(typed.Page.NextCursor);
            Assert.True(typed.Sources.Length + typed.Symbols.Length > 0, $"search type={type} returned nothing");
            if (type == "all")
                Assert.Equal("truncated", typed.Page.PageEnd);
        }

        var diagnosticsText = await CallOkAsync(server, "lurp_diagnostics", new { limit = 500 });
        var diagnostics = McpReplyReader.ReadDiagnostics(diagnosticsText);
        Assert.True(Utf8(diagnosticsText) <= DefaultCap);
        AssertPageFields(diagnostics.Page, "diagnostics");
        Assert.True(diagnostics.Page.Total > diagnostics.Diagnostics.Length);

        var deadText = await CallOkAsync(server, "lurp_dead_candidates", new { limit = 200, max_bytes = 8_000 });
        var dead = McpReplyReader.ReadDeadCandidates(deadText);
        Assert.True(Utf8(deadText) <= DefaultCap);
        AssertPageFields(dead.Page, "dead_candidates");
        Assert.True(dead.Page.Total > dead.Candidates.Length);

        var impactText = await CallOkAsync(server, "lurp_impact", new { symbol = target, direction = "upstream", limit = 500, max_bytes = 8_000 });
        var impact = McpReplyReader.ReadImpact(impactText);
        Assert.True(Utf8(impactText) <= DefaultCap);
        AssertPageFields(impact.Page, "impact");
        Assert.True(impact.Page.Total > impact.Symbols.Length);

        var queryText = await CallOkAsync(server, "lurp_query", new { symbol = target, direction = "incoming", limit = 500, max_bytes = 8_000 });
        var query = McpReplyReader.ReadQuery(queryText);
        Assert.True(Utf8(queryText) <= DefaultCap);
        AssertPageFields(query.Page, "query");
        Assert.NotNull(query.Counts);
        Assert.Equal(260, query.Page.Total);
        Assert.True(query.Rows!.Length < 260);

        var diffText = await CallOkAsync(server, "lurp_diff", new { from_snapshot = snapshotOne, to_snapshot = snapshotTwo, limit = 500, max_bytes = 8_000 });
        var diff = McpReplyReader.ReadDiff(diffText);
        Assert.True(Utf8(diffText) <= DefaultCap);
        AssertPageFields(diff.Page, "diff");
        Assert.True(diff.Page.Total > diff.Changes.Length);

        var symbolText = await CallOkAsync(server, "lurp_get_symbol", new { symbol = bigMethod, view = "source" });
        Assert.True(Utf8(symbolText) <= DefaultCap);
        var item = Assert.Single(McpReplyReader.ReadSymbol(symbolText).Items);
        Assert.True(item.SourceTruncated);
        Assert.Equal("lurp_get_symbol", item.Continue!.Tool);
        Assert.True(int.Parse(item.Continue.RawArgs["start_line"], CultureInfo.InvariantCulture) > 1);

        var contextText = await CallOkAsync(server, "lurp_context", new { symbol = bigMethod });
        Assert.True(Utf8(contextText) <= DefaultCap);
        Assert.Equal(McpReplyReader.CompactId(bigMethod), McpReplyReader.ReadContext(contextText).AnchorSymbolId);

        var contextTooBig = await CallErrorAsync(server, "lurp_context", new { symbol = bigMethod, content_budget = 50_000 });
        Assert.Contains("content_budget", contextTooBig, StringComparison.Ordinal);
        Assert.Contains("max_bytes", contextTooBig, StringComparison.Ordinal);
        Assert.Contains("50000", contextTooBig, StringComparison.Ordinal);
        Assert.Contains("16000", contextTooBig, StringComparison.Ordinal);

        var oneLine = await CallErrorAsync(server, "lurp_get_symbol", new { file = "src/CapProj/OneLine.cs", start_line = 1 });
        AssertSizeError(oneLine, DefaultCap);

        var navigateText = await CallOkAsync(server, "lurp_get_symbol", new { file = document, line = 3 });
        Assert.True(Utf8(navigateText) <= DefaultCap);
        AssertSizeError(await CallErrorAsync(server, "lurp_get_symbol", new { file = document, line = 3, max_bytes = 10 }), 10);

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

        var text = await CallOkAsync(server, "lurp_get_symbol", new { symbol, view = "source", max_bytes = reported });
        Assert.Equal(reported, Utf8(text));
        var item = Assert.Single(McpReplyReader.ReadSymbol(text).Items);
        Assert.True(item.SourceTruncated, text);
        Assert.Equal("public void Long() {", item.SourceText);
        Assert.Equal(4, int.Parse(item.Continue!.RawArgs["start_line"], CultureInfo.InvariantCulture));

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
        var symbol = ResolveSymbolId(snapshot, "global::CapSmall.Foo.Bar");
        using var server = await StartServerAsync();

        var calls = new (string Name, object Arguments)[]
        {
            ("lurp_get_symbol", new { symbol, view = "source" }),
            ("lurp_search", new { query = "Foo" }),
            ("lurp_diagnostics", new { }),
            ("lurp_dead_candidates", new { }),
            ("lurp_impact", new { symbol, direction = "upstream" }),
            ("lurp_query", new { symbol, direction = "incoming" }),
            ("lurp_diff", new { from_snapshot = snapshot, to_snapshot = snapshot }),
            ("lurp_context", new { symbol, sections = "all" })
        };

        using var beforeDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "SmallRepliesBefore.json")));
        foreach (var (name, arguments) in calls)
        {
            var text = await CallOkAsync(server, name, arguments);
            var before = beforeDocument.RootElement.GetProperty(name);
            AssertSmallFacts(name, text, before);
            Assert.True(Utf8(text) < Utf8(before.GetRawText()), $"{name}: compact reply is not smaller");
        }
        Assert.Equal(0, server.Close(5000));
    }

    private static void AssertSmallFacts(string name, string text, JsonElement before)
    {
        switch (name)
        {
            case "lurp_get_symbol":
            {
                var facts = McpReplyReader.ReadSymbol(text);
                var item = Assert.Single(facts.Items);
                var old = Assert.Single(before.GetProperty("items").EnumerateArray());
                Assert.Equal(McpReplyReader.CompactId(old.GetProperty("symbol_id").GetString()!), item.SymbolId);
                Assert.Equal(old.GetProperty("kind").GetString(), item.Kind);
                Assert.Equal(McpReplyReader.StripGlobal(old.GetProperty("fully_qualified_name").GetString()), item.FullyQualifiedName);
                var metadata = old.GetProperty("metadata");
                Assert.Equal(metadata.GetProperty("signature").GetString(), item.Signature);
                Assert.Equal(metadata.GetProperty("return_type").GetString(), item.Meta["return_type"]);
                Assert.Equal(metadata.GetProperty("accessibility").GetString(), item.Meta["accessibility"]);
                Assert.Equal(metadata.GetProperty("arity").GetInt32().ToString(CultureInfo.InvariantCulture), item.Meta["arity"]);
                Assert.Equal(old.GetProperty("source").GetString(), item.SourceText);
                var oldLocations = old.GetProperty("locations").EnumerateArray().Select(location => new SymbolLocationFact(
                    location.GetProperty("document_path").GetString()!, location.GetProperty("start_line").GetInt32(),
                    location.GetProperty("start_column").GetInt32(), location.GetProperty("end_line").GetInt32(),
                    location.GetProperty("end_column").GetInt32(), location.GetProperty("is_generated").GetBoolean())).ToArray();
                Assert.Equal(oldLocations, item.Locations);
                Assert.Equal(before.GetProperty("page").GetProperty("returned").GetInt32(), facts.Page!.Returned);
                Assert.Equal(before.GetProperty("page").GetProperty("total").GetInt32(), facts.Page.Total);
                break;
            }
            case "lurp_search":
            {
                var facts = McpReplyReader.ReadSearch(text);
                Assert.Equal(before.GetProperty("query").GetString(), facts.Query);
                Assert.Equal(before.GetProperty("type").GetString(), facts.Type);
                var oldResults = before.GetProperty("results").EnumerateArray().ToArray();
                var oldSources = oldResults.Where(r => r.GetProperty("type").GetString() == "source")
                    .Select(r => (r.GetProperty("document_path").GetString()!, SanitizeInline(r.GetProperty("snippet").GetString()!))).ToArray();
                Assert.Equal(oldSources, facts.Sources.Select(s => (s.DocumentPath, s.Snippet)));
                var oldSymbols = oldResults.Where(r => r.GetProperty("type").GetString() == "symbol")
                    .Select(r => (McpReplyReader.CompactId(r.GetProperty("symbol_id").GetString()!), r.GetProperty("kind").GetString()!, r.GetProperty("document_path").GetString(), r.GetProperty("start_line").GetInt32()));
                Assert.Equal(oldSymbols, facts.Symbols.Select(s => (s.SymbolId, s.Kind, s.DocumentPath, s.StartLine!.Value)));
                Assert.Equal(before.GetProperty("page").GetProperty("returned").GetInt32(), facts.Page.Returned);
                break;
            }
            case "lurp_diagnostics":
            {
                var facts = McpReplyReader.ReadDiagnostics(text);
                var expected = before.GetProperty("diagnostics").EnumerateArray().Select(d => new DiagnosticFact(
                    d.GetProperty("severity").GetString()!, d.GetProperty("id").GetString()!, d.GetProperty("project_name").GetString(),
                    d.GetProperty("document_path").GetString(), d.GetProperty("start_line").GetInt32(), d.GetProperty("start_column").GetInt32(),
                    d.GetProperty("end_line").GetInt32(), d.GetProperty("end_column").GetInt32(), !d.GetProperty("in_snapshot").GetBoolean(),
                    d.GetProperty("message").GetString()!)).ToArray();
                Assert.Equal(expected, facts.Diagnostics);
                Assert.Equal(before.GetProperty("page").GetProperty("returned").GetInt32(), facts.Page.Returned);
                break;
            }
            case "lurp_dead_candidates":
            {
                var facts = McpReplyReader.ReadDeadCandidates(text);
                Assert.Equal(before.GetProperty("dead_count").GetInt32(), facts.DeadCount);
                Assert.Equal(before.GetProperty("uncertain_count").GetInt32(), facts.UncertainCount);
                Assert.Equal(before.GetProperty("unresolved_count").GetInt32(), facts.UnresolvedCount);
                Assert.Empty(facts.Candidates);
                Assert.Equal(before.GetProperty("page").GetProperty("total").GetInt32(), facts.Page.Total);
                break;
            }
            case "lurp_impact":
            {
                var facts = McpReplyReader.ReadImpact(text);
                Assert.Equal(McpReplyReader.CompactId(before.GetProperty("symbol_id").GetString()!), facts.SymbolId);
                Assert.Equal(before.GetProperty("direction").GetString(), facts.Direction);
                Assert.Equal(before.GetProperty("max_depth").GetInt32(), facts.MaxDepth);
                Assert.Equal(before.GetProperty("limit").GetInt32(), facts.Limit);
                Assert.Null(facts.GroupsTotal);
                var expectedHops = before.GetProperty("hops").EnumerateArray().Select((hop, index) => (
                    index, McpReplyReader.CompactId(hop.GetProperty("source_symbol_id").GetString()!),
                    McpReplyReader.CompactId(hop.GetProperty("target_symbol_id").GetString()!), hop.GetProperty("edge_kind").GetString()!,
                    hop.GetProperty("provenance").GetString()!, hop.GetProperty("source_document").GetString(),
                    hop.GetProperty("source_line").GetInt32(), hop.GetProperty("source_end_line").GetInt32(), hop.GetProperty("site_count").GetInt32())).ToArray();
                Assert.Equal(expectedHops, facts.Hops.Select(hop => (hop.Index, hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind, hop.Provenance, hop.Document, hop.StartLine!.Value, hop.EndLine!.Value, hop.SiteCount)));
                var expectedSymbols = before.GetProperty("symbols").EnumerateArray().Select(symbol => (
                    McpReplyReader.CompactId(symbol.GetProperty("symbol_id").GetString()!), symbol.GetProperty("depth").GetInt32(),
                    symbol.GetProperty("shortest_path_count").GetInt32(), symbol.GetProperty("frontier").GetBoolean(),
                    string.Join(",", symbol.GetProperty("witness_path").GetProperty("hop_indexes").EnumerateArray().Select(i => i.GetInt32())))).ToArray();
                Assert.Equal(expectedSymbols, facts.Symbols.Select(symbol => (symbol.SymbolId, symbol.Depth, symbol.ShortestPathCount, symbol.Frontier, string.Join(",", symbol.HopIndexes))));
                Assert.Empty(facts.SemanticCauses);
                Assert.Equal(before.GetProperty("page").GetProperty("returned").GetInt32(), facts.Page.Returned);
                break;
            }
            case "lurp_query":
            {
                var facts = McpReplyReader.ReadQuery(text);
                var anchor = before.GetProperty("anchor");
                Assert.Equal(McpReplyReader.CompactId(anchor.GetProperty("symbol_id").GetString()!), facts.AnchorSymbolId);
                Assert.Equal(McpReplyReader.StripGlobal(anchor.GetProperty("fqn").GetString()), facts.AnchorFqn);
                Assert.Equal(anchor.GetProperty("kind").GetString(), facts.AnchorKind);
                Assert.Equal(anchor.GetProperty("project").GetString(), facts.Anchor.Project);
                Assert.Equal(anchor.GetProperty("signature").GetString(), facts.Anchor.Signature);
                Assert.Equal(anchor.GetProperty("line_count").GetInt32(), facts.Anchor.LineCount);
                var oldCounts = before.GetProperty("counts");
                AssertCount(oldCounts.GetProperty("symbols"), facts.Counts!.Symbols);
                AssertCount(oldCounts.GetProperty("relationships"), facts.Counts.Relationships);
                AssertCount(oldCounts.GetProperty("sites"), facts.Counts.Sites);
                var row = Assert.Single(facts.Rows!);
                var oldRow = Assert.Single(before.GetProperty("rows").EnumerateArray());
                Assert.Equal(oldRow.GetProperty("direction").GetString(), row.Direction);
                Assert.Equal(oldRow.GetProperty("dispatch_route").GetString(), row.DispatchRoute);
                Assert.Equal(oldRow.GetProperty("relation").GetString(), row.Relation);
                Assert.Equal(oldRow.GetProperty("provenance").GetString(), row.Provenance);
                Assert.Equal(McpReplyReader.CompactId(oldRow.GetProperty("symbol").GetProperty("symbol_id").GetString()!), row.SymbolId);
                Assert.Equal(oldRow.GetProperty("symbol").GetProperty("kind").GetString(), row.SymbolKind);
                Assert.Equal(oldRow.GetProperty("site_count").GetInt32(), row.SiteCount);
                var oldSite = Assert.Single(oldRow.GetProperty("sites").EnumerateArray());
                var site = Assert.Single(row.Sites);
                Assert.Equal((oldSite.GetProperty("document").GetString()!, oldSite.GetProperty("line").GetInt32(), oldSite.GetProperty("column").GetInt32(), oldSite.GetProperty("end_line").GetInt32(), oldSite.GetProperty("end_column").GetInt32()),
                    (site.Document, site.Line, site.Column, site.EndLine, site.EndColumn));
                Assert.Equal(before.GetProperty("page").GetProperty("total").GetInt32(), facts.Page.Total);
                break;
            }
            case "lurp_diff":
            {
                var facts = McpReplyReader.ReadDiff(text);
                Assert.Equal(before.GetProperty("skipped_comparisons").GetInt32(), facts.SkippedComparisons);
                Assert.Empty(facts.Changes);
                Assert.Equal(before.GetProperty("page").GetProperty("total").GetInt32(), facts.Page.Total);
                break;
            }
            case "lurp_context":
            {
                var facts = McpReplyReader.ReadContext(text);
                var capsule = before.GetProperty("capsule");
                var anchor = capsule.GetProperty("anchor");
                Assert.Equal(McpReplyReader.CompactId(anchor.GetProperty("symbol_id").GetString()!), facts.AnchorSymbolId);
                Assert.Equal(McpReplyReader.StripGlobal(anchor.GetProperty("fully_qualified_name").GetString()), facts.AnchorFqn);
                Assert.Equal(anchor.GetProperty("kind").GetString(), facts.AnchorKind);
                Assert.Equal(anchor.GetProperty("source").GetString(), facts.AnchorSource);
                Assert.Equal(anchor.GetProperty("intent").GetString(), facts.Intent);
                Assert.Equal(anchor.GetProperty("max_hops").GetInt32(), facts.AnchorMaxHops);
                var callers = facts.Sections["direct_callers"];
                var expectedCaller = Assert.Single(capsule.GetProperty("direct_callers").EnumerateArray());
                var actualCaller = Assert.Single(callers.Rows);
                Assert.Equal(McpReplyReader.CompactId(expectedCaller.GetProperty("symbol_id").GetString()!), actualCaller.SymbolId);
                Assert.Equal(expectedCaller.GetProperty("kind").GetString(), actualCaller.SymbolKind);
                var topology = capsule.GetProperty("topology").GetProperty("current");
                Assert.Equal(topology.GetProperty("incoming_symbol_count").GetInt32(), facts.Topology!.InSymbols);
                Assert.Equal(topology.GetProperty("outgoing_symbol_count").GetInt32(), facts.Topology.OutSymbols);
                Assert.Equal(topology.GetProperty("incoming_witness_path_count").GetInt32(), facts.Topology.InPaths);
                Assert.Equal(topology.GetProperty("outgoing_witness_path_count").GetInt32(), facts.Topology.OutPaths);
                Assert.Equal(topology.GetProperty("total_hop_count").GetInt32(), facts.Topology.TotalHops);
                var expectedPathHop = Assert.Single(Assert.Single(capsule.GetProperty("incoming_paths").EnumerateArray()).GetProperty("hops").EnumerateArray());
                var actualPathHop = Assert.Single(Assert.Single(facts.IncomingPaths).Hops);
                Assert.Equal(McpReplyReader.CompactId(expectedPathHop.GetProperty("source_symbol_id").GetString()!), actualPathHop.SourceSymbolId);
                Assert.Equal(McpReplyReader.CompactId(expectedPathHop.GetProperty("target_symbol_id").GetString()!), actualPathHop.TargetSymbolId);
                Assert.Equal(expectedPathHop.GetProperty("edge_kind").GetString(), actualPathHop.EdgeKind);
                Assert.Equal(expectedPathHop.GetProperty("provenance").GetString(), actualPathHop.Provenance);
                Assert.Equal(capsule.GetProperty("likely_change_sites").EnumerateArray().Select(site => (
                    site.GetProperty("path").GetString()!, site.GetProperty("rank").GetInt32(), site.GetProperty("role").GetString()!,
                    McpReplyReader.CompactId(site.GetProperty("symbol_id").GetString()!))),
                    facts.LikelyChangeSites.Select(site => (site.Path, site.Rank, site.Role, site.SymbolId)));
                Assert.Equal(capsule.GetProperty("affected_public_surfaces").EnumerateArray().Select(surface => (
                    McpReplyReader.CompactId(surface.GetProperty("symbol_id").GetString()!), surface.GetProperty("kind").GetString()!,
                    surface.GetProperty("from_tier").GetString()!, surface.GetProperty("document_path").GetString(),
                    surface.GetProperty("start_line").GetInt32(), surface.GetProperty("end_line").GetInt32())),
                    facts.AffectedSurfaceItems.Select(surface => (surface.SymbolId, surface.Kind, surface.FromTier, surface.Document, surface.StartLine!.Value, surface.EndLine!.Value)));
                var oldTfms = capsule.GetProperty("completeness").GetProperty("active_tfms");
                Assert.Equal(oldTfms.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!), facts.Completeness!.Tfms);
                break;
            }
        }
    }

    private static string SanitizeInline(string value) =>
        value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');

    private static void AssertCount(JsonElement old, QueryCountFact actual)
    {
        Assert.Equal(old.GetProperty("matched").GetInt32(), actual.Matched);
        Assert.Equal(old.GetProperty("excluded").GetInt32(), actual.Excluded);
        Assert.Equal(old.GetProperty("shown").GetInt32(), actual.Shown);
        Assert.Equal(old.GetProperty("shortened").GetInt32(), actual.Shortened);
        Assert.Equal(old.GetProperty("remaining").GetInt32(), actual.Remaining);
        Assert.Equal(old.GetProperty("exact").GetBoolean(), actual.Exact);
    }

    private static StatementTerms.Terms QueryStatementTerms(int callers)
    {
        var pages = Math.Max(1, (callers + 255) / 256) + 2;
        var later = callers > 256 ? 1 : 0;
        var sites = Math.Max(1, (callers + 1999) / 2000);
        return new StatementTerms.Terms(0, 2, 2, 1, 2, 1, 1, 1, pages, later, 2, 0, 2, sites, 8, 1, 0,
            23 + pages + later + sites, 0, 0, 0);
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
            var text = await CallOkAsync(server, tool, args);
            Assert.True(Utf8(text) <= DefaultCap, $"{tool} page {pages} has {Utf8(text)} bytes");
            McpReplyReader.PageFact page;
            IEnumerable<string> ids;
            if (nestedSymbol)
            {
                var facts = McpReplyReader.ReadQuery(text);
                page = facts.Page;
                ids = facts.Rows!.Select(row => row.SymbolId);
            }
            else
            {
                var facts = McpReplyReader.ReadImpact(text);
                page = facts.Page;
                ids = facts.Symbols.Select(symbol => symbol.SymbolId);
            }
            Assert.True(page.Returned >= 1, $"{tool} page {pages} made no progress");
            if (pages == 0)
            {
                Assert.Equal("size", page.PageEnd);
                Assert.Equal(callers, page.Total);
            }
            foreach (var id in ids)
                Assert.True(seen.Add(id), $"{tool}: duplicate symbol {id}");
            cursor = page.NextCursor;
            pages++;
            if (cursor is null)
            {
                Assert.Null(page.PageEnd);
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
            McpReplyReader.PageFact page;
            int itemCount;
            if (itemsProperty == "symbols")
            {
                var facts = McpReplyReader.ReadImpact(payload);
                page = facts.Page;
                itemCount = facts.Symbols.Length;
            }
            else
            {
                var facts = McpReplyReader.ReadQuery(payload);
                page = facts.Page;
                itemCount = facts.Rows!.Length;
            }
            var returned = page.Returned;
            Assert.Equal(callers, page.Total);
            Assert.Equal(returned, itemCount);
            Assert.InRange(returned, 1, callers);
            Assert.Equal(callers > returned ? "size" : null, page.PageEnd);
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
            ("lurp_get_symbol", new { symbol }),
            ("lurp_get_symbol", new { file = document }),
            ("lurp_impact", new { symbol, direction = "upstream" }),
            ("lurp_get_symbol", new { file = document, line = 3 }),
            ("lurp_query", new { symbol, direction = "incoming" }),
            ("lurp_search", new { query = "Foo" }),
            ("lurp_status", new { sections = "freshness" }),
            ("lurp_get_symbol", new { file = document, start_line = 1, end_line = 2 })
        };

        foreach (var (name, arguments) in calls)
        {
            var response = await SendRawAsync(server, name, arguments);
            var result = response.GetProperty("result");
            Assert.False(result.TryGetProperty("structuredContent", out _), $"{name}: returned structuredContent");
            var text = McpToolText.FromStdioResult(result);
            Assert.NotEmpty(text);
        }
        Assert.Equal(0, server.Close(5000));
    }
}
