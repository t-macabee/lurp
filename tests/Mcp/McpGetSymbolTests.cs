using System.Text.Json;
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
        Assert.Equal(dPipe.RootElement.GetProperty("symbol_id").GetString(), dDoc.RootElement.GetProperty("symbol_id").GetString());
        Assert.Equal(dPipe.RootElement.GetProperty("symbol_id").GetString(), dFqn.RootElement.GetProperty("symbol_id").GetString());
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
        Assert.True(dSummary.RootElement.TryGetProperty("metadata", out var metadataSummary) && metadataSummary.ValueKind == JsonValueKind.Object);
        Assert.True(dSummary.RootElement.TryGetProperty("locations", out _));
        Assert.True(dSummary.RootElement.GetProperty("source").ValueKind == JsonValueKind.Null);

        var jsonSource = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source"));
        using var dSource = JsonDocument.Parse(jsonSource);
        Assert.True(dSource.RootElement.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(src.GetString()));

        var jsonAll = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "all", context_lines: 2));
        using var dAll = JsonDocument.Parse(jsonAll);
        Assert.True(dAll.RootElement.TryGetProperty("source", out var srcAll) && srcAll.ValueKind == JsonValueKind.String);
        Assert.True(dAll.RootElement.TryGetProperty("metadata", out var metadataAll) && metadataAll.ValueKind == JsonValueKind.Object);

        var jsonCtx = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source", context_lines: 5));
        using var dCtx = JsonDocument.Parse(jsonCtx);
        Assert.True(dCtx.RootElement.TryGetProperty("source", out _));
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
            Assert.Equal(sourceText, doc.RootElement.GetProperty("source").GetString());
            Assert.Equal(sourceText, await CliModeRunner.RunAsync("get-symbol",
                [$"--output-dir={Path.GetDirectoryName(DbPath)!}", $"--symbol={barId}", $"--view={view}", "--quiet"]));
        }

        var surrounding = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "surrounding", context_lines: 0));
        using var surroundingDoc = JsonDocument.Parse(surrounding);
        Assert.Equal("        public void Bar() {}\n", surroundingDoc.RootElement.GetProperty("source").GetString());

        var source = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "source"));
        using var sourceDoc = JsonDocument.Parse(source);
        Assert.Equal("public void Bar() {}", sourceDoc.RootElement.GetProperty("source").GetString());
        var all = McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: "all", context_lines: 0));
        using var allDoc = JsonDocument.Parse(all);
        Assert.Equal("        public void Bar() {}\n", allDoc.RootElement.GetProperty("source").GetString());

        foreach (var view in new[] { "metadata", "containing-type" })
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetSymbol(symbol: barId, view: view)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("view must be one of: summary, source, all, signature, body, declaration, surrounding.", ex.Message);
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
    [InlineData("all")]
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
}
