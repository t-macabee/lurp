using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;

namespace Lurp.Tests;

public sealed class SymbolLocationAndStatusFilterTests : IntegrationTestBase
{
    private async Task IndexFixtureAsync()
    {
        CreateProject("LocProj", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace LocProj;\n\npublic class Foo\n{\n    public void Bar() { }\n}\n\ninternal class Helper\n{\n    internal void UnusedMethod() { }\n}\n"
        });
        await RunFullIndexAsync(DbPath);
    }

    private McpSessionContext CreateSession() => McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    private string[] DeadArgs(params string[] extra) =>
        ["--mode=dead-candidates", $"--output-dir={TestDir}", "--include-public", .. extra];

    [Fact]
    public async Task Search_SymbolResultCarriesFirstDeclaration()
    {
        await IndexFixtureAsync();
        var stdout = await CliModeRunner.RunAsync("search", [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--type=symbol",
            "--query=UnusedMethod"
        ]);

        using var doc = JsonDocument.Parse(stdout);
        var item = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal("src/LocProj/Models.cs", item.GetProperty("document_path").GetString());
        Assert.Equal(10, item.GetProperty("start_line").GetInt32());
    }

    [Fact]
    public async Task McpSearch_SymbolResultCarriesFirstDeclaration()
    {
        await IndexFixtureAsync();
        await using var session = CreateSession();
        var tool = new SearchTool(session);

        using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch("Foo", type: "symbol", kind: "Type")));
        var item = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal("src/LocProj/Models.cs", item.GetProperty("document_path").GetString());
        Assert.Equal(3, item.GetProperty("start_line").GetInt32());
    }

    private async Task<JsonElement> SearchSymbolsAsync(string query, params string[] extra)
    {
        var stdout = await CliModeRunner.RunAsync("search", [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--type=symbol",
            $"--query={query}",
            .. extra
        ]);
        using var doc = JsonDocument.Parse(stdout);
        return doc.RootElement.GetProperty("results").Clone();
    }

    [Fact]
    public async Task Search_PartialSymbol_PrefersNonGeneratedDeclarationThenPathOrder()
    {
        CreateProject("PartProj", new Dictionary<string, string>
        {
            ["Aaa.g.cs"] = "namespace PartProj;\n\ninternal partial class Widget\n{\n}\n",
            ["Zed.cs"] = "namespace PartProj;\n\ninternal partial class Widget\n{\n}\n",
            ["Mid.cs"] = "namespace PartProj;\n\n\n\ninternal partial class Widget\n{\n}\n"
        });
        await RunFullIndexAsync(DbPath);

        var item = Assert.Single((await SearchSymbolsAsync("Widget", "--kind=Type")).EnumerateArray());
        Assert.Equal("src/PartProj/Mid.cs", item.GetProperty("document_path").GetString());
        Assert.Equal(5, item.GetProperty("start_line").GetInt32());
    }

    [Fact]
    public async Task Search_GeneratedOnlySymbol_CarriesGeneratedDeclaration()
    {
        CreateProject("GenProj", new Dictionary<string, string>
        {
            ["Gen.g.cs"] = "namespace GenProj;\n\ninternal class OnlyGenerated\n{\n}\n",
            ["Plain.cs"] = "namespace GenProj;\n\ninternal class Plain\n{\n}\n"
        });
        await RunFullIndexAsync(DbPath);

        var item = Assert.Single((await SearchSymbolsAsync("OnlyGenerated", "--include-generated")).EnumerateArray());
        Assert.Equal("src/GenProj/Gen.g.cs", item.GetProperty("document_path").GetString());
        Assert.Equal(3, item.GetProperty("start_line").GetInt32());
    }

    [Fact]
    public async Task Search_SeveralSymbolResults_EachCarryTheirOwnDeclaration()
    {
        CreateProject("ManyProj", new Dictionary<string, string>
        {
            ["One.cs"] = "namespace ManyProj;\n\ninternal class Alpha\n{\n}\n",
            ["Two.cs"] = "namespace ManyProj;\n\n\n\ninternal class AlphaTwo\n{\n    internal void AlphaRun() { }\n}\n"
        });
        await RunFullIndexAsync(DbPath);

        var byName = (await SearchSymbolsAsync("Alpha")).EnumerateArray()
            .ToDictionary(r => r.GetProperty("fully_qualified_name").GetString()!);
        Assert.Equal(("src/ManyProj/One.cs", 3), Location(byName["global::ManyProj.Alpha"]));
        Assert.Equal(("src/ManyProj/Two.cs", 5), Location(byName["global::ManyProj.AlphaTwo"]));
        Assert.Equal(("src/ManyProj/Two.cs", 7), Location(byName["global::ManyProj.AlphaTwo.AlphaRun"]));

        static (string?, int) Location(JsonElement r) =>
            (r.GetProperty("document_path").GetString(), r.GetProperty("start_line").GetInt32());
    }

    private async Task IndexStatusPagingFixtureAsync()
    {
        CreateProject("PageProj", new Dictionary<string, string>
        {
            ["Dead.cs"] = "namespace PageProj;\n\ninternal class Dead\n{\n    internal void A() { }\n    internal void B() { }\n    internal void C() { }\n}\n",
            ["Live.cs"] = "namespace PageProj;\n\npublic class Live\n{\n    public void Run() { }\n}\n"
        });
        await RunFullIndexAsync(DbPath);
    }

    [Fact]
    public async Task DeadCandidates_StatusFilter_PagesThroughOnlyThatStatus()
    {
        await IndexStatusPagingFixtureAsync();

        var expected = new[] { "M:PageProj.Dead.A", "M:PageProj.Dead.B", "M:PageProj.Dead.C", "T:PageProj.Dead" };
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var args = cursor == null
                ? DeadArgs("--status=proved_dead", "--limit=1")
                : DeadArgs("--status=proved_dead", "--limit=1", $"--cursor={cursor}");
            var run = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run(args, sink));
            Assert.Null(run.Failure);
            using var doc = JsonDocument.Parse(run.Stdout);
            var page = doc.RootElement.GetProperty("page");
            var candidate = Assert.Single(doc.RootElement.GetProperty("candidates").EnumerateArray());
            Assert.Equal("proved_dead", candidate.GetProperty("status").GetString());
            Assert.Equal(expected.Length, page.GetProperty("total").GetInt32());
            Assert.Equal(expected.Length - pages - 1, page.GetProperty("remaining").GetInt32());
            seen.Add(candidate.GetProperty("symbol_id").GetString()!.Split('|')[0]);
            cursor = page.GetProperty("next_cursor").GetString();
            pages++;
        } while (cursor != null && pages < 10);

        Assert.Equal(expected.Order(StringComparer.Ordinal), seen);
    }

    [Fact]
    public async Task DeadCandidates_StatusCursorResumedWithoutStatus_ErrorNamesStatus()
    {
        await IndexStatusPagingFixtureAsync();

        var first = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run(DeadArgs("--status=proved_dead", "--limit=1"), sink));
        Assert.Null(first.Failure);
        using var doc = JsonDocument.Parse(first.Stdout);
        var cursor = doc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);

        var resumed = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run(DeadArgs("--limit=1", $"--cursor={cursor}"), sink));
        Assert.NotNull(resumed.Failure);
        Assert.Contains("project/document/kind/status/include_* filters", resumed.Stderr + resumed.Failure!.Message);
    }

    [Fact]
    public async Task DeadCandidates_StatusFilter_KeepsOnlyThatStatusAndCounts()
    {
        await IndexFixtureAsync();

        var unfiltered = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run(DeadArgs(), sink));
        var filtered = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run(DeadArgs("--status=PROVED_DEAD"), sink));
        Assert.Null(filtered.Failure);

        using var all = JsonDocument.Parse(unfiltered.Stdout);
        using var only = JsonDocument.Parse(filtered.Stdout);
        var allStatuses = all.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("status").GetString()).ToList();
        Assert.Contains("uncertain_dead", allStatuses);
        Assert.Contains("proved_dead", allStatuses);

        var kept = only.RootElement.GetProperty("candidates").EnumerateArray().ToList();
        Assert.NotEmpty(kept);
        Assert.All(kept, c => Assert.Equal("proved_dead", c.GetProperty("status").GetString()));
        Assert.Equal(allStatuses.Count(s => s == "proved_dead"), kept.Count);
        Assert.Equal(kept.Count, only.RootElement.GetProperty("dead_count").GetInt32());
        Assert.Equal(0, only.RootElement.GetProperty("uncertain_count").GetInt32());
        Assert.Equal(kept.Count, only.RootElement.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal("proved_dead", only.RootElement.GetProperty("filters").GetProperty("status").GetString());
    }

    [Fact]
    public void DeadCandidates_Cli_UnknownStatus_Fails()
    {
        var ex = Assert.Throws<CliExitException>(() => DeadCandidatesHandler.Run([
            "--mode=dead-candidates", "--status=bogus", $"--output-dir={TestDir}"
        ], new CapturingOutputSink()));
        Assert.Contains("--status must be one of: proved_dead, uncertain_dead, unresolved, uncertain", ex.Message);
    }

    [Fact]
    public async Task DeadCandidates_Mcp_StatusFilterAndUnknownStatus()
    {
        await IndexFixtureAsync();
        await using var session = CreateSession();
        var tool = new DeadCandidatesTool(session);

        using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpDeadCandidates(include_public: true, status: "uncertain_dead")));
        var kept = doc.RootElement.GetProperty("candidates").EnumerateArray().ToList();
        Assert.NotEmpty(kept);
        Assert.All(kept, c => Assert.Equal("uncertain_dead", c.GetProperty("status").GetString()));

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDeadCandidates(status: "bogus")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }
}
