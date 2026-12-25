using System.Reflection;
using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Tests.Mcp;

public sealed class McpToolResultTests : IntegrationTestBase
{
    [Fact]
    public void AllTools_ReturnCallToolResultDirectly()
    {
        foreach (var type in McpServeHandler.ReadToolTypes.Concat(McpServeHandler.WriteToolTypes))
        {
            var method = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(m => m.GetCustomAttribute<McpServerToolAttribute>() != null);
            var returnType = method.ReturnType;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
                returnType = returnType.GetGenericArguments()[0];
            Assert.True(returnType == typeof(CallToolResult),
                $"{type.Name}.{method.Name} returns {method.ReturnType.Name}, expected CallToolResult.");
            var attribute = method.GetCustomAttribute<McpServerToolAttribute>()!;
            Assert.False(attribute.UseStructuredContent);
            Assert.Null(attribute.OutputSchemaType);
        }
    }

    [Fact]
    public void McpToolResult_HasNoReparseFilter()
    {
        Assert.Null(typeof(McpToolResult).GetMethod("Filter", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void Success_SingleTextOnlyAndRawUnicode()
    {
        const string raw = "café \"x\" \\ <tag> & emoji 😀";
        var result = McpToolResult.Success(raw);
        Assert.True(result.IsError != true);
        Assert.Null(result.StructuredContent);
        Assert.Equal(raw, McpToolText.Of(result));
        Assert.DoesNotContain("\\u00E9", McpToolText.Of(result));
    }

    [Fact]
    public void Paged_FitsRenderedUtf8Bytes()
    {
        var budget = 100;
        var result = McpToolResult.Paged(50, count => string.Join("\n", Enumerable.Range(0, count).Select(i => $"row {i}")), budget, enforceCeiling: true);
        var text = McpToolText.Of(result);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= budget);
        Assert.StartsWith("row 0", text, StringComparison.Ordinal);
        Assert.Null(result.StructuredContent);
        var zero = McpToolResult.Paged(0, _ => "never", budget);
        Assert.Equal("never", McpToolText.Of(zero));
    }

    [Fact]
    public void Transition_PrependsOneLineHeaderAndCountsExactBytes()
    {
        const string oldId = "0123456789abcdef0123456789abcdef";
        const string newId = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4";
        var transition = new SnapshotTransition(oldId, newId);
        var header = "snapshot_updated: 0123456789ab -> a1b2c3d4e5f6\n";
        Assert.Equal(Encoding.UTF8.GetByteCount(header), McpToolResult.TransitionOverheadBytes(transition));
        var withNotice = McpToolResult.WithSnapshotTransition(McpToolResult.Success("body"), transition);
        Assert.Equal(header + "body", McpToolText.Of(withNotice));
        Assert.Null(withNotice.StructuredContent);

        var fromNone = new SnapshotTransition(null, newId);
        Assert.Equal("snapshot_updated: none -> a1b2c3d4e5f6\nbody",
            McpToolText.Of(McpToolResult.WithSnapshotTransition(McpToolResult.Success("body"), fromNone)));

        var bytes = Encoding.UTF8.GetByteCount(header + "body");
        Assert.Throws<McpProtocolException>(() =>
            McpToolResult.WithSnapshotTransition(McpToolResult.Success("body"), transition, bytes - 1));
        Assert.Equal(header + "body",
            McpToolText.Of(McpToolResult.WithSnapshotTransition(McpToolResult.Success("body"), transition, bytes)));
    }

    private async Task<(string SnapshotId, string DocumentPath)> IndexAsync()
    {
        CreateProject("ResultProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ResultProj {
                    public class Foo {
                        public string Café() => "café 😀 \"quoted\"";
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        string documentPath;
        using (var store = OpenStore(DbPath))
            documentPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Models.cs"));
        return (snapshotId, documentPath);
    }

    [Fact]
    public async Task DirectTools_ReturnTextOnlyAndRawUnicode()
    {
        var (snapshotId, documentPath) = await IndexAsync();
        WriteFile("ResultProj", "Models.cs", """
            namespace ResultProj {
                public class Foo {
                    public string Café() => "café 😀 \"quoted\"";
                    public void Bar() {}
                    public void Caller() { Bar(); }
                    public int Added() => 1;
                }
            }
            """);
        var nextSnapshot = await RunIncrementalIndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        using var operationCts = new CancellationTokenSource();
        var indexState = new McpIndexSessionState();
        Assert.NotNull(indexState.TryStart("result-op", operationCts, nextSnapshot));

        CallToolResult[] results =
        [
            new GetSymbolTool(session).LurpGetSymbol(symbol: "ResultProj.Foo.Bar", view: "summary"),
            new SearchTool(session).LurpSearch(query: "Foo", type: "symbol"),
            new GetSymbolTool(session).LurpGetSymbol(file: documentPath),
            new GetSymbolTool(session).LurpGetSymbol(file: documentPath, line: 3),
            new GetSymbolTool(session).LurpGetSymbol(file: documentPath, start_line: 3, end_line: 3),
            new DiagnosticsTool(session).LurpDiagnostics(),
            new DeadCandidatesTool(session).LurpDeadCandidates(),
            new QueryTool(session).LurpQuery(symbol: "ResultProj.Foo.Bar", direction: "incoming"),
            new ImpactTool(session).LurpImpact(symbol: "ResultProj.Foo.Bar"),
            new ContextTool(session).LurpContext(symbol: "ResultProj.Foo.Bar"),
            new DiffTool(session).LurpDiff(from_snapshot: snapshotId, to_snapshot: nextSnapshot),
            new IndexTool(session, indexState).LurpIndex(operation_id: "result-op"),
            await new StatusTool(session).LurpStatus(sections: "manifest")
        ];
        foreach (var result in results)
        {
            Assert.True(result.IsError != true);
            Assert.Null(result.StructuredContent);
            var text = McpToolText.Of(result);
            Assert.NotEmpty(text);
            Assert.False(text.EndsWith('\n'));
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        }

        var cafe = McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(file: documentPath, start_line: 3, end_line: 3));
        Assert.Contains("café", cafe, StringComparison.Ordinal);
        Assert.Contains("😀", cafe, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u00E9", cafe, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectTool_ErrorsStillThrowAndCancellationStillCancels()
    {
        _ = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);

        var mismatch = await Assert.ThrowsAsync<McpProtocolException>(
            async () => await new StatusTool(session).LurpStatus(snapshot_id: "mismatch"));
        Assert.Equal(McpErrorCode.InvalidParams, mismatch.ErrorCode);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(
            () => new SearchTool(session).LurpSearch(query: "Foo", cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task CompactSymbolIds_ResolveInFollowUpCalls()
    {
        var (_, documentPath) = await IndexAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

        var search = McpReplyReader.ReadSearch(new SearchTool(session).LurpSearch(query: "Bar", type: "symbol"));
        var bar = Assert.Single(search.Symbols, s => s.SymbolId == "M:ResultProj.Foo.Bar");
        var resolved = McpReplyReader.ReadSymbol(new GetSymbolTool(session).LurpGetSymbol(symbol: bar.SymbolId, view: "summary"));
        Assert.Equal("M:ResultProj.Foo.Bar", Assert.Single(resolved.Items).SymbolId);

        var outline = McpReplyReader.ReadOutline(new GetSymbolTool(session).LurpGetSymbol(file: documentPath));
        var barDecl = Assert.Single(outline.Declarations, d => d.SymbolId == "M:ResultProj.Foo.Bar");
        var query = McpReplyReader.ReadQuery(new QueryTool(session).LurpQuery(symbol: barDecl.SymbolId, direction: "incoming"));
        Assert.Equal("M:ResultProj.Foo.Bar", query.AnchorSymbolId);

        var impact = McpReplyReader.ReadImpact(new ImpactTool(session).LurpImpact(symbol: "M:ResultProj.Foo.Bar", direction: "upstream"));
        Assert.Equal("M:ResultProj.Foo.Bar", impact.SymbolId);
        var context = McpReplyReader.ReadContext(new ContextTool(session).LurpContext(symbol: "M:ResultProj.Foo.Bar"));
        Assert.Equal("M:ResultProj.Foo.Bar", context.AnchorSymbolId);
    }

    [Fact]
    public async Task CompactTextAndToolsList_ShrinkVsCliJson()
    {
        CreateProject("ShrinkProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ShrinkProj {
                    public class Foo {
                        public string Café() => "café 😀";
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                    internal sealed class Unused {
                        internal void Never() {}
                    }
                }
                """
        });
        var snapshotOne = await RunFullIndexAsync(DbPath);
        WriteFile("ShrinkProj", "Models.cs", """
            namespace ShrinkProj {
                public class Foo {
                    public string Café() => "café 😀";
                    public void Bar() {}
                    public void Caller() { Bar(); }
                    public int Added() => 1;
                }
                internal sealed class Unused {
                    internal void Never() {}
                }
            }
            """);
        var snapshotTwo = await RunIncrementalIndexAsync();

        var stdoutLines = new List<string>();
        var stdoutSync = new object();
        using var server = McpServeProcess.Start(
            LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--solution={SolutionPath}", $"--output-dir={TestDir}"),
            line =>
            {
                lock (stdoutSync)
                    stdoutLines.Add(line);
            });
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("shrink", timeout);

        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var tools = list.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(10, tools.Count);
        Assert.All(tools, tool => Assert.False(tool.TryGetProperty("outputSchema", out _)));
        string rawList;
        lock (stdoutSync)
        {
            rawList = stdoutLines.Single(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.TryGetProperty("result", out var result)
                       && result.TryGetProperty("tools", out _);
            });
        }
        Assert.DoesNotContain("outputSchema", rawList, StringComparison.Ordinal);
        var toolsListBytes = Encoding.UTF8.GetByteCount(rawList);
        Assert.True(toolsListBytes < 40_000, $"tools/list is {toolsListBytes} bytes, expected below 40000.");

        async Task<string> McpText(string tool, object arguments)
        {
            var result = await server.Client.CallToolAsync(tool, arguments, timeout);
            return McpToolText.FromStdioResult(result);
        }

        async Task<string> Cli(string mode, params string[] arguments) =>
            await CliModeRunner.RunAsync(mode, [$"--output-dir={TestDir}", .. arguments]);

        var cases = new (string Name, string McpText, string CliJson)[]
        {
            ("lurp_search",
                await McpText("lurp_search", new { query = "Foo", type = "all" }),
                await Cli("search", "--query=Foo", "--type=all", "--output=json", "--quiet")),
            ("lurp_get_symbol",
                await McpText("lurp_get_symbol", new { symbol = "ShrinkProj.Foo.Bar", view = "summary" }),
                await Cli("get-symbol", "--symbol=ShrinkProj.Foo.Bar", "--view=metadata")),
            ("lurp_impact",
                await McpText("lurp_impact", new { symbol = "ShrinkProj.Foo.Bar", direction = "downstream" }),
                await Cli("impact", "--symbol=ShrinkProj.Foo.Bar", "--direction=downstream", "--output=json", "--quiet")),
            ("lurp_query",
                await McpText("lurp_query", new { symbol = "ShrinkProj.Foo.Bar", direction = "incoming", relations = new[] { "Calls" } }),
                await Cli("query", "--symbol=ShrinkProj.Foo.Bar", "--direction=incoming", "--relations=Calls", "--output=json", "--quiet")),
            ("lurp_context",
                await McpText("lurp_context", new { symbol = "ShrinkProj.Foo.Bar" }),
                await Cli("context", "--symbol=ShrinkProj.Foo.Bar", "--output=json")),
            ("lurp_diagnostics",
                await McpText("lurp_diagnostics", new { }),
                await Cli("diagnostics", "--output=json", "--quiet")),
            ("lurp_dead_candidates",
                await McpText("lurp_dead_candidates", new { }),
                await Cli("dead-candidates", "--output=json", "--quiet")),
            ("lurp_diff",
                await McpText("lurp_diff", new { from_snapshot = snapshotOne, to_snapshot = snapshotTwo }),
                await Cli("diff", $"--from-snapshot={snapshotOne}", $"--to-snapshot={snapshotTwo}"))
        };

        foreach (var testCase in cases)
        {
            var mcpBytes = Encoding.UTF8.GetByteCount(testCase.McpText);
            var cliBytes = Encoding.UTF8.GetByteCount(testCase.CliJson);
            Assert.True(mcpBytes < cliBytes,
                $"{testCase.Name}: compact MCP text is {mcpBytes} bytes, CLI JSON is {cliBytes} bytes.");
        }

        Assert.Equal(0, server.Close(5000));
    }
}
