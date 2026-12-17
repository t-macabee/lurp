using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lurp.Handlers;
using Lurp.Storage;
using Xunit.Abstractions;

namespace Lurp.Tests;

public sealed class QueryStatementTests(ITestOutputHelper output) : QueryFixture
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static Dictionary<string, string> Fixture(int count, bool separateFiles, bool reversed)
    {
        var callers = Enumerable.Range(0, count).ToList();
        if (reversed)
            callers.Reverse();
        if (!separateFiles)
        {
            var methods = string.Join('\n', callers.Select(i =>
                $"        public static void M{i:D4}() => Hub.Anchor.Go();"));
            return new Dictionary<string, string>
            {
                ["Calls.cs"] = $$"""
                    namespace Hub;
                    public static class Anchor { public static void Go() { } }
                    public static class Callers
                    {
                    {{methods}}
                    }
                    """
            };
        }

        var files = new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Hub; public static class Anchor { public static void Go() { } }"
        };
        foreach (var i in callers)
            files[$"C{i:D4}.cs"] = $"namespace Hub; public static class C{i:D4} {{ public static void M() => Anchor.Go(); }}";
        return files;
    }

    private sealed record Terms(
        int OpenPragmas, int SchemaProbes, int SnapshotBinding, int Resolutions, int SymbolBatches,
        int SpanReads, int DocumentReads, int IncomingPreCounts, int IncomingPages, int LaterKinds,
        int GeneratedBatches, int OutgoingPreCounts, int OutgoingPages, int SiteReads, int FreshnessReads,
        int Unknown, int Total)
    {
        internal static Terms Expected(int callers)
        {
            var pages = Math.Max(1, (callers + 255) / 256);
            var later = callers > 256 ? 1 : 0;
            var sites = Math.Max(1, (callers + 1999) / 2000);
            return new Terms(0, 2, 3, 1, 1, 1, 1, 1, pages, later, 1, 1, 1, sites, 4, 0,
                0 + 2 + 3 + 1 + 1 + 1 + 1 + 1 + pages + later + 1 + 1 + 1 + sites + 4);
        }
    }

    private static Terms Classify(List<string> statements)
    {
        var openPragmas = 0;
        var schema = 0;
        var snapshotBinding = 0;
        var resolutions = 0;
        var symbolBatches = 0;
        var spanReads = 0;
        var documentReads = 0;
        var incomingPreCounts = 0;
        var incomingPages = 0;
        var laterKinds = 0;
        var generatedBatches = 0;
        var outgoingPreCounts = 0;
        var outgoingPages = 0;
        var siteReads = 0;
        var freshnessReads = 0;
        var unknown = 0;
        foreach (var raw in statements)
        {
            var sql = Regex.Replace(raw, @"\s+", " ").Trim();
            if (sql.StartsWith("PRAGMA ", StringComparison.Ordinal))
            {
                openPragmas++;
                continue;
            }
            if (sql.Contains("FROM sqlite_master WHERE type='table' AND name='schema_metadata'", StringComparison.Ordinal) ||
                sql.Contains("SELECT version FROM schema_metadata", StringComparison.Ordinal))
            {
                schema++;
                continue;
            }
            if (sql.Contains("FROM snapshot_pins sp", StringComparison.Ordinal) ||
                sql.Contains("SELECT snapshot_id FROM snapshots WHERE status = 'complete'", StringComparison.Ordinal))
            {
                snapshotBinding++;
                continue;
            }
            if (sql.Contains("FROM symbols s JOIN snapshot_symbols ss", StringComparison.Ordinal) &&
                !sql.Contains("json_each(", StringComparison.Ordinal) &&
                (sql.Contains("AND ss.fqn =", StringComparison.Ordinal) ||
                 sql.Contains("AND s.doc_comment_id =", StringComparison.Ordinal) ||
                 sql.Contains("AND s.symbol_id =", StringComparison.Ordinal)))
            {
                resolutions++;
                continue;
            }
            if (sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal) &&
                sql.Contains("FROM json_each(", StringComparison.Ordinal))
            {
                symbolBatches++;
                continue;
            }
            if (sql.Contains("SELECT d.symbol_id, d.document_version_id, doc.relative_path", StringComparison.Ordinal))
            {
                spanReads++;
                continue;
            }
            if (sql.Contains("WITH requested AS (", StringComparison.Ordinal))
            {
                documentReads++;
                continue;
            }
            if (sql.Contains("SELECT COUNT(*) FROM json_each(", StringComparison.Ordinal) &&
                sql.Contains("INDEXED BY idx_edges_target_kind_source", StringComparison.Ordinal))
            {
                incomingPreCounts++;
                continue;
            }
            if (sql.Contains("SELECT COUNT(*) FROM json_each(", StringComparison.Ordinal) &&
                sql.Contains("INDEXED BY ux_edges_relation", StringComparison.Ordinal))
            {
                outgoingPreCounts++;
                continue;
            }
            if (sql.Contains("FROM edges WHERE snapshot_id =", StringComparison.Ordinal) &&
                sql.Contains("ORDER BY target_symbol_id, kind, source_symbol_id", StringComparison.Ordinal))
            {
                if (sql.Contains("AND target_symbol_id =", StringComparison.Ordinal) &&
                    !sql.Contains("AND source_symbol_id >", StringComparison.Ordinal))
                    laterKinds++;
                else
                    incomingPages++;
                continue;
            }
            if (sql.Contains("FROM edges WHERE snapshot_id =", StringComparison.Ordinal) &&
                sql.Contains("ORDER BY source_symbol_id, target_symbol_id, kind", StringComparison.Ordinal))
            {
                outgoingPages++;
                continue;
            }
            if (sql.Contains("SELECT ss.symbol_id, COALESCE(d.is_generated, 0) = 0", StringComparison.Ordinal))
            {
                generatedBatches++;
                continue;
            }
            if (sql.Contains("FROM json_each(", StringComparison.Ordinal) &&
                sql.Contains("es.document_path", StringComparison.Ordinal))
            {
                siteReads++;
                continue;
            }
            if (sql.Contains("FROM snapshots s JOIN workspaces w", StringComparison.Ordinal) ||
                sql.Contains("FROM project_references pr JOIN projects p", StringComparison.Ordinal) ||
                sql.Contains("FROM projects WHERE snapshot_id =", StringComparison.Ordinal) ||
                sql.Contains("FROM snapshot_documents sd JOIN document_versions dv", StringComparison.Ordinal))
            {
                freshnessReads++;
                continue;
            }
            unknown++;
        }

        return new Terms(openPragmas, schema, snapshotBinding, resolutions, symbolBatches, spanReads,
            documentReads, incomingPreCounts, incomingPages, laterKinds, generatedBatches, outgoingPreCounts,
            outgoingPages, siteReads, freshnessReads, unknown, statements.Count);
    }

    private sealed record Trace(List<string> Statements, JsonElement Anchor, JsonElement Facets, JsonElement Scan, string AnchorId);

    private Trace TraceRequest(string snapshotId, string symbolArg)
    {
        using var store = new SqliteIndexStore(DbPath);
        store.OpenReadOnly();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();

        HandlerBootstrap.RequireCurrentSchemaVersion(store);
        _ = store.GetStalePinnedSnapshotId();
        var resolvedSnapshot = HandlerBootstrap.ResolveSnapshotId(store, null);
        Assert.Equal(snapshotId, resolvedSnapshot);
        var anchorId = HandlerBootstrap.ResolveSymbolArg(store, symbolArg, resolvedSnapshot, false);

        var engineType = typeof(Program).Assembly.GetType("Lurp.Workspace.GraphQueryEngine")
            ?? throw new InvalidOperationException("GraphQueryEngine type is missing.");
        var constructor = engineType.GetConstructors(InstanceMembers).Single(candidate => candidate.GetParameters().Length == 4);
        var engine = constructor.Invoke([store, store, resolvedSnapshot, false]);
        var anchorObject = engineType.GetMethod("DescribeAnchor", InstanceMembers)!.Invoke(engine, [anchorId, CancellationToken.None])!;
        var facetsObject = engineType.GetMethod("ComputeFacets", InstanceMembers)!.Invoke(engine, [anchorId, CancellationToken.None])!;
        var anchor = JsonSerializer.SerializeToElement(anchorObject, anchorObject.GetType());
        var facetResult = JsonSerializer.SerializeToElement(facetsObject, facetsObject.GetType());

        var sink = new CapturingOutputSink();
        var freshness = HandlerBootstrap.ResolveFreshness([$"--output-dir={TestDir}"], store, resolvedSnapshot, sink);
        Assert.Equal("fresh", freshness.State);
        return new Trace([.. trace.Statements], anchor, facetResult.GetProperty("Facets"), facetResult.GetProperty("Scan"), anchorId);
    }

    private static void AssertSameJson(JsonElement left, JsonElement right) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(left.GetRawText()), JsonNode.Parse(right.GetRawText())),
            $"JSON differs:{Environment.NewLine}{left.GetRawText()}{Environment.NewLine}{right.GetRawText()}");

    private async Task AssertHubRequestAsync(string snapshotId, string symbolArg, int count, bool separateFiles)
    {
        var trace = TraceRequest(snapshotId, symbolArg);
        Assert.Equal(count, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", trace.AnchorId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id = @a;",
            ("@s", snapshotId), ("@a", trace.AnchorId)));

        Assert.Equal(trace.AnchorId, trace.Anchor.GetProperty("symbol_id").GetString());
        Assert.Equal("global::Hub.Anchor.Go", trace.Anchor.GetProperty("fqn").GetString());
        Assert.Equal("Method", trace.Anchor.GetProperty("kind").GetString());
        Assert.Equal("Hub", trace.Anchor.GetProperty("project").GetString());
        var span = Assert.Single(trace.Anchor.GetProperty("spans").EnumerateArray());
        Assert.Equal(separateFiles ? "src/Hub/Anchor.cs" : "src/Hub/Calls.cs", span.GetProperty("document").GetString());
        var line = separateFiles ? 1 : 2;
        Assert.Equal((line, line), (span.GetProperty("start_line").GetInt32(), span.GetProperty("end_line").GetInt32()));
        Assert.Equal(1, trace.Anchor.GetProperty("line_count").GetInt32());

        var oracle = FacetOracle(snapshotId, trace.AnchorId, includeGenerated: false);
        var facets = new Dictionary<(string Direction, string Relation), JsonElement>();
        foreach (var facet in trace.Facets.EnumerateArray())
            facets[(facet.GetProperty("direction").GetString()!, facet.GetProperty("relation").GetString()!)] = facet.Clone();
        Assert.Equal(oracle.Keys.OrderBy(static key => key).ToList(), facets.Keys.OrderBy(static key => key).ToList());
        foreach (var (key, expected) in oracle)
            AssertFacetEquals(expected, facets[key]);
        AssertFacetEquals(new Oracle(count, count, count), Assert.Single(facets).Value);
        Assert.Equal(("incoming", "Calls"), Assert.Single(facets).Key);

        Assert.Equal(JsonValueKind.Null, trace.Scan.GetProperty("stop_reason").ValueKind);
        Assert.Equal(count, trace.Scan.GetProperty("examined_edges").GetInt64());
        Assert.Equal(0, trace.Scan.GetProperty("pending_edges").GetInt64());
        Assert.Equal(count + 2, trace.Scan.GetProperty("nodes").GetInt32());

        using var cli = await QueryJsonAsync($"--symbol={symbolArg}", "--quiet");
        var cliRoot = cli.RootElement;
        Assert.Equal(snapshotId, cliRoot.GetProperty("snapshot_id").GetString());
        Assert.Equal("fresh", cliRoot.GetProperty("freshness").GetProperty("state").GetString());
        AssertSameJson(trace.Anchor, cliRoot.GetProperty("anchor"));
        AssertSameJson(trace.Facets, cliRoot.GetProperty("facets"));
        AssertSameJson(trace.Scan, cliRoot.GetProperty("scan"));

        var expectedTerms = Terms.Expected(count);
        var terms = Classify(trace.Statements);
        output.WriteLine($"TERMS count={count} separate={separateFiles}: {terms}");
        Assert.Equal(expectedTerms, terms);
        Assert.Equal(terms.Total, trace.Statements.Count);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, true)]
    [InlineData(4001, false, false)]
    [InlineData(4001, true, true)]
    public async Task AnchorOnly(int count, bool separateFiles, bool reversed)
    {
        using (var connection = OpenDbConnection())
        {
            using var probe = new StatementTrace(connection);
            probe.Start();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1;";
            command.ExecuteScalar();
            command.ExecuteScalar();
            Assert.Equal(2, probe.Statements.Count);
            probe.Clear();
            Assert.Empty(probe.Statements);
        }

        CreateProject("Hub", Fixture(count, separateFiles, reversed));
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = SymbolIdOf(snapshotId, "M:Hub.Anchor.Go");
        var assembly = AssemblyOf(anchorId);
        const string symbolArg = "global::Hub.Anchor.Go";

        Assert.Equal((long)count, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'TestedBy';", ("@s", snapshotId)));

        var baseline = TraceRequest(snapshotId, symbolArg);
        var baselineStatements = baseline.Statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()).ToList();
        await AssertHubRequestAsync(snapshotId, symbolArg, count, separateFiles);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Unrelated", index, assembly), anchorId)).ToList(),
            assembly, kind: "TestedBy");
        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Other", index, assembly), SyntheticId("Dest", index, assembly))).ToList(),
            assembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'TestedBy';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id NOT IN (SELECT value FROM json_each(@ids));",
            ("@s", snapshotId), ("@ids", JsonSerializer.Serialize(new[] { anchorId }))));

        var withUnrelated = TraceRequest(snapshotId, symbolArg);
        var withUnrelatedStatements = withUnrelated.Statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()).ToList();
        Assert.Equal(baselineStatements, withUnrelatedStatements);
        Assert.Equal(baselineStatements.Count, withUnrelatedStatements.Count);
        Assert.Equal(Classify(withUnrelated.Statements), Terms.Expected(count));
        await AssertHubRequestAsync(snapshotId, symbolArg, count, separateFiles);
    }
}
