using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lurp.Handlers;
using Lurp.Storage;
using Xunit.Abstractions;

namespace Lurp.Tests;

public sealed class QueryStatementTests(ITestOutputHelper output) : QueryFixture
{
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
        int BindingReads, int Unknown, int Total)
    {
        internal static Terms Expected(int callers)
        {
            var pages = Math.Max(1, (callers + 255) / 256) + 2;
            var later = callers > 256 ? 1 : 0;
            var sites = Math.Max(1, (callers + 1999) / 2000);
            return new Terms(0, 2, 3, 1, 1, 1, 1, 1, pages, later, 2, 1, 2, sites, 4, 1, 0,
                0 + 2 + 3 + 1 + 1 + 1 + 1 + 1 + pages + later + 2 + 1 + 2 + sites + 4 + 1);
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
        var bindingReads = 0;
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
            if (sql.Contains("SELECT d.relative_path, dv.document_version_id, length(dv.content)", StringComparison.Ordinal))
            {
                spanReads++;
                continue;
            }
            if (sql.Contains("FROM binding_incompleteness WHERE snapshot_id =", StringComparison.Ordinal))
            {
                bindingReads++;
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
            outgoingPages, siteReads, freshnessReads, bindingReads, unknown, statements.Count);
    }

    private sealed record Trace(List<string> Statements, JsonElement Anchor, JsonElement Facets, JsonElement Scan, string AnchorId);

    private Trace TraceRequest(string snapshotId, string symbolArg)
    {
        using var store = new SqliteIndexStore(DbPath);
        store.OpenReadOnly();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();

        var sink = new CapturingOutputSink();
        QueryHandler.Run(Args($"--symbol={symbolArg}", "--quiet"), store, sink);
        Assert.Null(sink.Failure);

        using var document = JsonDocument.Parse(sink.Stdout);
        var root = document.RootElement;
        Assert.Equal(snapshotId, root.GetProperty("snapshot_id").GetString());
        Assert.Equal("fresh", root.GetProperty("freshness").GetProperty("state").GetString());
        var anchor = root.GetProperty("anchor").Clone();
        return new Trace([.. trace.Statements], anchor, root.GetProperty("facets").Clone(),
            root.GetProperty("scan").Clone(), anchor.GetProperty("symbol_id").GetString()!);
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

    [Fact]
    public async Task AnchorOnlyWithMarkers()
    {
        CreateProject("Q", QueryCountTests.DiSources(), frameworkReferences: ["Microsoft.AspNetCore.App"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = SymbolIdOf(snapshotId, $"M:C.Setup.Options({QueryCountTests.Collection})");
        const string symbolArg = "global::C.Setup.Options";
        var assembly = AssemblyOf(anchorId);

        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @a AND target_symbol_id = @a AND kind = 'Registers';",
            ("@s", snapshotId), ("@a", anchorId)));
        using (var connection = OpenDbConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                WHERE e.snapshot_id = @s AND e.source_symbol_id = @a AND e.target_symbol_id = @a
                  AND e.kind = 'Registers' AND es.provenance = 'runtime_unknown';
                """;
            command.Parameters.AddWithValue("@s", snapshotId);
            command.Parameters.AddWithValue("@a", anchorId);
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        }

        var baseline = TraceRequest(snapshotId, symbolArg);
        Assert.Equal(anchorId, baseline.AnchorId);
        Assert.Equal("Method", baseline.Anchor.GetProperty("kind").GetString());
        var baselineTerms = Classify(baseline.Statements);
        var expected = new Terms(0, 2, 3, 1, 2, 1, 1, 1, 3, 0, 2, 2, 3, 2, 4, 1, 0, 28);
        output.WriteLine($"TERMS markers: {baselineTerms}");
        Assert.Equal(expected, baselineTerms);
        Assert.Equal(expected.Total, baseline.Statements.Count);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("UnrelatedMarker", index, assembly), SyntheticId("UnrelatedMarker", index, assembly))).ToList(),
            assembly, kind: "Registers");
        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Other", index, assembly), SyntheticId("Dest", index, assembly))).ToList(),
            assembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Registers' AND source_symbol_id LIKE '%UnrelatedMarker.S%';",
            ("@s", snapshotId)));
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND source_symbol_id LIKE '%Other.S%';",
            ("@s", snapshotId)));

        var withUnrelated = TraceRequest(snapshotId, symbolArg);
        var baselineStatements = baseline.Statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()).ToList();
        var withUnrelatedStatements = withUnrelated.Statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()).ToList();
        Assert.Equal(baselineStatements, withUnrelatedStatements);
        Assert.Equal(baselineTerms, Classify(withUnrelated.Statements));
        Assert.Equal(anchorId, withUnrelated.AnchorId);
        using var document = await QueryJsonAsync($"--symbol={symbolArg}");
        Assert.Equal(1, document.RootElement.GetProperty("unresolved").GetProperty("relationships").GetInt32());
        Assert.Equal(1, document.RootElement.GetProperty("unresolved").GetProperty("sites").GetInt32());
    }

    private (List<string> Statements, JsonElement Root) TraceSelection(string snapshotId, params string[] args)
    {
        using var store = new SqliteIndexStore(DbPath);
        store.OpenReadOnly();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        var sink = new CapturingOutputSink();
        QueryHandler.Run(Args([.. args, "--quiet"]), store, sink);
        Assert.Null(sink.Failure);
        using var document = JsonDocument.Parse(sink.Stdout);
        var root = document.RootElement;
        Assert.Equal(snapshotId, root.GetProperty("snapshot_id").GetString());
        return ([.. trace.Statements], root.Clone());
    }

    private static List<string> NormalizeStatements(IEnumerable<string> statements) =>
        statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()).ToList();

    [Fact]
    public async Task Selection()
    {
        CreateProject("Hub", new Dictionary<string, string>
        {
            ["Sel.cs"] = string.Join('\n',
                "namespace Sel;",
                "public static class Anchor { public static void Go() => Callee.Run(); }",
                "public static class Callee { public static void Run() { } }",
                "public static class Caller { public static void Run() => Anchor.Go(); }",
                "")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchor = SymbolIdOf(snapshotId, "M:Sel.Anchor.Go");
        var callee = SymbolIdOf(snapshotId, "M:Sel.Callee.Run");
        var caller = SymbolIdOf(snapshotId, "M:Sel.Caller.Run");
        var assembly = AssemblyOf(anchor);
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", caller), ("@dst", anchor)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", anchor), ("@dst", callee)));

        var incoming = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct");
        var incomingSql = NormalizeStatements(incoming.Statements);
        var incomingRows = incoming.Root.GetProperty("rows").EnumerateArray().ToList();
        var onlyIncoming = Assert.Single(incomingRows);
        Assert.Equal("direct", onlyIncoming.GetProperty("dispatch_route").GetString());
        Assert.Equal(caller, onlyIncoming.GetProperty("symbol").GetProperty("symbol_id").GetString());
        Assert.Equal(0, Classify(incoming.Statements).Unknown);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Reads", index, assembly), anchor)).ToList(),
            assembly, kind: "Reads");
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Reads';",
            ("@s", snapshotId), ("@a", anchor)));
        var withReads = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct");
        Assert.Equal(incomingSql, NormalizeStatements(withReads.Statements));
        Assert.Equal(1, withReads.Root.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(0, withReads.Root.GetProperty("counts").GetProperty("relationships").GetProperty("excluded").GetInt32());

        var outgoing = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=outgoing", "--relations=Calls");
        var outgoingSql = NormalizeStatements(outgoing.Statements);
        var onlyOutgoing = Assert.Single(outgoing.Root.GetProperty("rows").EnumerateArray());
        Assert.Equal(callee, onlyOutgoing.GetProperty("symbol").GetProperty("symbol_id").GetString());
        Assert.Equal(JsonValueKind.Null, outgoing.Root.GetProperty("scan").GetProperty("stop_reason").ValueKind);
        Assert.Equal(0, Classify(outgoing.Statements).Unknown);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (callee, SyntheticId("Other", index, assembly))).ToList(),
            assembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @c AND kind = 'Calls';",
            ("@s", snapshotId), ("@c", callee)));
        var withCalleeCalls = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=outgoing", "--relations=Calls");
        Assert.Equal(outgoingSql, NormalizeStatements(withCalleeCalls.Statements));
        var onlyOutgoingAgain = Assert.Single(withCalleeCalls.Root.GetProperty("rows").EnumerateArray());
        Assert.Equal(callee, onlyOutgoingAgain.GetProperty("symbol").GetProperty("symbol_id").GetString());
        Assert.Equal(JsonValueKind.Null, withCalleeCalls.Root.GetProperty("scan").GetProperty("stop_reason").ValueKind);
        Assert.Equal(1, withCalleeCalls.Root.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32());

        var direct = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=outgoing",
            "--relations=Calls", "--dispatch=direct");
        var polyTerms = Classify(outgoing.Statements);
        var directTerms = Classify(direct.Statements);
        Assert.Equal(polyTerms.OutgoingPreCounts - 1, directTerms.OutgoingPreCounts);
        Assert.Equal(polyTerms.OutgoingPages - 1, directTerms.OutgoingPages);
        Assert.Equal(0, directTerms.Unknown);

        foreach (var filter in new[]
                 {
                     "--projects=Hub",
                     "--exclude-tests",
                     "--name-contains=Run"
                 })
        {
            var filtered = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=incoming",
                "--relations=Calls", "--dispatch=direct", filter);
            Assert.Equal(incomingSql, NormalizeStatements(filtered.Statements));
            Assert.Equal(1, filtered.Root.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32());
        }

        var both = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=both",
            "--relations=Calls", "--dispatch=direct", "--limit=1");
        var bothCounts = both.Root.GetProperty("counts");
        Assert.Equal(2, bothCounts.GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(1, bothCounts.GetProperty("relationships").GetProperty("shown").GetInt32());
        Assert.Equal(1, bothCounts.GetProperty("relationships").GetProperty("remaining").GetInt32());
        Assert.Equal("limit", both.Root.GetProperty("page").GetProperty("page_end").GetString());
        Assert.Equal(0, Classify(both.Statements).Unknown);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("DirectAdded", index, assembly), anchor)).ToList(),
            assembly);
        Assert.Equal(4002L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));
        var hub = TraceSelection(snapshotId, $"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--limit=50");
        var hubCounts = hub.Root.GetProperty("counts");
        var hubRows = hub.Root.GetProperty("rows").GetArrayLength();
        Assert.Equal(4002, hubCounts.GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.InRange(hubRows, 1, 49);
        Assert.Equal(hubRows, hubCounts.GetProperty("relationships").GetProperty("shown").GetInt32());
        Assert.Equal(4002 - hubRows, hubCounts.GetProperty("relationships").GetProperty("remaining").GetInt32());
        Assert.Equal("size", hub.Root.GetProperty("page").GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.String, hub.Root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(0, Classify(hub.Statements).Unknown);
    }

    [Fact]
    public async Task EdgeCapAtDepthZeroSkipsOutgoingRead()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Types.cs"] = string.Join('\n',
                "namespace P;",
                "public class Base",
                "{",
                "    public virtual void M() { }",
                "    public void Run() { M(); }",
                "}",
                "public class Derived : Base",
                "{",
                "    public override void M() { base.M(); }",
                "}",
                "")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var baseType = SymbolIdOf(snapshotId, "T:P.Base");
        var run = SymbolIdOf(snapshotId, "M:P.Base.Run");
        var assembly = AssemblyOf(baseType);
        static bool ReadsOutgoingCalls(string sql) =>
            sql.Contains("FROM edges", StringComparison.Ordinal) &&
            sql.Contains("ORDER BY source_symbol_id, target_symbol_id, kind", StringComparison.Ordinal) &&
            sql.Contains("\"Calls\"", StringComparison.Ordinal) &&
            !sql.Contains("\"Registers\"", StringComparison.Ordinal);

        var before = TraceSelection(snapshotId, $"--symbol={baseType}", "--direction=outgoing", "--relations=Calls");
        Assert.Equal(0, Classify(before.Statements).Unknown);
        Assert.Equal(2, before.Root.GetProperty("scan").GetProperty("examined_edges").GetInt64());
        Assert.Contains(before.Statements, ReadsOutgoingCalls);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 25_000)
                .Select(index => (run, SyntheticId("Targets", index, assembly)))
                .ToList(),
            assembly);

        var capped = TraceSelection(snapshotId, $"--symbol={baseType}", "--direction=outgoing", "--relations=Calls");
        var scan = capped.Root.GetProperty("scan");
        Assert.Equal("edge_cap", scan.GetProperty("stop_reason").GetString());
        Assert.Equal(0, scan.GetProperty("examined_edges").GetInt64());
        Assert.Equal(25_002, scan.GetProperty("pending_edges").GetInt64());
        Assert.Equal(0, capped.Root.GetProperty("rows").GetArrayLength());
        Assert.DoesNotContain(capped.Statements, ReadsOutgoingCalls);
        Assert.Equal(0, Classify(capped.Statements).Unknown);
    }

    [Fact]
    public async Task Grouping()
    {
        CreateProject("Hub", Fixture(5, false, false));
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = SymbolIdOf(snapshotId, "M:Hub.Anchor.Go");
        Assert.Equal(5L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));

        var ungrouped = TraceSelection(snapshotId, $"--symbol={anchorId}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct");
        var grouped = TraceSelection(snapshotId, $"--symbol={anchorId}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--group-by=project,relation");
        Assert.Equal(NormalizeStatements(ungrouped.Statements), NormalizeStatements(grouped.Statements));
        Assert.Equal(ungrouped.Statements.Count, grouped.Statements.Count);
        Assert.Equal(0, Classify(grouped.Statements).Unknown);
        Assert.Equal(JsonValueKind.Null, grouped.Root.GetProperty("rows").ValueKind);
        var group = Assert.Single(grouped.Root.GetProperty("groups").EnumerateArray());
        Assert.Equal("Hub", group.GetProperty("project").GetString());
        Assert.Equal("Calls", group.GetProperty("relation").GetString());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("dispatch_route").ValueKind);
        Assert.Equal(5, group.GetProperty("symbols").GetInt32());
        Assert.Equal(5, group.GetProperty("relationships").GetInt32());
        Assert.Equal(5, group.GetProperty("sites").GetInt32());
        Assert.True(group.GetProperty("exact").GetBoolean());
        Assert.True(group.GetProperty("sites_exact").GetBoolean());
        Assert.Equal(0, group.GetProperty("rows").GetArrayLength());
        var counts = grouped.Root.GetProperty("counts");
        Assert.Equal(5, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(5, counts.GetProperty("relationships").GetProperty("shown").GetInt32());
        Assert.Equal(0, counts.GetProperty("relationships").GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task PageWalk()
    {
        CreateProject("Hub", Fixture(5, false, false));
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = SymbolIdOf(snapshotId, "M:Hub.Anchor.Go");
        var assembly = AssemblyOf(anchorId);
        Assert.Equal(5L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));

        var expected = new Terms(0, 2, 3, 1, 2, 1, 1, 1, 3, 0, 2, 0, 2, 1, 4, 1, 0, 24);
        var cursor = (string?)null;
        var baseline = new List<List<string>>();
        var pageRows = new List<int>();
        for (var page = 0; page < 3; page++)
        {
            var args = new List<string>
            {
                $"--symbol={anchorId}", "--direction=incoming", "--relations=Calls",
                "--dispatch=direct", "--limit=2"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var traced = TraceSelection(snapshotId, [.. args]);
            var terms = Classify(traced.Statements);
            Assert.Equal(expected, terms);
            Assert.Equal(expected.Total, traced.Statements.Count);
            var root = traced.Root;
            var rows = root.GetProperty("rows");
            pageRows.Add(rows.GetArrayLength());
            var counts = root.GetProperty("counts");
            Assert.Equal(5, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(rows.GetArrayLength(), counts.GetProperty("relationships").GetProperty("shown").GetInt32());
            Assert.Equal(5 - ((page + 1) * 2 < 5 ? (page + 1) * 2 : 5),
                counts.GetProperty("relationships").GetProperty("remaining").GetInt32());
            cursor = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("page").GetProperty("next_cursor").GetString();
            Assert.Equal(page < 2, cursor != null);
            baseline.Add(NormalizeStatements(traced.Statements));
        }

        Assert.Equal([2, 2, 1], pageRows);
        Assert.Null(cursor);

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Unrelated", index, assembly), anchorId)).ToList(),
            assembly, kind: "Reads");
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Reads';",
            ("@s", snapshotId), ("@a", anchorId)));

        cursor = null;
        for (var page = 0; page < 3; page++)
        {
            var args = new List<string>
            {
                $"--symbol={anchorId}", "--direction=incoming", "--relations=Calls",
                "--dispatch=direct", "--limit=2"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var traced = TraceSelection(snapshotId, [.. args]);
            Assert.Equal(baseline[page], NormalizeStatements(traced.Statements));
            Assert.Equal(expected, Classify(traced.Statements));
            Assert.Equal(pageRows[page], traced.Root.GetProperty("rows").GetArrayLength());
            cursor = traced.Root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : traced.Root.GetProperty("page").GetProperty("next_cursor").GetString();
        }
    }


    [Theory]
    [InlineData(1, "signature")]
    [InlineData(10, "signature")]
    [InlineData(1, "site_line")]
    [InlineData(10, "site_line")]
    [InlineData(1, "member_body")]
    [InlineData(10, "member_body")]
    public async Task Evidence(int count, string evidence)
    {
        CreateProject("Hub", Fixture(count, false, false));
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = SymbolIdOf(snapshotId, "M:Hub.Anchor.Go");
        Assert.Equal((long)count, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));

        var traced = TraceSelection(snapshotId, $"--symbol={anchorId}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", $"--evidence={evidence}", "--limit=50");
        var terms = Classify(traced.Statements);
        var expected = evidence == "member_body"
            ? new Terms(0, 2, 3, 1, 2, 3, 2, 1, 3, 0, 2, 0, 2, 1, 4, 1, 0, 27)
            : new Terms(0, 2, 3, 1, 2, 2, 2, 1, 3, 0, 2, 0, 2, 1, 4, 1, 0, 26);
        output.WriteLine($"TERMS evidence={evidence} count={count}: {terms}");
        Assert.Equal(expected, terms);
        Assert.Equal(expected.Total, traced.Statements.Count);
        if (evidence == "site_line")
        {
            Assert.Single(traced.Statements, static sql =>
                sql.Contains("SELECT d.relative_path, dv.document_version_id, length(dv.content)", StringComparison.Ordinal));
        }
        Assert.Equal(count, traced.Root.GetProperty("rows").GetArrayLength());
        var sourceItems = traced.Root.GetProperty("sources").EnumerateArray().ToList();
        var expectedSources = evidence == "member_body" ? count * 2 : count;
        Assert.Equal(expectedSources, sourceItems.Count);
        Assert.Equal(Enumerable.Range(1, expectedSources).Select(index => $"s{index}"),
            sourceItems.Select(item => item.GetProperty("id").GetString()));
        var sourceIds = sourceItems.Select(item => item.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.All(traced.Root.GetProperty("rows").EnumerateArray(), row =>
        {
            Assert.All(row.GetProperty("evidence").EnumerateArray(), entry =>
                Assert.All(entry.GetProperty("source_ids").EnumerateArray(), id =>
                    Assert.Contains(id.GetString()!, sourceIds)));
        });
        Assert.Equal("s1", traced.Root.GetProperty("rows")[0].GetProperty("evidence")[0].GetProperty("source_ids")[0].GetString());
    }

}
