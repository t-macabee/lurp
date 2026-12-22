using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpGetSymbolTests : IntegrationTestBase
{
    private async Task<string> IndexFixtureAsync()
    {
        CreateProject("SymProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace SymProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                }
                """
        });
        return await RunFullIndexAsync(DbPath);
    }

    private McpSessionContext CreateSession() => McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    [Fact]
    public void DescriptionNamesCliOnlyViews()
    {
        var description = typeof(GetSymbolTool).GetMethod(nameof(GetSymbolTool.LurpGetSymbol))!
            .GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("views are CLI-only", description, StringComparison.Ordinal);
        Assert.Contains("every reply carries the `metadata` object", description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSymbol_ThreeForms_ResolveIdentically()
    {
        var snap = await IndexFixtureAsync();
        string barId, barFqn, barDocId;
        using (var store = OpenStore(DbPath))
        {
            barId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("SymProj.Foo.Bar") == true);
            var info = store.GetSymbolInfo(barId, snap)!;
            barFqn = info.FullyQualifiedName!;
            barDocId = barId.Split('|')[0];
        }
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var jsonPipe = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "summary"));
        var jsonDoc = McpToolText.Of(tool.LurpGetSymbol(symbol: barDocId, view: "summary"));
        var jsonFqn = McpToolText.Of(tool.LurpGetSymbol(symbol: barFqn, view: "summary"));
        using var dPipe = JsonDocument.Parse(jsonPipe);
        using var dDoc = JsonDocument.Parse(jsonDoc);
        using var dFqn = JsonDocument.Parse(jsonFqn);
        var itemPipe = dPipe.RootElement.GetProperty("items")[0];
        Assert.Equal(itemPipe.GetProperty("symbol_id").GetString(), dDoc.RootElement.GetProperty("items")[0].GetProperty("symbol_id").GetString());
        Assert.Equal(itemPipe.GetProperty("symbol_id").GetString(), dFqn.RootElement.GetProperty("items")[0].GetProperty("symbol_id").GetString());
        Assert.True(dPipe.RootElement.TryGetProperty("freshness", out _));
        Assert.True(dPipe.RootElement.GetProperty("pinned").GetBoolean());
    }

    [Fact]
    public async Task GetSymbol_View_Variants_ReturnExpectedShape()
    {
        var snap = await IndexFixtureAsync();
        string barId;
        using (var store = OpenStore(DbPath))
            barId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("SymProj.Foo.Bar") == true);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var jsonSummary = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "summary"));
        using var dSummary = JsonDocument.Parse(jsonSummary);
        var summaryItem = dSummary.RootElement.GetProperty("items")[0];
        Assert.True(summaryItem.TryGetProperty("metadata", out var metadataSummary) && metadataSummary.ValueKind == JsonValueKind.Object);
        Assert.True(summaryItem.TryGetProperty("locations", out _));
        Assert.True(summaryItem.GetProperty("source").ValueKind == JsonValueKind.Null);

        var jsonSource = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source"));
        using var dSource = JsonDocument.Parse(jsonSource);
        Assert.True(dSource.RootElement.GetProperty("items")[0].TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(src.GetString()));

        var jsonCtx = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: 5));
        using var dCtx = JsonDocument.Parse(jsonCtx);
        Assert.True(dCtx.RootElement.GetProperty("items")[0].TryGetProperty("source", out _));
    }

    [Fact]
    public async Task GetSymbol_ExplicitSourceViews_MatchCliAndKeepLegacyViews()
    {
        var snap = await IndexFixtureAsync();
        string barId;
        using (var store = OpenStore(DbPath))
            barId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("SymProj.Foo.Bar") == true);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var expected = new Dictionary<string, string>
        {
            ["signature"] = "public void Bar()",
            ["body"] = "{}",
            ["declaration"] = "public void Bar() {}"
        };
        foreach (var (view, sourceText) in expected)
        {
            var json = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: view, context_lines: 5));
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(sourceText, doc.RootElement.GetProperty("items")[0].GetProperty("source").GetString());
            Assert.Equal(sourceText, await CliModeRunner.RunAsync("get-symbol",
                [$"--output-dir={Path.GetDirectoryName(DbPath)!}", $"--symbol={barId}", $"--view={view}", "--quiet"]));
        }

        var surrounding = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "surrounding", context_lines: 0));
        using var surroundingDoc = JsonDocument.Parse(surrounding);
        Assert.Equal("        public void Bar() {}\n", surroundingDoc.RootElement.GetProperty("items")[0].GetProperty("source").GetString());

        var source = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source"));
        using var sourceDoc = JsonDocument.Parse(source);
        Assert.Equal("public void Bar() {}", sourceDoc.RootElement.GetProperty("items")[0].GetProperty("source").GetString());
        var sourceContext = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: 0));
        using var sourceContextDoc = JsonDocument.Parse(sourceContext);
        Assert.Equal("        public void Bar() {}\n", sourceContextDoc.RootElement.GetProperty("items")[0].GetProperty("source").GetString());

        var retired = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "all")));
        Assert.Equal(McpErrorCode.InvalidParams, retired.ErrorCode);
        Assert.Equal("view=\"all\" was removed in contract 12; use view=\"source\".", retired.Message);

        foreach (var view in new[] { "metadata", "containing-type" })
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: view)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("view must be one of: summary, source, signature, body, declaration, surrounding.", ex.Message);
        }
    }

    [Fact]
    public async Task GetSymbol_SourceViewMatchesBeforeAllPayload()
    {
        var snap = await IndexFixtureAsync();
        string barId;
        using (var store = OpenStore(DbPath))
            barId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("SymProj.Foo.Bar") == true);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        (int? Context, string Expected)[] cases =
        [
            (null, """{"pinned":true,"symbol_id":"M:SymProj.Foo.Bar|SymProj, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null","doc_comment_id":"M:SymProj.Foo.Bar","assembly_identity":"SymProj, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null","kind":"Method","fully_qualified_name":"global::SymProj.Foo.Bar","metadata":{"return_type":"void","is_abstract":false,"is_virtual":false,"is_override":false,"is_static":false,"is_async":false,"accessibility":"Public","effective_accessibility":"Public","arity":0,"is_extension_method":false,"signature":"void Bar()"},"declaration_count":1,"is_partial":false,"locations":[{"document_path":"src/SymProj/Models.cs","start_line":3,"start_column":8,"end_line":3,"end_column":28,"is_generated":false}],"source":"public void Bar() {}","annotations":[]}"""),
            (0, """{"pinned":true,"symbol_id":"M:SymProj.Foo.Bar|SymProj, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null","doc_comment_id":"M:SymProj.Foo.Bar","assembly_identity":"SymProj, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null","kind":"Method","fully_qualified_name":"global::SymProj.Foo.Bar","metadata":{"return_type":"void","is_abstract":false,"is_virtual":false,"is_override":false,"is_static":false,"is_async":false,"accessibility":"Public","effective_accessibility":"Public","arity":0,"is_extension_method":false,"signature":"void Bar()"},"declaration_count":1,"is_partial":false,"locations":[{"document_path":"src/SymProj/Models.cs","start_line":3,"start_column":8,"end_line":3,"end_column":28,"is_generated":false}],"source":"        public void Bar() {}\n","annotations":[]}"""),
            (2, """{"pinned":true,"symbol_id":"M:SymProj.Foo.Bar|SymProj, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null","doc_comment_id":"M:SymProj.Foo.Bar","assembly_identity":"SymProj, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null","kind":"Method","fully_qualified_name":"global::SymProj.Foo.Bar","metadata":{"return_type":"void","is_abstract":false,"is_virtual":false,"is_override":false,"is_static":false,"is_async":false,"accessibility":"Public","effective_accessibility":"Public","arity":0,"is_extension_method":false,"signature":"void Bar()"},"declaration_count":1,"is_partial":false,"locations":[{"document_path":"src/SymProj/Models.cs","start_line":3,"start_column":8,"end_line":3,"end_column":28,"is_generated":false}],"source":"namespace SymProj {\n    public class Foo {\n        public void Bar() {}\n        public void Caller() { Bar(); }\n    }\n","annotations":[]}""")
        ];

        foreach (var item in cases)
        {
            var text = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: item.Context));
            var root = JsonNode.Parse(text)!.AsObject();
            Assert.True(root.ContainsKey("freshness"), "Missing freshness in source payload.");
            Assert.True(root.ContainsKey("snapshot_id"), "Missing snapshot_id in source payload.");
            var actual = root["items"]![0]!.AsObject();
            actual.Remove("requested");
            var expected = JsonNode.Parse(item.Expected)!;
            expected.AsObject().Remove("pinned");
            var contextText = item.Context is int context ? context.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
            Assert.True(JsonNode.DeepEquals(expected, actual), $"Source payload differs from the before all payload for context {contextText}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public async Task GetSymbol_SnapshotMismatch_AndInvalidView()
    {
        var snap = await IndexFixtureAsync();
        string barId;
        using (var store = OpenStore(DbPath))
            barId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("SymProj.Foo.Bar") == true);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var ex1 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: barId, snapshot_id: "bad")));
        Assert.Equal(McpErrorCode.InvalidParams, ex1.ErrorCode);
        Assert.Equal("snapshot 'bad' not found.", ex1.Message);
        var ex2 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "NonExistent.Symbol")));
        Assert.Equal(McpErrorCode.InvalidParams, ex2.ErrorCode);
        Assert.Equal($"Symbol 'NonExistent.Symbol' not found in snapshot '{snap}'. {HandlerBootstrap.AcceptedSymbolFormsText}", ex2.Message);
        var ex3 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "invalid")));
        Assert.Equal(McpErrorCode.InvalidParams, ex3.ErrorCode);
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("source")]
    [InlineData("signature")]
    [InlineData("body")]
    [InlineData("declaration")]
    [InlineData("surrounding")]
    public async Task GetSymbol_NegativeContextLines_NamesContextLines(string view)
    {
        var snap = await IndexFixtureAsync();
        string barId;
        using (var store = OpenStore(DbPath))
            barId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("SymProj.Foo.Bar") == true);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: view, context_lines: -1)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("context_lines must be a non-negative integer.", ex.Message);
    }

    [Fact]
    public async Task ResumedSymbolsPageSkipsPriorItems()
    {
        CreateProject("S", new Dictionary<string, string>
        {
            ["C.cs"] = """
                namespace S {
                    public class C {
                        public void Big0() {}
                    }
                }
                """
        });
        var snap = await RunFullIndexAsync(DbPath);
        string big0;
        using (var store = OpenStore(DbPath))
            big0 = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("S.C.Big0", StringComparison.Ordinal) == true);

        var sessionArgs = McpStatementProbe.SessionArgs(SolutionPath, Path.GetDirectoryName(DbPath)!);
        var batch = new[] { big0, "M:Sym.Missing.One", "M:Sym.Missing.Two" };
        using var probe = new McpStatementProbe(sessionArgs);
        var page1 = probe.Trace("lurp_get_symbol", new Dictionary<string, object?>
        {
            ["symbols"] = batch,
            ["view"] = "summary",
            ["max_bytes"] = 1600
        });
        using var doc1 = JsonDocument.Parse(page1.Payload);
        var cursor = doc1.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));
        Assert.Equal(1, doc1.RootElement.GetProperty("items").GetArrayLength());

        var page2 = probe.Trace("lurp_get_symbol", new Dictionary<string, object?>
        {
            ["symbols"] = batch,
            ["view"] = "summary",
            ["max_bytes"] = 1600,
            ["cursor"] = cursor
        });
        var terms = StatementTerms.Classify(page2.Statements);
        Assert.Equal(0, terms.AnnotationReads);
        Assert.Equal(0, terms.SpanReads);
        using var doc2 = JsonDocument.Parse(page2.Payload);
        var items2 = doc2.RootElement.GetProperty("items");
        Assert.Equal(2, items2.GetArrayLength());
        Assert.Equal("M:Sym.Missing.One", items2[0].GetProperty("requested")[0].GetString());
        Assert.True(items2[0].TryGetProperty("error", out _));
        Assert.Equal("M:Sym.Missing.Two", items2[1].GetProperty("requested")[0].GetString());
        Assert.True(items2[1].TryGetProperty("error", out _));
    }
}
