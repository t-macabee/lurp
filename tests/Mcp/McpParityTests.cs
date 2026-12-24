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
                location.GetProperty("end_line").GetInt32(),
                location.GetProperty("is_generated").GetBoolean()))
            .ToArray();

    [Fact]
    public async Task GetSource_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, source) = McpReplyReader.ReadSource(new GetSourceTool(session).LurpGetSource(document: Document));

        Assert.Equal(Source, source);
        Assert.Equal(RunCli(GetSourceHandler.Run, [$"--document={Document}", $"--snapshot={snapshotId}"]), source);
        Assert.Equal(snapshotId, mcpSnapshotId);
    }

    [Theory]
    [InlineData(2, "T:ParityProj.Foo", 2, 5)]
    [InlineData(3, BarId, 3, 3)]
    public async Task Navigate_Parity(int line, string symbol, int start, int end)
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, target) = McpReplyReader.ReadNavigate(new NavigateTool(session).LurpNavigate(file: Document, line: line));
        using var cli = RunCliJson(NavigateHandler.Run, [$"--file={Document}", $"--line={line}", $"--snapshot={snapshotId}"]);

        Assert.NotNull(target);
        Assert.Equal(symbol, SymbolId.DocCommentIdOf(target.SymbolId));
        Assert.Equal(start, target.StartLine);
        Assert.Equal(end, target.EndLine);
        var cliTarget = cli.RootElement.GetProperty("target");
        Assert.Equal(new NavigateTargetFact(
            cliTarget.GetProperty("symbol_id").GetString()!,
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
        var (mcpSnapshotId, target) = McpReplyReader.ReadNavigate(new NavigateTool(session).LurpNavigate(file: Document, line: 1));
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
        var (mcpSnapshotId, _, item) = McpReplyReader.ReadSymbolSummary(
            new GetSymbolTool(session).LurpGetSymbol(symbol: BarFqn, view: "summary"));
        using var cli = RunCliJson(GetSymbolHandler.Run, [$"--symbol={BarFqn}", "--view=metadata", $"--snapshot={snapshotId}"]);

        Assert.Equal(BarFqn, item.FullyQualifiedName);
        Assert.Equal("Method", item.Kind);
        Assert.Equal(BarId, item.DocCommentId);
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcpSnapshotId);
        var cliItem = cli.RootElement;
        var expected = new SymbolSummaryFact(
            cliItem.GetProperty("symbol_id").GetString()!,
            cliItem.GetProperty("doc_comment_id").GetString()!,
            cliItem.GetProperty("fully_qualified_name").GetString()!,
            cliItem.GetProperty("kind").GetString()!,
            cliItem.GetProperty("declaration_count").GetInt32(),
            cliItem.GetProperty("is_partial").GetBoolean(),
            CliLocations(cliItem.GetProperty("locations")));
        Assert.Equal(expected, item);
    }

    [Fact]
    public async Task Search_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, results, returned, hasNextCursor) =
            McpReplyReader.ReadSearch(new SearchTool(session).LurpSearch(query: "Foo", type: "symbol"));
        using var cli = RunCliJson(SearchHandler.Run, ["--query=Foo", "--type=symbol", "--output=json", $"--snapshot={snapshotId}"]);

        Assert.Equal(["global::ParityProj.Foo", BarFqn, "global::ParityProj.Foo.Caller"],
            results.Select(row => row.FullyQualifiedName));
        var cliResults = cli.RootElement.GetProperty("results").EnumerateArray()
            .Select(row => new SearchHitFact(
                row.GetProperty("symbol_id").GetString()!,
                row.GetProperty("fully_qualified_name").GetString()!,
                row.GetProperty("kind").GetString()!))
            .ToArray();
        Assert.Equal(cliResults, results);
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcpSnapshotId);
        Assert.Equal(cli.RootElement.GetProperty("page").GetProperty("returned").GetInt32(), returned);
        Assert.Equal(cli.RootElement.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.String, hasNextCursor);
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
        Assert.Equal(cli.RootElement.GetProperty("symbol_id").GetString(), mcp.SymbolId);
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
        Assert.Equal(cli.RootElement.GetProperty("page").GetProperty("returned").GetInt32(), mcp.Returned);

        static (string ChangeType, string SymbolId)[] Changes(JsonElement root) =>
            root.GetProperty("changes").EnumerateArray()
                .Select(row => (row.GetProperty("change_type").GetString()!,
                    row.GetProperty("symbol_id").GetString()!))
                .OrderBy(row => row.Item1, StringComparer.Ordinal)
                .ThenBy(row => row.Item2, StringComparer.Ordinal)
                .ToArray();

        var expected = Changes(cli.RootElement);
        var actual = mcp.Changes.OrderBy(row => row.ChangeType, StringComparer.Ordinal)
            .ThenBy(row => row.SymbolId, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, actual);
        Assert.Equal(
            [("symbol_removed", "M:ParityDiffProj.Foo.Bar"),
             ("symbol_added", "M:ParityDiffProj.Foo.Bar(System.Int32)"),
             ("symbol_added", "M:ParityDiffProj.Foo.New")],
            actual.Where(row => row.ChangeType is "symbol_added" or "symbol_removed")
                .Select(row => (row.ChangeType, Symbol: SymbolId.DocCommentIdOf(row.SymbolId)))
                .OrderBy(row => row.Symbol, StringComparer.Ordinal));
    }

    [Fact]
    public async Task GetAnnotations_Parity()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var annotation = RunCli(AnnotationHandler.RunAnnotate, [$"--symbol={BarFqn}", "--annotation-kind=note", "--value=parity"]);
        using var created = JsonDocument.Parse(annotation);
        var annotationId = created.RootElement.GetProperty("annotation_id").GetInt64();

        await using var session = CreateSession();
        var (mcpSnapshotId, returned, total, annotations) =
            McpReplyReader.ReadAnnotations(new AnnotationsTool(session).LurpGetAnnotations(symbol: BarFqn, kind: "note"));
        using var cli = RunCliJson(AnnotationHandler.RunGetAnnotations, [$"--symbol={BarFqn}", "--kind=note", "--output=json", $"--snapshot={snapshotId}"]);

        var row = Assert.Single(annotations);
        Assert.Equal(BarId, SymbolId.DocCommentIdOf(row.SymbolId));
        Assert.Equal("note", row.Kind);
        Assert.Equal("parity", row.Value);
        Assert.Equal(annotationId, row.AnnotationId);
        Assert.Null(row.DocumentPath);
        var cliRow = Assert.Single(cli.RootElement.GetProperty("annotations").EnumerateArray());
        Assert.Equal(new AnnotationFact(
            cliRow.GetProperty("annotation_id").GetInt64(),
            cliRow.GetProperty("symbol_id").GetString()!,
            cliRow.GetProperty("kind").GetString()!,
            cliRow.GetProperty("value").GetString()!,
            cliRow.GetProperty("document_path").ValueKind == JsonValueKind.String
                ? cliRow.GetProperty("document_path").GetString()
                : null), row);
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcpSnapshotId);
        Assert.Equal(cli.RootElement.GetProperty("page").GetProperty("returned").GetInt32(), returned);
        Assert.Equal(cli.RootElement.GetProperty("page").GetProperty("total").GetInt32(), total);
    }

    [Fact]
    public async Task Timings_Parity_WithCliJson()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        await using var session = CreateSession();
        var (mcpSnapshotId, mcpTotal, mcpSteps, mcpMetrics) =
            McpReplyReader.ReadTimings(new TimingsTool(session).LurpTimings(snapshot_id: snapshotId));

        Assert.Equal(snapshotId, mcpSnapshotId);

        using var store = OpenStore(DbPath);
        var direct = store.GetTimings(snapshotId);
        var expectedTotal = direct.Sum(t => t.ElapsedMs);

        Assert.Equal(expectedTotal, mcpTotal);
        Assert.Equal(direct.Count, mcpSteps.Length);

        for (var idx = 0; idx < direct.Count; idx++)
        {
            Assert.Equal(direct[idx].StepName, mcpSteps[idx].Step);
            Assert.Equal(direct[idx].ElapsedMs, mcpSteps[idx].ElapsedMs);
            var expectedPct = expectedTotal > 0 ? Math.Round((double)direct[idx].ElapsedMs / expectedTotal * 100, 1) : 0;
            Assert.Equal(expectedPct, mcpSteps[idx].Percent);
        }

        using var cli = RunCliJson(TimingsHandler.Run, ["--json", $"--snapshot={snapshotId}"]);
        Assert.NotEmpty(mcpMetrics);
        Assert.Equal(cli.RootElement.GetProperty("snapshot_id").GetString(), mcpSnapshotId);
        Assert.Equal(cli.RootElement.GetProperty("total_ms").GetInt64(), mcpTotal);
        var cliSteps = cli.RootElement.GetProperty("steps").EnumerateArray()
            .Select(step => (step.GetProperty("step").GetString()!,
                step.GetProperty("elapsed_ms").GetInt64(),
                step.GetProperty("percent").GetDouble()))
            .ToArray();
        Assert.Equal(cliSteps, mcpSteps);
        var cliMetrics = cli.RootElement.GetProperty("metrics").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetRawText(), StringComparer.Ordinal);
        Assert.Equal(cliMetrics.Keys.Order(StringComparer.Ordinal), mcpMetrics.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, value) in cliMetrics)
            Assert.Equal(value, mcpMetrics[key]);
    }
}
