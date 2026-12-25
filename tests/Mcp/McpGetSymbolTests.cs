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
using static Lurp.Tests.Mcp.McpReplyReader;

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
        Assert.Contains("carries symbol metadata", description, StringComparison.Ordinal);
        foreach (var type in McpServeHandler.ReadToolTypes.Concat(McpServeHandler.WriteToolTypes))
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var toolDescription = method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
                Assert.DoesNotContain("structuredContent", toolDescription, StringComparison.Ordinal);
                Assert.DoesNotContain("outputSchema", toolDescription, StringComparison.Ordinal);
                foreach (var parameter in method.GetParameters())
                {
                    var parameterDescription = parameter.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
                    Assert.DoesNotContain("structuredContent", parameterDescription, StringComparison.Ordinal);
                    Assert.DoesNotContain("outputSchema", parameterDescription, StringComparison.Ordinal);
                }
            }
        }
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

        var textPipe = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "summary"));
        var textDoc = McpToolText.Of(tool.LurpGetSymbol(symbol: barDocId, view: "summary"));
        var textFqn = McpToolText.Of(tool.LurpGetSymbol(symbol: barFqn, view: "summary"));
        var pipe = ReadSymbol(textPipe);
        var doc = ReadSymbol(textDoc);
        var fqn = ReadSymbol(textFqn);
        var itemPipe = pipe.Items[0];
        Assert.Equal(itemPipe.SymbolId, doc.Items[0].SymbolId);
        Assert.Equal(itemPipe.SymbolId, fqn.Items[0].SymbolId);
        Assert.Equal("fresh", pipe.FreshnessState);
        Assert.True(pipe.IsActive);
        Assert.Equal(textPipe, textDoc);
        Assert.Equal(textPipe, textFqn);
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

        var summaryItem = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: "summary")).Items[0];
        Assert.NotEmpty(summaryItem.Meta);
        Assert.NotEmpty(summaryItem.Locations);
        Assert.Null(summaryItem.SourceText);

        var sourceItem = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: "source")).Items[0];
        Assert.False(string.IsNullOrEmpty(sourceItem.SourceText));

        var ctxItem = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: 5)).Items[0];
        Assert.False(string.IsNullOrEmpty(ctxItem.SourceText));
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
            var item = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: view, context_lines: 5)).Items[0];
            Assert.Equal(sourceText, item.SourceText);
            Assert.Equal(sourceText, await CliModeRunner.RunAsync("get-symbol",
                [$"--output-dir={Path.GetDirectoryName(DbPath)!}", $"--symbol={barId}", $"--view={view}", "--quiet"]));
        }

        var surrounding = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: "surrounding", context_lines: 0)).Items[0];
        Assert.Equal("        public void Bar() {}", surrounding.SourceText);

        var source = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: "source")).Items[0];
        Assert.Equal("public void Bar() {}", source.SourceText);
        var sourceContext = ReadSymbol(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: 0)).Items[0];
        Assert.Equal("        public void Bar() {}", sourceContext.SourceText);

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
            (null, "public void Bar() {}"),
            (0, "        public void Bar() {}"),
            (2, "namespace SymProj {\n    public class Foo {\n        public void Bar() {}\n        public void Caller() { Bar(); }\n    }")
        ];

        foreach (var item in cases)
        {
            var text = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: item.Context));
            var facts = ReadSymbol(text);
            var actual = facts.Items[0];
            Assert.Equal("fresh", facts.FreshnessState);
            Assert.NotEmpty(facts.SnapshotId);
            Assert.Equal("M:SymProj.Foo.Bar", actual.SymbolId);
            Assert.Equal("Method", actual.Kind);
            Assert.Equal("SymProj.Foo.Bar", actual.FullyQualifiedName);
            Assert.Equal("SymProj", actual.Project);
            Assert.Equal("void Bar()", actual.Signature);
            Assert.Equal(item.Expected, actual.SourceText);
            _ = snap;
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
            ["max_bytes"] = 600
        });
        var facts1 = ReadSymbol(page1.Payload);
        var cursor = facts1.Page!.NextCursor;
        Assert.False(string.IsNullOrEmpty(cursor));
        Assert.Single(facts1.Items);

        var page2 = probe.Trace("lurp_get_symbol", new Dictionary<string, object?>
        {
            ["symbols"] = batch,
            ["view"] = "summary",
            ["max_bytes"] = 4000,
            ["cursor"] = cursor
        });
        var terms = StatementTerms.Classify(page2.Statements);
        Assert.Equal(0, terms.AnnotationReads);
        Assert.Equal(0, terms.SpanReads);
        var facts2 = ReadSymbol(page2.Payload);
        Assert.Equal(2, facts2.Items.Length);
        Assert.Equal("M:Sym.Missing.One", facts2.Items[0].Requested[0]);
        Assert.True(facts2.Items[0].IsError);
        Assert.Equal("M:Sym.Missing.Two", facts2.Items[1].Requested[0]);
        Assert.True(facts2.Items[1].IsError);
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
            var facts = ReadSymbol(tool.LurpGetSymbol(file: document, line: 6, view: view, context_lines: 0));
            Assert.Equal(snapshotId, facts.SnapshotId);
            Assert.Equal(document, facts.Document);
            var target = facts.NavigateTarget!;
            var item = facts.Items[0];
            Assert.Equal(target.SymbolId, item.SymbolId);
            Assert.Equal("M:NavProj.Box.Target", item.SymbolId);
            Assert.Equal(4, target.StartLine);
            Assert.Equal(8, target.EndLine);
            Assert.Equal(1, facts.Page!.Returned);
            Assert.Equal(1, facts.Page.Total);
            Assert.NotEmpty(item.Meta);

            if (view == "summary")
            {
                Assert.Null(item.SourceText);
                continue;
            }

            var source = item.SourceText;
            Assert.False(string.IsNullOrEmpty(source));
            var symbolItem = ReadSymbol(tool.LurpGetSymbol(symbol: target.SymbolId, view: view, context_lines: 0)).Items[0];
            Assert.Equal(symbolItem.SourceText, source);

            if (view is "signature" or "body" or "declaration" or "surrounding")
            {
                var cli = await CliModeRunner.RunAsync("get-symbol",
                    [$"--output-dir={Path.GetDirectoryName(DbPath)!}", $"--symbol={target.SymbolId}", $"--view={view}", "--context-lines=0", "--quiet"]);
                Assert.Equal(cli.TrimEnd('\n'), source);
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

        string Resolve(int line, int column) =>
            ReadSymbol(tool.LurpGetSymbol(file: document, line: line, column: column)).NavigateTarget!.SymbolId;

        Assert.Equal("F:ColumnProj.SameLine.A", Resolve(4, 15));
        Assert.Equal("F:ColumnProj.SameLine.B", Resolve(4, 18));
        Assert.Equal("M:ColumnProj.SameLine.get_Prop", Resolve(5, 22));
        Assert.Equal("M:ColumnProj.SameLine.set_Prop(System.Int32)", Resolve(5, 27));
        Assert.Equal("M:ColumnProj.SameLine.Method", Resolve(8, 0));

        {
            var empty = ReadSymbol(tool.LurpGetSymbol(file: document, line: 8, column: 1));
            Assert.Empty(empty.Items);
            Assert.Null(empty.NavigateTarget);
        }
        {
            var beyond = ReadSymbol(tool.LurpGetSymbol(file: document, line: 4, column: 999));
            Assert.Empty(beyond.Items);
            Assert.Null(beyond.NavigateTarget);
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
            var facts = ReadSymbol(tool.LurpGetSymbol(file: document, line: line));
            Assert.Empty(facts.Items);
            Assert.Equal(0, facts.Page!.Returned);
            Assert.Null(facts.NavigateTarget);
            Assert.Equal(document, facts.Document);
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
        var cutText = McpToolText.Of(tool.LurpGetSymbol(file: document, line: 8, view: "source", max_bytes: cap));
        var item = ReadSymbol(cutText).Items[0];
        Assert.True(item.SourceTruncated);
        var continuation = item.Continue!;
        Assert.Equal("lurp_get_symbol", continuation.Tool);
        Assert.Equal(document, continuation.RawArgs["file"]);
        var nextLine = int.Parse(continuation.RawArgs["start_line"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(nextLine > 4);
        Assert.True(nextLine < 15);

        var rest = ReadSourceFacts(tool.LurpGetSymbol(file: continuation.RawArgs["file"], start_line: nextLine));
        Assert.Contains("return a + b + c + d + e + f + g + h;", rest.SourceText, StringComparison.Ordinal);
        Assert.Contains("}", rest.SourceText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlineReturnsOrderedDeclarationsWithLines()
    {
        var (snapshotId, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var facts = ReadOutline(tool.LurpGetSymbol(file: document));
        Assert.Equal(snapshotId, facts.SnapshotId);
        Assert.Equal(document, facts.Document);
        (string SymbolId, string Kind, int Start, int Signature, int Name, int End)[] expected =
        [
            ("T:OutlineProj.ClassA", "Type", 2, 2, 3, 7),
            ("M:OutlineProj.ClassA.MethodOne", "Method", 4, 4, 5, 5),
            ("M:OutlineProj.ClassA.MethodTwo(System.Int32)", "Method", 6, 6, 6, 6),
            ("T:OutlineProj.ClassB", "Type", 8, 8, 8, 10),
            ("M:OutlineProj.ClassB.BMethod", "Method", 9, 9, 9, 9),
            ("T:OutlineProj.ClassC", "Type", 11, 11, 12, 14),
            ("M:OutlineProj.ClassC.CMethod", "Method", 13, 13, 13, 13)
        ];
        var actual = facts.Declarations.Select(row => (
            row.SymbolId,
            row.Kind,
            row.StartLine,
            row.SignatureStartLine!.Value,
            row.NameStartLine!.Value,
            row.EndLine));
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Length, facts.Page.Total);
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlineIncludeGenerated_DefaultFalseAndTrue()
    {
        var (_, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var falseFacts = ReadOutline(tool.LurpGetSymbol(file: document, include_generated: false));
        foreach (var decl in falseFacts.Declarations)
            Assert.False(decl.IsGenerated);
        var defaultFacts = ReadOutline(tool.LurpGetSymbol(file: document));
        Assert.Equal(falseFacts.Declarations.Length, defaultFacts.Declarations.Length);

        var trueFacts = ReadOutline(tool.LurpGetSymbol(file: document, include_generated: true));
        Assert.True(trueFacts.Page.Total >= falseFacts.Declarations.Length);
    }

    [Fact]
    public async Task GetSymbol_FileOnly_OutlinePagination_WalkEqualsWholeSet()
    {
        var (_, document) = await IndexOutlineFixtureAsync();
        await using var session = CreateSession();
        var tool = new GetSymbolTool(session);

        var fullFacts = ReadOutline(tool.LurpGetSymbol(file: document, limit: 100));
        var fullDecls = fullFacts.Declarations.Select(e => e.SymbolId).ToList();
        var total = fullFacts.Page.Total!.Value;

        var collected = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var facts = ReadOutline(tool.LurpGetSymbol(file: document, limit: 1, cursor: cursor));
            collected.AddRange(facts.Declarations.Select(e => e.SymbolId));
            cursor = facts.Page.NextCursor;
            Assert.Equal(total, facts.Page.Total!.Value);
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

        var first = ReadOutline(tool.LurpGetSymbol(file: document, limit: 1));
        var cursor = first.Page.NextCursor;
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

        {
            var decls = ReadOutline(tool.LurpGetSymbol(file: partialDoc)).Declarations;
            Assert.Contains(decls, e => e.SymbolId.Contains("PartialClass") && e.IsPartial);
            var regular = decls.First(e => e.SymbolId.Contains("RegularClass"));
            Assert.False(regular.IsPartial);
        }

        {
            var actual = ReadOutline(tool.LurpGetSymbol(file: recordDoc)).Declarations
                .Select(e => e.SymbolId)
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

        var compactGenId = CompactId(genSymbolId);
        int methodLine;
        {
            var declarations = ReadOutline(tool.LurpGetSymbol(file: genPath, include_generated: true)).Declarations;
            Assert.Contains(declarations, d => d.SymbolId == compactGenId);
            methodLine = declarations.Single(d => d.SymbolId == compactGenId).StartLine;
        }
        Assert.Empty(ReadOutline(tool.LurpGetSymbol(file: genPath)).Declarations);

        {
            var navigate = ReadSymbol(tool.LurpGetSymbol(file: genPath, line: methodLine, include_generated: true, view: "source"));
            var item = navigate.Items[0];
            Assert.Equal(compactGenId, item.SymbolId);
            Assert.Contains("public static int M()", item.SourceText, StringComparison.Ordinal);
            Assert.Equal(compactGenId, navigate.NavigateTarget!.SymbolId);
        }
        {
            var hiddenNavigate = ReadSymbol(tool.LurpGetSymbol(file: genPath, line: methodLine));
            Assert.Empty(hiddenNavigate.Items);
            Assert.Null(hiddenNavigate.NavigateTarget);
        }

        {
            var symbol = ReadSymbol(tool.LurpGetSymbol(symbol: compactGenId, include_generated: true, view: "source"));
            Assert.Contains("public static int M()", symbol.Items[0].SourceText, StringComparison.Ordinal);
        }

        const string expectedWindow = "namespace GenProj\n{\npublic static class Gen\n{\npublic static int M() { return 1; }";
        {
            var window = ReadSourceFacts(tool.LurpGetSymbol(file: genPath, start_line: 1, end_line: 5));
            Assert.Equal(expectedWindow, window.SourceText.Replace("\r\n", "\n", StringComparison.Ordinal));
            Assert.False(window.Truncated);
            Assert.Equal(1, window.StartLine);
            Assert.Equal(5, window.EndLine);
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

        var full = ReadSourceFacts(tool.LurpGetSymbol(file: document, start_line: 1)).SourceText;
        Assert.Equal(content.TrimEnd('\n'), full);

        var chunks = new List<string>();
        var start = 1;
        var guard = 0;
        while (true)
        {
            var page = ReadSourceFacts(tool.LurpGetSymbol(file: document, start_line: start, max_bytes: 1000));
            chunks.Add(page.SourceText);
            if (!page.Truncated)
                break;
            var cont = page.Continue!;
            Assert.Equal("lurp_get_symbol", cont.Tool);
            Assert.Equal(document, cont.RawArgs["file"]);
            var next = int.Parse(cont.RawArgs["start_line"], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(page.EndLine + 1, next);
            start = next;
            Assert.True(++guard < 200);
        }
        Assert.Equal(full, string.Join("\n", chunks));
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

        {
            var clamped = ReadSourceFacts(tool.LurpGetSymbol(file: document, start_line: 1, end_line: 99));
            Assert.Equal(6, clamped.EndLine);
            Assert.Equal(6, clamped.TotalLines);
        }
        {
            var expanded = ReadSourceFacts(tool.LurpGetSymbol(file: document, start_line: 3, end_line: 3, context_lines: 2));
            Assert.Equal(1, expanded.StartLine);
            Assert.Equal(5, expanded.EndLine);
        }
        {
            var clampedContext = ReadSourceFacts(tool.LurpGetSymbol(file: document, start_line: 1, end_line: 2, context_lines: 5));
            Assert.Equal(1, clampedContext.StartLine);
            Assert.Equal(6, clampedContext.EndLine);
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

        var chunks = new List<string>();
        var start = 1;
        var guard = 0;
        var sawTruncated = false;
        while (true)
        {
            var page = ReadSourceFacts(tool.LurpGetSymbol(file: document, start_line: start, end_line: 20, max_bytes: 1000));
            chunks.Add(page.SourceText);
            if (!page.Truncated)
            {
                Assert.Equal(20, page.EndLine);
                break;
            }
            sawTruncated = true;
            var cont = page.Continue!;
            Assert.Equal("lurp_get_symbol", cont.Tool);
            Assert.Equal(document, cont.RawArgs["file"]);
            Assert.Equal("20", cont.RawArgs["end_line"]);
            var next = int.Parse(cont.RawArgs["start_line"], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(page.EndLine + 1, next);
            start = next;
            Assert.True(++guard < 100);
        }
        Assert.True(sawTruncated);
        Assert.Equal(string.Join("\n", lines.Take(20)), string.Join("\n", chunks));
    }
}
