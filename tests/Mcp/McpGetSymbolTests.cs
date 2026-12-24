using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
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
        Assert.Contains("every symbol reply carries the `metadata` object", description, StringComparison.Ordinal);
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

    private const string OutlineFixtureSource = """
        namespace OutlineProj {
            /// <summary>Class A</summary>
            public class ClassA {
                /// <summary>Method one</summary>
                public void MethodOne() {}
                public void MethodTwo(int x) {}
            }
            public class ClassB {
                public void BMethod() {}
            }
            // extra declarations to test pagination
            public class ClassC {
                public void CMethod() {}
            }
        }
        """;

    private async Task<(string SnapshotId, string Document)> IndexOutlineFixtureAsync()
    {
        CreateProject("OutlineProj", new Dictionary<string, string> { ["Models.cs"] = OutlineFixtureSource });
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var document = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Models.cs"));
        return (snapshotId, document);
    }

    private async Task<(string SnapshotId, string Document)> IndexNavFixtureAsync()
    {
        CreateProject("NavProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace NavProj;
                public class Box
                {
                    public void Target()
                    {
                        var x = 1;
                        var y = 2;
                    }
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var document = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Models.cs"));
        return (snapshotId, document);
    }

    [Fact]
    public async Task GetSymbol_FileAndLine_ResolvesDeclarationWithViews()
    {
        var (snapshotId, document) = await IndexNavFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        foreach (var view in new[] { "summary", "source", "signature", "body", "declaration", "surrounding" })
        {
            var json = McpToolText.Of(tool.LurpGetSymbol(file: document, line: 6, view: view, context_lines: 0));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal(snapshotId, root.GetProperty("snapshot_id").GetString());
            Assert.Equal(document, root.GetProperty("document").GetString());
            var target = root.GetProperty("target");
            var item = root.GetProperty("items")[0];
            Assert.Equal(target.GetProperty("symbol_id").GetString(), item.GetProperty("symbol_id").GetString());
            Assert.Equal("M:NavProj.Box.Target", SymbolId.DocCommentIdOf(item.GetProperty("symbol_id").GetString()!));
            Assert.True(target.TryGetProperty("full_start", out _));
            Assert.True(target.TryGetProperty("full_end", out _));
            Assert.Equal(4, target.GetProperty("start_line").GetInt32());
            Assert.Equal(8, target.GetProperty("end_line").GetInt32());
            Assert.Equal(1, root.GetProperty("page").GetProperty("returned").GetInt32());
            Assert.Equal(1, root.GetProperty("page").GetProperty("total").GetInt32());
            Assert.True(item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object);

            if (view == "summary")
            {
                Assert.Equal(JsonValueKind.Null, item.GetProperty("source").ValueKind);
                continue;
            }

            var source = item.GetProperty("source").GetString();
            Assert.False(string.IsNullOrEmpty(source));
            var symbolJson = McpToolText.Of(tool.LurpGetSymbol(symbol: target.GetProperty("symbol_id").GetString()!, view: view, context_lines: 0));
            using var symbolDoc = JsonDocument.Parse(symbolJson);
            Assert.Equal(symbolDoc.RootElement.GetProperty("items")[0].GetProperty("source").GetString(), source);

            if (view is "signature" or "body" or "declaration" or "surrounding")
            {
                var cli = await CliModeRunner.RunAsync("get-symbol",
                    [$"--output-dir={Path.GetDirectoryName(DbPath)!}", $"--symbol={target.GetProperty("symbol_id").GetString()!}", $"--view={view}", "--context-lines=0", "--quiet"]);
                Assert.Equal(cli, source);
            }
        }
    }

    [Fact]
    public async Task GetSymbol_FileLineAndColumn_DisambiguatesSameLineDeclarations()
    {
        CreateProject("ColumnProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ColumnProj;
                public class SameLine
                {
                    public int A, B;
                    public int Prop { get; set; }
                    public void Method()
                    {

                    }
                }
                """
        });
        await RunFullIndexAsync(DbPath);
        string document;
        using (var store = OpenStore(DbPath))
            document = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.Contains("Models.cs"));
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        string Resolve(int line, int column)
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, line: line, column: column)));
            return doc.RootElement.GetProperty("target").GetProperty("symbol_id").GetString()!;
        }

        Assert.Equal("F:ColumnProj.SameLine.A", SymbolId.DocCommentIdOf(Resolve(4, 15)));
        Assert.Equal("F:ColumnProj.SameLine.B", SymbolId.DocCommentIdOf(Resolve(4, 18)));
        Assert.Equal("M:ColumnProj.SameLine.get_Prop", SymbolId.DocCommentIdOf(Resolve(5, 22)));
        Assert.Equal("M:ColumnProj.SameLine.set_Prop(System.Int32)", SymbolId.DocCommentIdOf(Resolve(5, 27)));
        Assert.Equal("M:ColumnProj.SameLine.Method", SymbolId.DocCommentIdOf(Resolve(8, 0)));

        using (var empty = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, line: 8, column: 1))))
        {
            Assert.Equal(0, empty.RootElement.GetProperty("items").GetArrayLength());
            Assert.False(empty.RootElement.TryGetProperty("target", out var target) && target.ValueKind != JsonValueKind.Null);
        }
        using (var beyond = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, line: 4, column: 999))))
        {
            Assert.Equal(0, beyond.RootElement.GetProperty("items").GetArrayLength());
            Assert.False(beyond.RootElement.TryGetProperty("target", out var target) && target.ValueKind != JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task GetSymbol_FileAndLine_NoDeclaration_ReturnsEmptySuccess_AndUnknownFileErrors()
    {
        var (snapshotId, document) = await IndexNavFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        foreach (var line in new[] { 1, 9999 })
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, line: line)));
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
            Assert.Equal(0, doc.RootElement.GetProperty("page").GetProperty("returned").GetInt32());
            Assert.False(doc.RootElement.TryGetProperty("target", out var target) && target.ValueKind != JsonValueKind.Null);
            Assert.Equal(document, doc.RootElement.GetProperty("document").GetString());
        }

        var missing = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(file: "missing.cs", line: 1)));
        Assert.Equal(McpErrorCode.InvalidParams, missing.ErrorCode);
        Assert.Equal(DocumentMessages.NotFound("missing.cs", snapshotId), missing.Message);
    }

    [Fact]
    public async Task GetSymbol_FileAndLine_SourceTruncated_EmitsContinueWithGetSymbol()
    {
        CreateProject("TruncProj", new Dictionary<string, string>
        {
            ["Long.cs"] = """
                namespace TruncProj;
                public class Holder
                {
                    public int Large()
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
                """
        });
        await RunFullIndexAsync(DbPath);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);
        string document;
        using (var store = OpenStore(DbPath))
            document = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.Contains("Long.cs"));

        var full = McpToolText.Of(tool.LurpGetSymbol(file: document, line: 8, view: "source"));
        var cap = Encoding.UTF8.GetByteCount(full) - 1;
        var cutJson = McpToolText.Of(tool.LurpGetSymbol(file: document, line: 8, view: "source", max_bytes: cap));
        using var cutDoc = JsonDocument.Parse(cutJson);
        var item = cutDoc.RootElement.GetProperty("items")[0];
        Assert.True(item.GetProperty("source_truncated").GetBoolean());
        var continuation = item.GetProperty("continue_with");
        Assert.Equal("lurp_get_symbol", continuation.GetProperty("tool").GetString());
        Assert.Equal(document, continuation.GetProperty("file").GetString());
        var nextLine = continuation.GetProperty("start_line").GetInt32();
        Assert.True(nextLine > 4);
        Assert.True(nextLine < 15);

        using var rest = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(
            file: continuation.GetProperty("file").GetString()!, start_line: nextLine)));
        var tail = rest.RootElement.GetProperty("source").GetString()!;
        Assert.Contains("return a + b + c + d + e + f + g + h;", tail, StringComparison.Ordinal);
        Assert.Contains("}", tail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlineReturnsOrderedDeclarationsWithLines()
    {
        var (snapshotId, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document)));
        Assert.Equal(snapshotId, doc.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(document, doc.RootElement.GetProperty("document").GetString());
        (string? Fqn, string? Kind, int Start, int Signature, int Name, int End)[] expected =
        [
            ("global::OutlineProj.ClassA", "Type", 2, 2, 3, 7),
            ("global::OutlineProj.ClassA.MethodOne", "Method", 4, 4, 5, 5),
            ("global::OutlineProj.ClassA.MethodTwo", "Method", 6, 6, 6, 6),
            ("global::OutlineProj.ClassB", "Type", 8, 8, 8, 10),
            ("global::OutlineProj.ClassB.BMethod", "Method", 9, 9, 9, 9),
            ("global::OutlineProj.ClassC", "Type", 11, 11, 12, 14),
            ("global::OutlineProj.ClassC.CMethod", "Method", 13, 13, 13, 13)
        ];
        var actual = doc.RootElement.GetProperty("declarations").EnumerateArray().Select(row => (
            row.GetProperty("fully_qualified_name").GetString(),
            row.GetProperty("kind").GetString(),
            row.GetProperty("start_line").GetInt32(),
            row.GetProperty("signature_start_line").GetInt32(),
            row.GetProperty("name_start_line").GetInt32(),
            row.GetProperty("end_line").GetInt32()));
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Length, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlineIncludeGenerated_DefaultFalseAndTrue()
    {
        var (_, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        using var falseDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, include_generated: false)));
        var decls = falseDoc.RootElement.GetProperty("declarations");
        foreach (var el in decls.EnumerateArray())
            Assert.False(el.GetProperty("is_generated").GetBoolean());
        using var defaultDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document)));
        Assert.Equal(decls.GetArrayLength(), defaultDoc.RootElement.GetProperty("declarations").GetArrayLength());

        using var trueDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, include_generated: true)));
        var countFalse = decls.GetArrayLength();
        var countTrue = trueDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32();
        Assert.True(countTrue >= countFalse);
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlinePagination_WalkEqualsWholeSet()
    {
        var (_, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        using var fullDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, limit: 100)));
        var fullDecls = fullDoc.RootElement.GetProperty("declarations").EnumerateArray()
            .Select(e => e.GetProperty("symbol_id").GetString()!).ToList();
        var total = fullDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32();

        var collected = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, limit: 1, cursor: cursor)));
            foreach (var el in doc.RootElement.GetProperty("declarations").EnumerateArray())
                collected.Add(el.GetProperty("symbol_id").GetString()!);
            cursor = doc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
            Assert.Equal(total, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
            pages++;
            if (pages > 20)
                break;
        } while (!string.IsNullOrEmpty(cursor));

        Assert.Equal(fullDecls, collected);
        Assert.Equal(collected.Count, collected.Distinct().Count());
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlineCursorMismatch_AndUnknownFile_ThrowInvalidParams()
    {
        var (_, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        using var first = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, limit: 1)));
        var cursor = first.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));

        var mismatch = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(tool.LurpGetSymbol(file: document, include_generated: true, limit: 1, cursor: cursor)));
        Assert.Equal(McpErrorCode.InvalidParams, mismatch.ErrorCode);
        Assert.Contains("Cursor does not match", mismatch.Message, StringComparison.Ordinal);

        var missing = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(file: "NotExist/Fake.cs")));
        Assert.Equal(McpErrorCode.InvalidParams, missing.ErrorCode);
        Assert.Contains("not found", missing.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlinePartialAndRecord_ExcludesCompilerSynthesizedMembers()
    {
        CreateProject("PartialProj", new Dictionary<string, string>
        {
            ["Partial.cs"] = """
                namespace PartialProj {
                    public partial class PartialClass {
                        public void PartOne() {}
                    }
                    public class RegularClass {
                        public void Regular() {}
                    }
                }
                """,
            ["Partial2.cs"] = """
                namespace PartialProj {
                    public partial class PartialClass {
                        public void PartTwo() {}
                    }
                }
                """
        });
        CreateProject("OutlineRecordProj", new Dictionary<string, string>
        {
            ["Record.cs"] = """
                namespace OutlineRecordProj {
                    public sealed record R(int A);
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        string partialDoc, recordDoc;
        using (var store = OpenStore(DbPath))
        {
            var keys = store.GetDocumentVersionIdsByPath(snapshot).Keys;
            partialDoc = keys.First(k => k.Contains("PartialProj") && k.EndsWith("Partial.cs", StringComparison.Ordinal));
            recordDoc = keys.First(k => k.Contains("Record.cs"));
        }
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: partialDoc))))
        {
            var decls = doc.RootElement.GetProperty("declarations").EnumerateArray().ToList();
            Assert.Contains(decls, e => e.GetProperty("fully_qualified_name").GetString()!.Contains("PartialClass") && e.GetProperty("is_partial").GetBoolean());
            var regular = decls.First(e => e.GetProperty("fully_qualified_name").GetString()!.Contains("RegularClass"));
            Assert.False(regular.GetProperty("is_partial").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: recordDoc))))
        {
            var actual = doc.RootElement.GetProperty("declarations").EnumerateArray()
                .Select(e => e.GetProperty("symbol_id").GetString()!)
                .Select(static id => id[..id.IndexOf('|')])
                .ToHashSet(StringComparer.Ordinal);
            var source = File.ReadAllText(Path.Combine(TestDir, recordDoc));
            var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                "OutlineRecordProj",
                [syntaxTree],
                [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
            var recordType = compilation.GetTypeByMetadataName("OutlineRecordProj.R")!;
            var expected = new Microsoft.CodeAnalysis.ISymbol[] { recordType }
                .Concat(recordType.GetMembers().Where(static m => !m.IsImplicitlyDeclared))
                .Select(static symbol => symbol.GetDocumentationCommentId()!)
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(expected, actual);
        }
    }

    private async Task<(string SnapshotId, string GeneratedDocument)> IndexGeneratedFixtureAsync()
    {
        const string project = "GenProj";
        CreateProject(project, new Dictionary<string, string>
        {
            ["Caller.cs"] = """
                namespace GenProj;
                public static class Caller
                {
                    public static int Run() => Gen.M();
                }
                """
        });
        var projectFile = Path.Combine(TestDir, "src", project, project + ".csproj");
        var lines = new[]
        {
            "namespace GenProj",
            "{",
            "public static class Gen",
            "{",
            "public static int M() { return 1%3B }",
            "}",
            "}"
        };
        var items = string.Join("\n", lines.Select(line => $"    <_GenLine Include=\"{line}\" />"));
        File.WriteAllText(projectFile, File.ReadAllText(projectFile).Replace("</Project>", $$"""
              <ItemGroup>
            {{items}}
              </ItemGroup>
              <Target Name="WriteGen" BeforeTargets="CoreCompile">
                <WriteLinesToFile File="$(IntermediateOutputPath)Extra/Gen.cs" Lines="@(_GenLine)" Overwrite="true" WriteOnlyWhenDifferent="true" />
                <ItemGroup>
                  <Compile Include="$(IntermediateOutputPath)Extra/Gen.cs" />
                </ItemGroup>
              </Target>
            </Project>
            """, StringComparison.Ordinal));
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var generated = store.GetDocumentVersionIdsByPath(snapshot).Keys
            .First(k => k.Contains("/~generated/", StringComparison.Ordinal) && k.EndsWith("Extra/Gen.cs", StringComparison.Ordinal));
        return (snapshot, generated);
    }

    [Fact]
    public async Task GetSymbol_GeneratedDocument_SupportsOutlineNavigateSymbolAndLineWindow()
    {
        var (snapshotId, genPath) = await IndexGeneratedFixtureAsync();
        Assert.Contains("~generated", genPath, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(TestDir, genPath)));
        string genSymbolId;
        using (var store = OpenStore(DbPath))
            genSymbolId = store.GetSymbolIdsInSnapshot(snapshotId).First(id => id.StartsWith("M:GenProj.Gen.M|", StringComparison.Ordinal));

        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        int methodLine;
        using (var outline = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: genPath, include_generated: true))))
        {
            var declarations = outline.RootElement.GetProperty("declarations").EnumerateArray().ToList();
            Assert.Contains(declarations, d => d.GetProperty("symbol_id").GetString() == genSymbolId);
            methodLine = declarations.Single(d => d.GetProperty("symbol_id").GetString() == genSymbolId).GetProperty("start_line").GetInt32();
        }
        using (var hiddenOutline = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: genPath))))
        {
            Assert.Equal(0, hiddenOutline.RootElement.GetProperty("declarations").GetArrayLength());
        }

        using (var navigate = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: genPath, line: methodLine, include_generated: true, view: "source"))))
        {
            var item = navigate.RootElement.GetProperty("items")[0];
            Assert.Equal(genSymbolId, item.GetProperty("symbol_id").GetString());
            Assert.Contains("public static int M()", item.GetProperty("source").GetString(), StringComparison.Ordinal);
            Assert.Equal(genSymbolId, navigate.RootElement.GetProperty("target").GetProperty("symbol_id").GetString());
        }
        using (var hiddenNavigate = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: genPath, line: methodLine))))
        {
            Assert.Equal(0, hiddenNavigate.RootElement.GetProperty("items").GetArrayLength());
            Assert.False(hiddenNavigate.RootElement.TryGetProperty("target", out var target) && target.ValueKind != JsonValueKind.Null);
        }

        using (var symbol = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(symbol: genSymbolId, include_generated: true, view: "source"))))
        {
            Assert.Contains("public static int M()", symbol.RootElement.GetProperty("items")[0].GetProperty("source").GetString(), StringComparison.Ordinal);
        }

        const string expectedWindow = "namespace GenProj\n{\npublic static class Gen\n{\npublic static int M() { return 1; }\n";
        using (var window = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: genPath, start_line: 1, end_line: 5))))
        {
            Assert.Equal(expectedWindow, window.RootElement.GetProperty("source").GetString()!.Replace("\r\n", "\n", StringComparison.Ordinal));
            Assert.False(window.RootElement.GetProperty("truncated").GetBoolean());
            Assert.Equal(1, window.RootElement.GetProperty("start_line").GetInt32());
            Assert.Equal(5, window.RootElement.GetProperty("end_line").GetInt32());
        }
    }

    [Fact]
    public async Task GetSymbol_LineWindow_TruncationAndContinuation_ReconstructsWholeRange()
    {
        var lines = Enumerable.Range(1, 80).Select(i => $"// line {i:D2} " + new string('x', 70)).ToList();
        var content = string.Join("\n", lines) + "\n";
        CreateProject("WindowProj", new Dictionary<string, string> { ["Lines.cs"] = content });
        await RunFullIndexAsync(DbPath);
        string document;
        using (var store = OpenStore(DbPath))
            document = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.Contains("Lines.cs"));
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        using var fullDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1)));
        var full = fullDoc.RootElement.GetProperty("source").GetString()!;
        Assert.Equal(content, full);

        var collected = new System.Text.StringBuilder();
        var start = 1;
        var guard = 0;
        while (true)
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: start, max_bytes: 1000)));
            var root = doc.RootElement;
            collected.Append(root.GetProperty("source").GetString()!);
            if (!root.GetProperty("truncated").GetBoolean())
                break;
            var cont = root.GetProperty("continue_with");
            Assert.Equal("lurp_get_symbol", cont.GetProperty("tool").GetString());
            Assert.Equal(document, cont.GetProperty("file").GetString());
            Assert.Equal(root.GetProperty("end_line").GetInt32() + 1, cont.GetProperty("start_line").GetInt32());
            start = cont.GetProperty("start_line").GetInt32();
            Assert.True(++guard < 200);
        }
        Assert.Equal(full, collected.ToString());
    }

    [Fact]
    public async Task GetSymbol_LineWindow_ValidationAndBounds()
    {
        const string document = "src/WinProj/Five.cs";
        CreateProject("WinProj", new Dictionary<string, string>
        {
            ["Five.cs"] = "// l1\n// l2\n// l3\n// l4\n// l5\n"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var range = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 99)));
        Assert.Equal(McpErrorCode.InvalidParams, range.ErrorCode);
        Assert.Equal($"start_line 99 is beyond the last line (6) of '{document}'.", range.Message);

        using (var clamped = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, end_line: 99))))
        {
            Assert.Equal(6, clamped.RootElement.GetProperty("end_line").GetInt32());
            Assert.Equal(6, clamped.RootElement.GetProperty("total_lines").GetInt32());
        }
        using (var expanded = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 3, end_line: 3, context_lines: 2))))
        {
            Assert.Equal(1, expanded.RootElement.GetProperty("start_line").GetInt32());
            Assert.Equal(5, expanded.RootElement.GetProperty("end_line").GetInt32());
        }
        using (var clampedContext = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, end_line: 2, context_lines: 5))))
        {
            Assert.Equal(1, clampedContext.RootElement.GetProperty("start_line").GetInt32());
            Assert.Equal(6, clampedContext.RootElement.GetProperty("end_line").GetInt32());
        }
        var missing = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(file: "src/WinProj/Missing.cs", start_line: 1)));
        Assert.Equal(McpErrorCode.InvalidParams, missing.ErrorCode);
        Assert.Equal(DocumentMessages.NotFound("src/WinProj/Missing.cs", snapshotId), missing.Message);
    }

    [Fact]
    public async Task GetSymbol_InvalidParameterCombinations_ReturnNamedErrors()
    {
        const string document = "src/InvProj/Models.cs";
        CreateProject("InvProj", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace InvProj { public class Foo { public void Bar() {} } }"
        });
        await RunFullIndexAsync(DbPath);
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        void AssertError(Action call, string message)
        {
            var ex = Assert.Throws<McpProtocolException>(call);
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal(message, ex.Message);
        }

        const string selector = "Provide exactly one of symbol, symbols, or file.";
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", symbols: ["B"])), selector);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", file: document)), selector);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbols: ["A"], file: document)), selector);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol()), selector);

        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(line: 1)), "line requires file.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", line: 1)), "line requires file.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(column: 0)), "column requires file and line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", column: 0)), "column requires file and line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(start_line: 1)), "start_line and end_line require file.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(end_line: 5)), "start_line and end_line require file.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", start_line: 1)), "start_line and end_line require file.");

        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: "")), "file must be a non-empty string.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: "   ")), "file must be a non-empty string.");

        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: 1, start_line: 1)), "line cannot be combined with start_line or end_line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: 1, end_line: 5)), "line cannot be combined with start_line or end_line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, column: 0)), "column requires line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: 0)), "line must be a positive integer.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: -1)), "line must be a positive integer.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: 1, column: -1)), "column must be a non-negative integer.");

        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 0)), "start_line must be a positive integer (>=1).");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, end_line: 0)), "end_line must be a positive integer (>=1).");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 8, end_line: 5)), "start_line must be <= end_line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, context_lines: -1)), "context_lines must be a non-negative integer.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, context_lines: 476)), "context_lines must be <= 475.");

        const string limitMessage = "limit is only valid in file outline mode (file without line, start_line, or end_line).";
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", limit: 10)), limitMessage);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbols: ["A"], limit: 10)), limitMessage);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: 1, limit: 10)), limitMessage);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, limit: 10)), limitMessage);

        const string cursorMessage = "cursor is only valid with symbols or file outline mode.";
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, line: 1, cursor: "abc")), cursorMessage);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, cursor: "abc")), cursorMessage);
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(symbol: "A", cursor: "abc")), cursorMessage);

        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, view: "source")), "view cannot be used in file outline mode (pass line, symbol, or symbols).");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, context_lines: 2)), "context_lines cannot be used in file outline mode.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: 1, view: "source")), "view cannot be combined with start_line or end_line.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, limit: 0)), "limit must be a positive integer.");
        AssertError(() => McpToolText.Of(tool.LurpGetSymbol(file: document, limit: 501)), "limit must be <= 500.");
    }

    [Fact]
    public void SurvivingMcpTools_DoNotMentionRetiredToolsInDescriptions()
    {
        var retired = new[]
        {
            "lurp_grep", "lurp_get_source", "lurp_outline", "lurp_navigate",
            "lurp_timings", "lurp_get_annotations", "lurp_retract_annotation"
        };
        var types = McpServeHandler.ReadToolTypes.Concat(McpServeHandler.WriteToolTypes);
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var toolDescription = method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
                foreach (var name in retired)
                    Assert.DoesNotContain(name, toolDescription, StringComparison.Ordinal);
                foreach (var parameter in method.GetParameters())
                {
                    var description = parameter.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
                    foreach (var name in retired)
                        Assert.DoesNotContain(name, description, StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void SourceLineMap_Utf8OffsetForColumn_HandlesMultiByteAndSurrogates()
    {
        var line = "aé😀b";
        var lineBytes = Encoding.UTF8.GetBytes(line);
        var content = Encoding.UTF8.GetBytes(line + "\nnext");
        var lineStart = 0;
        var lineEnd = lineBytes.Length + 1;
        var hasNextLine = true;

        Assert.Equal(0, SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, 0));
        Assert.Equal(1, SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, 1));
        Assert.Equal(3, SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, 2));
        Assert.Equal(3, SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, 3));
        Assert.Equal(7, SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, 4));
        Assert.Null(SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, 5));
        Assert.Null(SourceLineMap.Utf8OffsetForColumn(content, lineStart, lineEnd, hasNextLine, -1));

        var secondStart = lineEnd;
        var secondEnd = content.Length;
        Assert.Equal(secondStart, SourceLineMap.Utf8OffsetForColumn(content, secondStart, secondEnd, false, 0));
        Assert.Equal(secondStart + 2, SourceLineMap.Utf8OffsetForColumn(content, secondStart, secondEnd, false, 2));
        Assert.Null(SourceLineMap.Utf8OffsetForColumn(content, secondStart, secondEnd, false, 4));
    }

    [Fact]
    public async Task GetSymbol_LineWindow_BoundedTruncation_ContinueWithCarriesEndLine()
    {
        var lines = Enumerable.Range(1, 30).Select(i => $"// line {i:D2} " + new string('x', 70)).ToList();
        var content = string.Join("\n", lines) + "\n";
        CreateProject("BoundedWindowProj", new Dictionary<string, string> { ["Lines.cs"] = content });
        await RunFullIndexAsync(DbPath);
        string document;
        using (var store = OpenStore(DbPath))
            document = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.Contains("Lines.cs"));
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var collected = new System.Text.StringBuilder();
        var start = 1;
        var guard = 0;
        var sawTruncated = false;
        while (true)
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpGetSymbol(file: document, start_line: start, end_line: 20, max_bytes: 1000)));
            var root = doc.RootElement;
            collected.Append(root.GetProperty("source").GetString()!);
            if (!root.GetProperty("truncated").GetBoolean())
            {
                Assert.Equal(20, root.GetProperty("end_line").GetInt32());
                break;
            }
            sawTruncated = true;
            var cont = root.GetProperty("continue_with");
            Assert.Equal("lurp_get_symbol", cont.GetProperty("tool").GetString());
            Assert.Equal(document, cont.GetProperty("file").GetString());
            Assert.Equal(20, cont.GetProperty("end_line").GetInt32());
            Assert.Equal(root.GetProperty("end_line").GetInt32() + 1, cont.GetProperty("start_line").GetInt32());
            start = cont.GetProperty("start_line").GetInt32();
            Assert.True(++guard < 100);
        }
        Assert.True(sawTruncated);
        Assert.Equal(string.Join("\n", lines.Take(20)) + "\n", collected.ToString());
    }
}
