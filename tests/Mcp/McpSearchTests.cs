using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using static Lurp.Tests.Mcp.McpReplyReader;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpSearchTests : IntegrationTestBase
{
    [Fact]
    public async Task Search_UnknownKind_IsInvalidParams()
    {
        CreateProject("KindProj", new Dictionary<string, string>
        {
            ["Calc.cs"] = "namespace KindProj; public static class Calc { public static int Add(int a) => a; }"
        });
        await RunFullIndexAsync(DbPath);

        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var search = new SearchTool(session);

        var ex = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(search.LurpSearch(query: "Add", type: "symbol", kind: "Bogus")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("kind must be one of: Type, Method, Property, Field, Event, ExternalType. Got 'Bogus'.", ex.Message);
    }

    private async Task<(McpSessionContext Session, SearchTool Search)> IndexTruncationFixtureAsync()
    {
        var files = new Dictionary<string, string>();
        for (var i = 1; i <= 5; i++)
            files[$"BothSrc{i}.cs"] = SourceOnlyFile($"BothSrc{i}", "Bothflow");
        for (var i = 1; i <= 4; i++)
            files[$"FullSrc{i}.cs"] = SourceOnlyFile($"FullSrc{i}", "Fullflow");
        for (var i = 1; i <= 6; i++)
            files[$"Plain{i}.cs"] = SourceOnlyFile($"Plain{i}", "Srconly");
        files["BothSym.cs"] = SymbolFile("Bothflow", 7);
        files["FullSym.cs"] = SymbolFile("Fullflow", 5);
        files["SymSym.cs"] = SymbolFile("Symonly", 7);
        CreateProject("TruncProj", files);
        await RunFullIndexAsync(DbPath);

        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        var session = McpSessionContext.Create(args);
        return (session, new SearchTool(session));
    }

    private static string SourceOnlyFile(string className, string term) =>
        $"namespace TruncProj; public static class {className} {{ public static string M() => \"{term}\"; }}";

    private static string SymbolFile(string prefix, int count)
    {
        var types = Enumerable.Range(0, count)
            .Select(i => $"public static class {prefix}{(char)('A' + i)} {{ }}");
        return "namespace TruncProj;\n" + string.Join("\n", types);
    }

    private static void AssertTruncated(SearchFacts facts, bool expected)
    {
        Assert.Equal(expected ? "limit" : null, facts.Page.PageEnd);
        Assert.Null(facts.Page.NextCursor);
    }

    [Fact]
    public async Task Search_AllTruncated_SignalCases()
    {
        var fixture = await IndexTruncationFixtureAsync();
        await using var session = fixture.Session;
        var search = fixture.Search;

        {
            var facts = ReadSearch(search.LurpSearch(query: "Bothflow", type: "all", limit: 5));
            Assert.Equal(10, facts.Sources.Length + facts.Symbols.Length);
            Assert.Equal(5, facts.Sources.Length);
            Assert.Equal(5, facts.Symbols.Length);
            AssertTruncated(facts, true);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Fullflow", type: "all", limit: 5));
            Assert.Equal(10, facts.Sources.Length + facts.Symbols.Length);
            AssertTruncated(facts, false);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Absentneedle", type: "all", limit: 5));
            Assert.Equal(0, facts.Sources.Length + facts.Symbols.Length);
            AssertTruncated(facts, false);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Srconly", type: "all", limit: 5, snippet_tokens: 1));
            Assert.Equal(5, facts.Sources.Length + facts.Symbols.Length);
            AssertTruncated(facts, true);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Symonly", type: "all", limit: 5, kind: "Method"));
            Assert.Equal(1, facts.Sources.Length + facts.Symbols.Length);
            AssertTruncated(facts, false);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Srconly", type: "source", limit: 5));
            Assert.Equal(5, facts.Sources.Length + facts.Symbols.Length);
            AssertTruncated(facts, true);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Srconly", type: "source", limit: 6));
            Assert.Equal(6, facts.Sources.Length + facts.Symbols.Length);
            AssertTruncated(facts, false);
        }

        string cursor;
        var ids = new List<string>();
        {
            var facts = ReadSearch(search.LurpSearch(query: "Symonly", type: "symbol", limit: 5));
            Assert.Equal(5, facts.Symbols.Length);
            Assert.Equal("limit", facts.Page.PageEnd);
            cursor = facts.Page.NextCursor!;
            Assert.False(string.IsNullOrEmpty(cursor));
            ids.AddRange(facts.Symbols.Select(r => r.SymbolId));
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Symonly", type: "symbol", limit: 5, cursor: cursor));
            Assert.Equal(2, facts.Symbols.Length);
            Assert.Null(facts.Page.NextCursor);
            Assert.Null(facts.Page.PageEnd);
            ids.AddRange(facts.Symbols.Select(r => r.SymbolId));
        }
        Assert.Equal(7, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(5, "-- 5 result(s); truncated (more results exist)")]
    [InlineData(6, "-- 6 result(s)")]
    public async Task Search_CliSourceSummary_ReportsTruncation(int limit, string expected)
    {
        var fixture = await IndexTruncationFixtureAsync();
        await using var session = fixture.Session;

        var output = CapturingOutputSink.Capture(sink => SearchHandler.Run(
            ["--query=Srconly", "--type=source", $"--limit={limit}", "--output=summary", $"--output-dir={Path.GetDirectoryName(DbPath)!}"],
            sink));

        Assert.Null(output.Failure);
        Assert.Equal(expected, output.Stdout.TrimEnd().Split(Environment.NewLine)[^1]);
    }

    [Fact]
    public async Task Search_NonResumableByteCut_HasDistinctPageEnd()
    {
        var fixture = await IndexTruncationFixtureAsync();
        await using var session = fixture.Session;
        var search = fixture.Search;

        foreach (var (query, type) in new[] { ("Bothflow", "all"), ("Srconly", "source") })
        {
            var facts = ReadSearch(search.LurpSearch(query: query, type: type, limit: 5, max_bytes: 700));
            var returned = facts.Sources.Length + facts.Symbols.Length;
            Assert.InRange(returned, 1, 9);
            Assert.Null(facts.Page.NextCursor);
            Assert.Equal("truncated", facts.Page.PageEnd);
        }

        {
            var facts = ReadSearch(search.LurpSearch(query: "Symonly", type: "symbol", limit: 5, max_bytes: 700));
            Assert.Equal("size", facts.Page.PageEnd);
            Assert.False(string.IsNullOrEmpty(facts.Page.NextCursor));
        }
    }
}
