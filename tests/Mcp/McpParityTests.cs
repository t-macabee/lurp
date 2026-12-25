using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpParityTests : IntegrationTestBase
{
    private const string Document = "src/ParityProj/Models.cs";
    private const string BarFqn = "global::ParityProj.Foo.Bar";
    private const string BarId = "M:ParityProj.Foo.Bar";
    private const string Source = """
        namespace ParityProj {
            public class Foo {
                public void Bar() {}
                public void Caller() { Bar(); }
            }
        }
        """;

    private Task<string> IndexFixtureAndGetSnapshot() =>
        IndexFullAsync("ParityProj", new Dictionary<string, string> { ["Models.cs"] = Source });

    private McpSessionContext CreateSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    private string RunCli(Action<string[], IOutputSink> run, string[] args)
    {
        var output = new CapturingOutputSink();
        run([.. args, $"--output-dir={Path.GetDirectoryName(DbPath)!}"], output);
        return output.Stdout;
    }

    private JsonDocument RunCliJson(Action<string[], IOutputSink> run, string[] args) =>
        JsonDocument.Parse(RunCli(run, args));

    private static SymbolLocationFact[] CliLocations(JsonElement locations) =>
        locations.EnumerateArray()
            .Select(location => new SymbolLocationFact(
                location.GetProperty("document_path").GetString()!,
                location.GetProperty("start_line").GetInt32(),
                location.GetProperty("start_column").GetInt32(),
                location.GetProperty("end_line").GetInt32(),
                location.GetProperty("end_column").GetInt32(),
                location.GetProperty("is_generated").GetBoolean()))
            .ToArray();

    private static int? JsonIntOrNull(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    private static string? JsonStringOrNull(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void AssertPageMatches(JsonElement cliPage, PageFact mcpPage)
    {
        Assert.Equal(cliPage.GetProperty("returned").GetInt32(), mcpPage.Returned);
        Assert.Equal(JsonIntOrNull(cliPage, "total"), mcpPage.Total);
        var cliRemaining = JsonIntOrNull(cliPage, "remaining");
        Assert.Equal(cliRemaining is > 0 ? cliRemaining : null, mcpPage.Remaining);
        Assert.Equal(JsonStringOrNull(cliPage, "next_cursor") is not null, mcpPage.NextCursor is not null);
        Assert.Equal(JsonStringOrNull(cliPage, "page_end"), mcpPage.PageEnd);
    }

    [Fact]
    public async Task GetSource_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, source) = McpReplyReader.ReadSource(new GetSymbolTool(session).LurpGetSymbol(file: Document, start_line: 1));

        Assert.Equal(Source, source);
        Assert.Equal(RunCli(GetSourceHandler.Run, [$"--document={Document}", $"--snapshot={snapshotId}"]), source);
        Assert.Equal(snapshotId, mcpSnapshotId);
    }

    [Fact]
    public async Task Outline_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var mcp = McpReplyReader.ReadOutline(new GetSymbolTool(session).LurpGetSymbol(file: Document, snapshot_id: snapshotId));
        using var cli = RunCliJson(OutlineHandler.Run, [$"--document={Document}", "--output=json", $"--snapshot={snapshotId}"]);

        var cliDeclarations = cli.RootElement.GetProperty("declarations").EnumerateArray().ToList();
        Assert.Equal(cliDeclarations.Count, mcp.Declarations.Length);
        for (var i = 0; i < cliDeclarations.Count; i++)
        {
            var c = cliDeclarations[i];
            var m = mcp.Declarations[i];
            Assert.Equal(CompactId(c.GetProperty("symbol_id").GetString()!), m.SymbolId);
            Assert.Equal(c.GetProperty("kind").GetString(), m.Kind);
            Assert.Equal(c.GetProperty("start_line").GetInt32(), m.StartLine);
            Assert.Equal(c.GetProperty("end_line").GetInt32(), m.EndLine);
            Assert.Equal(c.TryGetProperty("signature_start_line", out var sig) && sig.ValueKind == JsonValueKind.Number ? sig.GetInt32() : (int?)null, m.SignatureStartLine);
            Assert.Equal(c.TryGetProperty("name_start_line", out var name) && name.ValueKind == JsonValueKind.Number ? name.GetInt32() : (int?)null, m.NameStartLine);
            Assert.Equal(c.GetProperty("is_partial").GetBoolean(), m.IsPartial);
            Assert.Equal(c.GetProperty("is_generated").GetBoolean(), m.IsGenerated);
        }
        Assert.Equal(cli.RootElement.GetProperty("document").GetString(), mcp.Document);
        AssertPageMatches(cli.RootElement.GetProperty("page"), mcp.Page);
        Assert.Equal(snapshotId, mcp.SnapshotId);
    }

    [Theory]
    [InlineData(2, "T:ParityProj.Foo", 2, 5)]
    [InlineData(3, BarId, 3, 3)]
    public async Task Navigate_Parity(int line, string symbol, int start, int end)
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, target) = McpReplyReader.ReadNavigate(new GetSymbolTool(session).LurpGetSymbol(file: Document, line: line));
        using var cli = RunCliJson(NavigateHandler.Run, [$"--file={Document}", $"--line={line}", $"--snapshot={snapshotId}"]);

        Assert.NotNull(target);
        Assert.Equal(symbol, SymbolId.DocCommentIdOf(target.SymbolId));
        Assert.Equal(start, target.StartLine);
        Assert.Equal(end, target.EndLine);
        var cliTarget = cli.RootElement.GetProperty("target");
        Assert.Equal(new NavigateTargetFact(
            CompactId(cliTarget.GetProperty("symbol_id").GetString()!),
            cliTarget.GetProperty("document_path").GetString()!,
            cliTarget.GetProperty("start_line").GetInt32(),
            cliTarget.GetProperty("end_line").GetInt32()), target);
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcpSnapshotId);
    }

    [Fact]
    public async Task Navigate_NullTarget_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, target) = McpReplyReader.ReadNavigate(new GetSymbolTool(session).LurpGetSymbol(file: Document, line: 1));
        Assert.Null(target);

        using var cli = RunCliJson(NavigateHandler.Run, [$"--file={Document}", "--line=1", $"--snapshot={snapshotId}"]);

        Assert.Equal(JsonValueKind.Null, cli.RootElement.GetProperty("target").ValueKind);
        Assert.True(cli.RootElement.TryGetProperty("freshness", out _));
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcpSnapshotId);
    }

    [Fact]
    public async Task SymbolMetadata_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var mcp = McpReplyReader.ReadSymbol(
            new GetSymbolTool(session).LurpGetSymbol(symbol: BarFqn, view: "summary"));
        using var cli = RunCliJson(GetSymbolHandler.Run, [$"--symbol={BarFqn}", "--view=metadata", $"--snapshot={snapshotId}"]);

        Assert.Equal(snapshotId, mcp.SnapshotId);
        var cliItem = cli.RootElement;
        var item = Assert.Single(mcp.Items);
        var assemblyIdentity = cliItem.GetProperty("assembly_identity").GetString()!;
        var comma = assemblyIdentity.IndexOf(',');
        var expectedProject = (comma >= 0 ? assemblyIdentity[..comma] : assemblyIdentity).Trim();
        Assert.Equal(McpReplyReader.StripGlobal(BarFqn), item.FullyQualifiedName);
        Assert.Equal("Method", item.Kind);
        Assert.Equal(BarId, item.SymbolId);
        Assert.Equal(expectedProject, item.Project);
        var expected = new SymbolSummaryFact(
            CompactId(cliItem.GetProperty("symbol_id").GetString()!),
            cliItem.GetProperty("doc_comment_id").GetString()!,
            McpReplyReader.StripGlobal(cliItem.GetProperty("fully_qualified_name").GetString()!),
            cliItem.GetProperty("kind").GetString()!,
            cliItem.GetProperty("declaration_count").GetInt32(),
            cliItem.GetProperty("is_partial").GetBoolean(),
            CliLocations(cliItem.GetProperty("locations")));
        Assert.Equal(expected, new SymbolSummaryFact(item.SymbolId, CompactId(item.SymbolId), item.FullyQualifiedName ?? string.Empty,
            item.Kind, item.DeclarationCount, item.IsPartial, item.Locations));

        var metadataElement = cliItem.GetProperty("metadata");
        var (signature, meta) = CompactParityOracle.MetadataFields(
            metadataElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : metadataElement);
        Assert.Equal(signature, item.Signature);
        Assert.Equal(meta.Keys.OrderBy(k => k, StringComparer.Ordinal), item.Meta.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (key, value) in meta)
            Assert.Equal(value, item.Meta[key]);
    }

    [Fact]
    public async Task Search_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var search = McpReplyReader.ReadSearch(new SearchTool(session).LurpSearch(query: "Foo", type: "symbol"));
        using var cli = RunCliJson(SearchHandler.Run, ["--query=Foo", "--type=symbol", "--output=json", $"--snapshot={snapshotId}"]);

        Assert.Equal(["T:ParityProj.Foo", BarId, "M:ParityProj.Foo.Caller"],
            search.Symbols.Select(row => row.SymbolId).ToArray());
        Assert.Equal("Foo", search.Query);
        Assert.Equal("symbol", search.Type);
        var cliResults = cli.RootElement.GetProperty("results").EnumerateArray().ToList();
        Assert.Empty(search.Sources);
        var cliSymbols = cliResults
            .Where(row => row.GetProperty("type").GetString() == "symbol")
            .Select(row => new SearchSymbolFact(
                CompactId(row.GetProperty("symbol_id").GetString()!),
                row.GetProperty("kind").GetString()!,
                JsonStringOrNull(row, "document_path"),
                JsonIntOrNull(row, "start_line"),
                false))
            .ToArray();
        Assert.Equal(cliSymbols, search.Symbols);
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), search.SnapshotId);
        AssertPageMatches(cli.RootElement.GetProperty("page"), search.Page);

        var sourceSearch = McpReplyReader.ReadSearch(new SearchTool(session).LurpSearch(query: "Foo", type: "source"));
        using var cliSource = RunCliJson(SearchHandler.Run, ["--query=Foo", "--type=source", "--output=json", $"--snapshot={snapshotId}"]);
        var cliSourceRows = cliSource.RootElement.GetProperty("results").EnumerateArray()
            .Where(row => row.GetProperty("type").GetString() == "source")
            .Select(row => new SearchSourceFact(
                row.GetProperty("document_path").GetString()!,
                CompactParityOracle.Inline(row.GetProperty("snippet").GetString())))
            .ToArray();
        Assert.NotEmpty(cliSourceRows);
        Assert.Equal(cliSourceRows, sourceSearch.Sources);
        Assert.Empty(sourceSearch.Symbols);
        AssertPageMatches(cliSource.RootElement.GetProperty("page"), sourceSearch.Page);
    }

    [Fact]
    public async Task Impact_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        const string caller = "global::ParityProj.Foo.Caller";
        var mcp = McpReplyReader.ReadImpact(new ImpactTool(session).LurpImpact(symbol: caller, direction: "downstream", max_depth: 1, include_groups: true));
        using var cli = RunCliJson(ImpactHandler.Run, [$"--symbol={caller}", "--direction=downstream", "--max-depth=1", "--include-groups", "--output=json", $"--snapshot={snapshotId}"]);

        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcp.SnapshotId);
        Assert.Equal(CompactId(cli.RootElement.GetProperty("symbol_id").GetString()!), mcp.SymbolId);
        Assert.Equal(cli.RootElement.GetProperty("direction").GetString(), mcp.Direction);
        Assert.Equal(cli.RootElement.GetProperty("frontier_count").GetInt32(), mcp.FrontierCount);
        Assert.Equal(cli.RootElement.GetProperty("page").GetProperty("returned").GetInt32(), mcp.Returned);

        var target = Assert.Single(mcp.Symbols, row => SymbolId.DocCommentIdOf(row.SymbolId) == BarId);
        Assert.Equal(1, target.Depth);
        Assert.Equal(1, target.ShortestPathCount);
        Assert.Equal(McpReplyReader.CliImpactSymbols(cli.RootElement), mcp.Symbols);
        Assert.Equal(McpReplyReader.CliImpactGroups(cli.RootElement), mcp.Groups);
    }

    [Fact]
    public async Task Diff_Parity()
    {
        const string project = "ParityDiffProj";
        var snap1 = await IndexFullAsync(project, new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace ParityDiffProj { public class Foo { public void Bar() {} } }"
        });
        WriteFile(project, "Models.cs", "namespace ParityDiffProj { public class Foo { public void Bar(int x) {} public int New() => 1; } }");
        var snap2 = await RunIncrementalIndexAsync();
        await using var session = CreateSession();
        var mcp = McpReplyReader.ReadDiff(new DiffTool(session).LurpDiff(from_snapshot: snap1, to_snapshot: snap2));
        using var cli = RunCliJson(DiffHandler.Run, [$"--from-snapshot={snap1}", $"--to-snapshot={snap2}"]);

        Assert.Equal(cli.RootElement.GetProperty("from_snapshot").GetString(), mcp.FromSnapshot);
        Assert.Equal(cli.RootElement.GetProperty("to_snapshot").GetString(), mcp.ToSnapshot);
        Assert.Equal(cli.RootElement.GetProperty("skipped_comparisons").GetInt32(), mcp.SkippedComparisons);
        AssertPageMatches(cli.RootElement.GetProperty("page"), mcp.Page);

        static (string ChangeType, string SymbolId)[] Changes(JsonElement root) =>
            root.GetProperty("changes").EnumerateArray()
                .Select(row => (row.GetProperty("change_type").GetString()!,
                    CompactId(row.GetProperty("symbol_id").GetString()!)))
                .OrderBy(row => row.Item1, StringComparer.Ordinal)
                .ThenBy(row => row.Item2, StringComparer.Ordinal)
                .ToArray();

        var expected = Changes(cli.RootElement);
        var actual = mcp.Changes.Select(row => (row.ChangeType, row.SymbolId))
            .OrderBy(row => row.ChangeType, StringComparer.Ordinal)
            .ThenBy(row => row.SymbolId, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, actual);
        Assert.Equal(
            [("symbol_removed", "M:ParityDiffProj.Foo.Bar"),
             ("symbol_added", "M:ParityDiffProj.Foo.Bar(System.Int32)"),
             ("symbol_added", "M:ParityDiffProj.Foo.New")],
            actual.Where(row => row.ChangeType is "symbol_added" or "symbol_removed")
                .Select(row => (row.ChangeType, Symbol: row.SymbolId))
                .OrderBy(row => row.Symbol, StringComparer.Ordinal));

        static string DetailKey(Dictionary<string, string> fields) =>
            string.Join("\u001f", fields.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));

        var expectedWithDetail = cli.RootElement.GetProperty("changes").EnumerateArray()
            .Select(row =>
            {
                var detail = row.GetProperty("detail");
                var fields = CompactParityOracle.DetailFields(
                    detail.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : detail);
                return (
                    ChangeType: row.GetProperty("change_type").GetString()!,
                    SymbolId: CompactId(row.GetProperty("symbol_id").GetString()!),
                    Detail: DetailKey(fields));
            })
            .OrderBy(row => row.ChangeType, StringComparer.Ordinal)
            .ThenBy(row => row.SymbolId, StringComparer.Ordinal)
            .ThenBy(row => row.Detail, StringComparer.Ordinal)
            .ToArray();
        var actualWithDetail = mcp.Changes
            .Select(row => (
                row.ChangeType,
                row.SymbolId,
                Detail: DetailKey(CompactParityOracle.ParseDetailFields(row.Detail))))
            .OrderBy(row => row.ChangeType, StringComparer.Ordinal)
            .ThenBy(row => row.SymbolId, StringComparer.Ordinal)
            .ThenBy(row => row.Detail, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedWithDetail, actualWithDetail);
    }

}
