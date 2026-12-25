using Lurp.Storage;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Handlers;

using Lurp.Tests.Mcp;

namespace Lurp.Tests;

public sealed class CrlfParityTests
{
    private const string Document = "src/Lines/Example.cs";
    private const string Source = "namespace Lines;\npublic class Example\n{\n    public void Target() { }\n    public void Caller() { Target(); }\n}\n";
    private const string EditedSource = "namespace Lines;\npublic class Example\n{\n    public void Target() { }\n    public void Caller() { Target(); Target(); }\n}\n";

    private sealed class Fixture : IntegrationTestBase;

    [Fact]
    public async Task LineEndings_PreserveQueriesAndIncrementalParity()
    {
        using var lf = new Fixture();
        using var crlf = new Fixture();
        var lfResult = await ExerciseAsync(lf, "\n");
        var crlfResult = await ExerciseAsync(crlf, "\r\n");

        Assert.NotEqual(lfResult.Hash, crlfResult.Hash);
        Assert.Equal(lfResult.Symbols, crlfResult.Symbols);
        Assert.Equal(lfResult.Edges, crlfResult.Edges);
        Assert.Equal(lfResult.Outline, crlfResult.Outline);
        Assert.Equal(lfResult.Navigate, crlfResult.Navigate);
        Assert.Equal(lfResult.Symbol, crlfResult.Symbol);
        Assert.Equal(lfResult.Search, crlfResult.Search);
        Assert.Equal(lfResult.Grep, crlfResult.Grep);
    }

    private static async Task<(string Hash, string[] Symbols, string[] Edges, string Outline, string Navigate, string Symbol, string Search, string Grep)>
        ExerciseAsync(Fixture fixture, string newline)
    {
        string ConvertLines(string text) => text.Replace("\n", newline, StringComparison.Ordinal);
        fixture.CreateProject("Lines", new Dictionary<string, string> { ["Example.cs"] = ConvertLines(Source) });
        var snapshot = await fixture.RunFullIndexAsync(fixture.DbPath);
        var document = Assert.Single(SnapshotAssertions.ReadDocuments(fixture.DbPath, snapshot), d => d.RelativePath == Document);
        var symbols = SnapshotAssertions.ReadSymbols(fixture.DbPath, snapshot).Select(s => s.ToString()!).ToArray();
        var edges = SnapshotAssertions.ReadEdgeSites(fixture.DbPath, snapshot).Select(e => e.ToString()!).ToArray();
        Assert.NotEmpty(symbols);
        Assert.NotEmpty(edges);

        await using var session = McpSessionContext.Create([$"--solution={fixture.SolutionPath}", $"--output-dir={fixture.TestDir}"]);
        var outline = McpReplyReader.ReadOutline(new GetSymbolTool(session).LurpGetSymbol(file: Document));
        var navigate = McpReplyReader.ReadSymbol(new GetSymbolTool(session).LurpGetSymbol(file: Document, line: 4));
        var source = McpReplyReader.ReadSourceFacts(new GetSymbolTool(session).LurpGetSymbol(file: Document, start_line: 4, end_line: 4));
        var symbol = McpReplyReader.ReadSymbol(new GetSymbolTool(session).LurpGetSymbol(symbol: "global::Lines.Example.Target", view: "summary"));
        var symbolSource = McpReplyReader.ReadSymbol(new GetSymbolTool(session).LurpGetSymbol(symbol: "global::Lines.Example.Target", view: "source"));
        var search = McpReplyReader.ReadSearch(new SearchTool(session).LurpSearch(query: "Example", type: "symbol"));
        var grepSink = new CapturingOutputSink();
        GrepHandler.Run([$"--query=Target", $"--output-dir={fixture.TestDir}", "--output=json"], grepSink);
        using var grep = JsonDocument.Parse(grepSink.Stdout);
        var status = McpReplyReader.ReadStatus(await new StatusTool(session).LurpStatus(full: true));
        Assert.True(status.FreshnessDetail!.IsFresh == true);
        Assert.Equal("    public void Target() { }", source.SourceText);
        var grepResults = grep.RootElement.GetProperty("results");
        var declaration = Assert.Single(grepResults.EnumerateArray(), match => match.GetProperty("start_line").GetInt32() == 4);
        Assert.Equal("    public void Target() { }", declaration.GetProperty("line_text").GetString());
        Assert.Equal("public void Target() { }", symbolSource.Items[0].SourceText?.TrimStart());
        var target = navigate.NavigateTarget!;
        Assert.Equal(4, target.StartLine);
        Assert.Equal(4, target.EndLine);
        Assert.Equal("M:Lines.Example.Target", target.SymbolId);

        fixture.WriteFile("Lines", "Example.cs", ConvertLines(EditedSource));
        var incremental = await fixture.RunIncrementalIndexAsync();
        var cleanDb = Path.Combine(fixture.TestDir, "clean.db");
        var full = await fixture.RunFullIndexAsync(cleanDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(fixture.DbPath, incremental, cleanDb, full);

        return (document.ContentHash, symbols, edges,
            string.Join("\n", outline.Declarations.Select(d => $"{d.SymbolId}|{d.Kind}|{d.StartLine}|{d.EndLine}|{d.SignatureStartLine}|{d.NameStartLine}|{d.IsPartial}|{d.IsGenerated}")),
            $"{target.SymbolId}|{target.StartLine}|{target.EndLine}",
            string.Join(",", symbol.Items[0].Locations.Select(l => $"{l.DocumentPath}:{l.StartLine}-{l.EndLine}")),
            string.Join("\n", search.Symbols.Select(s => $"{s.Kind}|{s.SymbolId}|{s.DocumentPath}|{s.StartLine}")),
            grepResults.GetRawText());
    }
}
