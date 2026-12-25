using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpReadSurfaceTests : IntegrationTestBase
{
    private async Task<string> IndexFixtureAndGetSnapshot()
    {
        CreateProject("ReadProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ReadProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                    public class FooHelper {}
                    public class CourseService {
                        public void CreateAsync() {}
                    }
                    public class GeneratedHolder {
                        public void GenMethod() {}
                    }
                }
                """,
            ["Extra.cs"] = """
                namespace ReadProj {
                    public class Extra {
                        public void ExtraMethod() { new Foo().Bar(); }
                    }
                }
                """
        });
        return await RunFullIndexAsync(DbPath);
    }

    private (McpSessionContext session, GetSymbolTool getSymbol, SearchTool search) CreateTools()
    {
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        var session = McpSessionContext.Create(args);
        return (session, new GetSymbolTool(session), new SearchTool(session));
    }

    [Fact]
    public async Task GetSource_ReturnsSource_AndEnvelope()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            // Discover a document path
            string docPath;
            using (var store = OpenStore(DbPath))
            {
                docPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First();
            }

            var facts = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 1));
            Assert.Equal(snapshotId, facts.SnapshotId);
            Assert.True(facts.IsActive);
            Assert.False(string.IsNullOrEmpty(facts.SourceText));

            var winPath = docPath.Replace("/", "\\");
            var win = ReadSourceFacts(getSymbol.LurpGetSymbol(file: winPath, start_line: 1));
            Assert.Equal(snapshotId, win.SnapshotId);
        }
    }

    [Fact]
    public async Task GetSource_UnknownSnapshot_ReturnsInvalidParams()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: "ReadProj/Models.cs", start_line: 1, snapshot_id: "mismatch")));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("snapshot 'mismatch' not found.", ex.Message);
        }
    }

    [Fact]
    public async Task GetSource_NotFound_ReturnsInvalidParams()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: "nonexistent.cs", start_line: 1)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        }
    }

    [Fact]
    public async Task Navigate_ReturnsTarget_AndNullIsSuccess()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            // Find a file+line that exists
            string docPath;
            using (var store = OpenStore(DbPath))
            {
                docPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First();
            }

            var facts = ReadSymbol(getSymbol.LurpGetSymbol(file: docPath, line: 2));
            Assert.Equal(snapshotId, facts.SnapshotId);
            Assert.True(facts.IsActive);
            Assert.NotNull(facts.NavigateTarget);

            var nullFacts = ReadSymbol(getSymbol.LurpGetSymbol(file: docPath, line: 9999));
            Assert.Null(nullFacts.NavigateTarget);
            Assert.Empty(nullFacts.Items);
        }
    }

    [Fact]
    public async Task Navigate_UnknownDocument_IsDistinctFromMissingDeclaration()
    {
        var snapshot = await IndexFixtureAndGetSnapshot();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: "missing.cs", line: 1)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal(DocumentMessages.NotFound("missing.cs", snapshot), ex.Message);
            var args = new[] { "--file=missing.cs", "--line=1", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
            var missing = Assert.Throws<CliExitException>(() => NavigateHandler.Run(args, new CapturingOutputSink()));
            Assert.Equal($"ERROR: {DocumentMessages.NotFound("missing.cs", snapshot)}", missing.Message);
            using var store = OpenStore(DbPath);
            var path = store.GetDocumentVersionIdsByPath(snapshot).Keys.First();
            var outsideOutput = new CapturingOutputSink();
            NavigateHandler.Run([$"--file={path}", "--line=9999", $"--output-dir={Path.GetDirectoryName(DbPath)!}"], outsideOutput);
            using var outside = JsonDocument.Parse(outsideOutput.Stdout);
            Assert.Equal(snapshot, outside.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(JsonValueKind.Null, outside.RootElement.GetProperty("target").ValueKind);
        }
    }

    [Fact]
    public async Task Navigate_UnknownSnapshot_ReturnsInvalidParams()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: "ReadProj/Models.cs", line: 1, snapshot_id: "bad")));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("snapshot 'bad' not found.", ex.Message);
        }
    }

    [Fact]
    public async Task GetSymbol_ThreeForms_ResolveIdentically()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        string symbolId;
        string fqn;
        string docCommentId;
        using (var store = OpenStore(DbPath))
        {
            var ids = store.GetSymbolIdsInSnapshot(snapshotId);
            string? found = null;
            foreach (var id in ids)
            {
                var info = store.GetSymbolInfo(id, snapshotId);
                if (info != null && info.FullyQualifiedName != null && info.FullyQualifiedName.Contains("Foo.Bar"))
                {
                    found = id;
                    break;
                }
            }
            Assert.False(string.IsNullOrEmpty(found));
            symbolId = found!;
            var infoFound = store.GetSymbolInfo(symbolId, snapshotId)!;
            fqn = infoFound.FullyQualifiedName ?? symbolId;
            docCommentId = symbolId.Split('|')[0];
        }

        var (session, _, _) = CreateTools();
        await using (session)
        {
            var tool = new GetSymbolTool(session);
            var pipe = ReadSymbol(tool.LurpGetSymbol(symbol: symbolId, view: "summary"));
            var docIdFacts = ReadSymbol(tool.LurpGetSymbol(symbol: docCommentId, view: "summary"));
            var fqnFacts = ReadSymbol(tool.LurpGetSymbol(symbol: fqn, view: "summary"));

            Assert.Equal(snapshotId, pipe.SnapshotId);
            Assert.Equal(snapshotId, docIdFacts.SnapshotId);
            Assert.Equal(snapshotId, fqnFacts.SnapshotId);

            Assert.Equal(pipe.Items[0].FullyQualifiedName, docIdFacts.Items[0].FullyQualifiedName);
            Assert.Equal(pipe.Items[0].FullyQualifiedName, fqnFacts.Items[0].FullyQualifiedName);
            Assert.True(pipe.IsActive);
            Assert.NotEmpty(pipe.Items[0].Locations);
        }
    }

    [Fact]
    public async Task GetSymbol_NotFound_ReturnsMessageWithoutErrorPrefix()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, _, _) = CreateTools();
        await using (session)
        {
            const string symbol = "NonExistent.Symbol";
            var getError = Assert.Throws<McpProtocolException>(() => McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(symbol: symbol)));
            Assert.Equal(McpErrorCode.InvalidParams, getError.ErrorCode);
            Assert.Equal($"Symbol '{symbol}' not found in snapshot '{snapshotId}'. {HandlerBootstrap.AcceptedSymbolFormsText}",
                getError.Message);
        }
    }

    [Fact]
    public async Task Search_FtsPhraseRegression_DoesNotThrow()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, _, search) = CreateTools();
        await using (session)
        {
            // Known trigger that previously threw SqliteException before quoting fix
            var facts = ReadSearch(search.LurpSearch(query: "CourseService.CreateAsync", type: "source"));
            Assert.Equal(snapshotId, facts.SnapshotId);
            Assert.Empty(facts.Sources);

            var symbolFacts = ReadSearch(search.LurpSearch(query: "CourseService.CreateAsync", type: "symbol"));
            Assert.Equal(snapshotId, symbolFacts.SnapshotId);
        }
    }

    [Fact]
    public async Task Search_IncludeGenerated_Toggle_DoesNotThrow()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, _, search) = CreateTools();
        await using (session)
        {
            var without = ReadSearch(search.LurpSearch(query: "Foo", type: "symbol", include_generated: false));
            var with = ReadSearch(search.LurpSearch(query: "Foo", type: "symbol", include_generated: true));
            Assert.NotEmpty(without.Symbols);
            Assert.NotEmpty(with.Symbols);
        }
    }

    [Fact]
    public async Task Search_CursorPagination_Works()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, _, search) = CreateTools();
        await using (session)
        {
            var firstFacts = ReadSearch(search.LurpSearch(query: "Foo", type: "symbol", limit: 1));
            var nextCursor = firstFacts.Page.NextCursor;
            Assert.Single(firstFacts.Symbols);
            Assert.False(string.IsNullOrEmpty(nextCursor), "a limit-1 page of a 2+ match query must carry a cursor");

            var secondFacts = ReadSearch(search.LurpSearch(query: "Foo", type: "symbol", limit: 1, cursor: nextCursor));
            Assert.Single(secondFacts.Symbols);
            Assert.NotEqual(firstFacts.Symbols[0].SymbolId, secondFacts.Symbols[0].SymbolId);

            // Cursor with source type should fail
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(search.LurpSearch(query: "Foo", type: "source", cursor: "any")));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        }
    }

    [Fact]
    public async Task Search_EnvelopeConsistency()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, _, search) = CreateTools();
        await using (session)
        {
            var facts = ReadSearch(search.LurpSearch(query: "Foo", type: "all"));
            Assert.False(string.IsNullOrEmpty(facts.SnapshotId));
            Assert.True(facts.IsActive);
            Assert.True(facts.Sources.Length + facts.Symbols.Length > 0);
            Assert.Contains(facts.Symbols, s => s.SymbolId.Contains("Foo", StringComparison.Ordinal));
            Assert.NotNull(facts.Page);
        }
    }

    [Fact]
    public async Task Search_UnknownSnapshot_ReturnsInvalidParams()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, _, search) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(search.LurpSearch(query: "Foo", snapshot_id: "mismatch")));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("snapshot 'mismatch' not found.", ex.Message);
        }
    }

    // ── Gap 6: line-windowed reads ───────────────────────────────────

    private async Task<(string snapshotId, string docPath, string fullContent)> IndexLineFixtureAsync()
    {
        var lines = Enumerable.Range(1, 20).Select(i => $"// line {i:D2} content for line {i}").ToList();
        // Add a class declaration spanning lines 21-23 to give outline/declarations something to find
        lines.Add("namespace LineProj {");
        lines.Add("    public class LineClass {");
        lines.Add("        public void MethodA() {}");
        lines.Add("        public void MethodB() {}");
        lines.Add("    }");
        lines.Add("}");
        var content = string.Join("\n", lines);
        CreateProject("LineProj", new Dictionary<string, string>
        {
            ["Lines.cs"] = content
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        // Resolve normalized path
        string docPath;
        using (var store = OpenStore(DbPath))
        {
            docPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Lines.cs"));
        }
        return (snapshotId, docPath, content);
    }

    [Fact]
    public async Task GetSource_LineWindow_ReturnsExactLinesAndEchoesRange()
    {
        var (snapshotId, docPath, fullContent) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var facts = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 5, end_line: 8));
            Assert.Equal(snapshotId, facts.SnapshotId);
            Assert.Equal(5, facts.StartLine);
            Assert.Equal(8, facts.EndLine);
            var expected = string.Join("\n", fullContent.Split('\n').Skip(4).Take(4));
            Assert.Equal(expected, facts.SourceText);
            Assert.False(facts.Truncated, "a window that fits max_bytes is not truncated");
        }
    }

    [Fact]
    public async Task GetSource_ContextLines_WithOnlyStartLine_ExpandsAndClampsAtOne()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            // start_line=2, context=5 => expandedStart should clamp to 1
            var facts = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 2, context_lines: 5));
            Assert.Equal(1, facts.StartLine);
            Assert.True(facts.EndLine >= 2);
        }
    }

    [Fact]
    public async Task GetSource_ContextLines_WithOnlyEndLine_ExpandsAndClampsAtTotal()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            // Get total lines first
            var total = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 1)).TotalLines;
            var facts = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, end_line: total - 1, context_lines: 5));
            Assert.Equal(total, facts.EndLine);
            Assert.True(facts.StartLine <= total - 1);
        }
    }

    [Fact]
    public async Task GetSource_ContextLines_WithoutBounds_ThrowsInvalidParams()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: docPath, context_lines: 2)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("context_lines cannot be used in file outline mode.", ex.Message);
        }
    }

    [Fact]
    public async Task GetSource_NegativeContextLines_ThrowsInvalidParams()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: docPath, start_line: 1, context_lines: -1)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("context_lines must be a non-negative integer.", ex.Message);
        }
    }

    [Fact]
    public async Task GetSource_StartLineBelowOne_ThrowsInvalidParams()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: docPath, start_line: 0)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("start_line must be a positive integer (>=1).", ex.Message);
        }
    }

    [Fact]
    public async Task GetSource_EndLineBelowOne_ThrowsInvalidParams()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: docPath, start_line: 1, end_line: 0)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("end_line must be a positive integer (>=1).", ex.Message);
        }
    }

    [Fact]
    public async Task GetSource_StartGreaterThanEnd_ThrowsInvalidParams()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: docPath, start_line: 8, end_line: 5)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("start_line must be <= end_line.", ex.Message);
        }
    }

    [Fact]
    public async Task GetSource_StartBeyondTotal_ThrowsOutOfRange()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            // Get total lines
            var total = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 1)).TotalLines;

            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(getSymbol.LurpGetSymbol(file: docPath, start_line: total + 100)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Contains("beyond", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task GetSource_EndBeyondTotal_ClampsToTotal()
    {
        var (_, docPath, _) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var whole = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 1));
            var total = whole.TotalLines;
            var facts = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 1, end_line: total + 100));
            Assert.Equal(total, facts.EndLine);
            Assert.Equal(whole.SourceText, facts.SourceText);
        }
    }

    [Fact]
    public async Task GetSource_TotalLines_EqualsActualLineCount()
    {
        var (_, docPath, fullContent) = await IndexLineFixtureAsync();
        var (session, getSymbol, _) = CreateTools();
        await using (session)
        {
            var total = ReadSourceFacts(getSymbol.LurpGetSymbol(file: docPath, start_line: 1)).TotalLines;
            var expected = fullContent.Split('\n').Length;
            Assert.Equal(expected, total);
        }
    }
}
