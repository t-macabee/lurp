using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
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

    private static int CountOfType(JsonElement root, string type) =>
        root.GetProperty("results").EnumerateArray()
            .Count(r => r.GetProperty("type").GetString() == type);

    private static void AssertTruncated(JsonElement root, bool expected)
    {
        Assert.False(root.TryGetProperty("truncated", out _));
        var page = root.GetProperty("page");
        Assert.Equal(expected ? "limit" : null, page.GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
    }

    [Fact]
    public async Task Search_AllTruncated_SignalCases()
    {
        var fixture = await IndexTruncationFixtureAsync();
        await using var session = fixture.Session;
        var search = fixture.Search;

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Bothflow", type: "all", limit: 5))))
        {
            var root = doc.RootElement;
            Assert.Equal(10, root.GetProperty("results").GetArrayLength());
            Assert.Equal(5, CountOfType(root, "source"));
            Assert.Equal(5, CountOfType(root, "symbol"));
            AssertTruncated(root, true);
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Fullflow", type: "all", limit: 5))))
        {
            var root = doc.RootElement;
            Assert.Equal(10, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Absentneedle", type: "all", limit: 5))))
        {
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Srconly", type: "all", limit: 5, snippet_tokens: 1))))
        {
            var root = doc.RootElement;
            Assert.Equal(5, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, true);
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Symonly", type: "all", limit: 5, kind: "Method"))))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Srconly", type: "source", limit: 5))))
        {
            var root = doc.RootElement;
            Assert.Equal(5, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, true);
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Srconly", type: "source", limit: 6))))
        {
            var root = doc.RootElement;
            Assert.Equal(6, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        string cursor;
        var fqns = new List<string>();
        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Symonly", type: "symbol", limit: 5))))
        {
            var root = doc.RootElement;
            Assert.Equal(5, root.GetProperty("results").GetArrayLength());
            Assert.False(root.TryGetProperty("truncated", out _));
            Assert.Equal("limit", root.GetProperty("page").GetProperty("page_end").GetString());
            cursor = root.GetProperty("page").GetProperty("next_cursor").GetString()!;
            Assert.False(string.IsNullOrEmpty(cursor));
            fqns.AddRange(root.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("fully_qualified_name").GetString()!));
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Symonly", type: "symbol", limit: 5, cursor: cursor))))
        {
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("results").GetArrayLength());
            Assert.False(root.TryGetProperty("truncated", out _));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
            fqns.AddRange(root.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("fully_qualified_name").GetString()!));
        }
        Assert.Equal(7, fqns.Distinct(StringComparer.Ordinal).Count());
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
            using var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: query, type: type, limit: 5, max_bytes: 1200)));
            var root = doc.RootElement;
            var returned = root.GetProperty("results").GetArrayLength();
            Assert.InRange(returned, 1, 4);
            var page = root.GetProperty("page");
            Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
            Assert.Equal("truncated", page.GetProperty("page_end").GetString());
        }

        using (var doc = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Symonly", type: "symbol", limit: 5, max_bytes: 1200))))
        {
            var page = doc.RootElement.GetProperty("page");
            Assert.Equal("size", page.GetProperty("page_end").GetString());
            Assert.False(string.IsNullOrEmpty(page.GetProperty("next_cursor").GetString()));
        }
    }
}
