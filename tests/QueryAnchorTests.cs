using System.Globalization;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class QueryAnchorTests : QueryFixture
{
    private async Task<(string SnapshotId, string AnchorId)> IndexFacetsAsync()
    {
        var snapshotId = await IndexFullAsync(ProjectName, FacetSources());
        return (snapshotId, SymbolIdOf(snapshotId, "M:Q.Anchor.Go"));
    }

    [Fact]
    public async Task AnchorOnlyFacets()
    {
        var (snapshotId, anchorId) = await IndexFacetsAsync();

        var edgeKindsAtAnchor = Strings(
            "SELECT DISTINCT kind FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a ORDER BY kind;",
            ("@s", snapshotId), ("@a", anchorId));
        Assert.Contains("Calls", edgeKindsAtAnchor);
        Assert.Contains("Overrides", edgeKindsAtAnchor);
        Assert.Contains("MayDispatchTo", edgeKindsAtAnchor);
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @a AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @a AND kind = 'Reads';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges e WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls' AND source_symbol_id LIKE 'M:Q.Gen%';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Sql<long>("""
            SELECT COUNT(*) FROM document_versions dv JOIN documents doc ON doc.document_id = dv.document_id
            WHERE dv.is_generated = 1 AND doc.relative_path = 'src/Q/Gen.g.cs';
            """));

        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var baseGo = SymbolIdOf(snapshotId, "M:Q.Base.Go");
        var derivedGo = SymbolIdOf(snapshotId, "M:Q.Derived.Go");
        var viaBaseRun = SymbolIdOf(snapshotId, "M:Q.ViaBase.Run(Q.Base)");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", anchorId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", baseGo), ("@dst", anchorId)));
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", viaBaseRun), ("@dst", baseGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Overrides';",
            ("@s", snapshotId), ("@src", anchorId), ("@dst", baseGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", anchorId), ("@dst", derivedGo)));

        var expected = FacetOracle(snapshotId, anchorId, includeGenerated: false);

        using var document = await QueryJsonAsync($"--symbol={anchorId}");
        var root = document.RootElement;
        var facets = FacetsOf(root);

        Assert.Equal(snapshotId, root.GetProperty("snapshot_id").GetString());
        Assert.Equal(expected.Keys.OrderBy(static key => key).ToList(), facets.Keys.OrderBy(static key => key).ToList());
        foreach (var (key, oracle) in expected)
            AssertFacetEquals(oracle, facets[key]);

        AssertFacetEquals(new Oracle(6, 6, 7), facets[("incoming", "Calls")]);
        AssertFacetEquals(new Oracle(1, 1, 1), facets[("incoming", "Overrides")]);
        AssertFacetEquals(new Oracle(2, 2, 1), facets[("incoming", "MayDispatchTo")]);
        AssertFacetEquals(new Oracle(1, 1, 1), facets[("outgoing", "Reads")]);
        AssertFacetEquals(new Oracle(2, 1, 1), facets[("outgoing", "Overrides")]);
        AssertFacetEquals(new Oracle(1, 1, 1), facets[("outgoing", "MayDispatchTo")]);
        Assert.DoesNotContain(facets.Keys, key => key.Direction == "outgoing" && key.Relation == "Calls");

        var scan = root.GetProperty("scan");
        Assert.Equal(JsonValueKind.Null, scan.GetProperty("stop_reason").ValueKind);
        Assert.Equal(0, scan.GetProperty("pending_edges").GetInt64());

        var anchor = root.GetProperty("anchor");
        Assert.Equal(anchorId, anchor.GetProperty("symbol_id").GetString());
        Assert.Equal("global::Q.Anchor.Go", anchor.GetProperty("fqn").GetString());
        Assert.Equal("Method", anchor.GetProperty("kind").GetString());
        Assert.Equal("Q", anchor.GetProperty("project").GetString());
        Assert.Equal("src/Q/Anchor.cs", Assert.Single(anchor.GetProperty("spans").EnumerateArray()).GetProperty("document").GetString());
    }

    [Fact]
    public async Task FrameworkBridgeIncoming()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Framework.cs"] = string.Join('\n',
                "namespace Q;",
                "",
                "public class Sender { public void Send() { } }",
                "public class Request { }",
                "public class Handler { public void Handle() { } }",
                "public class Client { public void Call() { } }",
                "public class Route { }",
                "public class Endpoint { public void Run() { } }",
                "")
        });
        var sender = SymbolIdOf(snapshotId, "M:Q.Sender.Send");
        var request = SymbolIdOf(snapshotId, "T:Q.Request");
        var handler = SymbolIdOf(snapshotId, "M:Q.Handler.Handle");
        var client = SymbolIdOf(snapshotId, "M:Q.Client.Call");
        var route = SymbolIdOf(snapshotId, "T:Q.Route");
        var endpoint = SymbolIdOf(snapshotId, "M:Q.Endpoint.Run");
        var assembly = AssemblyOf(handler);
        SeedCalls(snapshotId, [(sender, request)], assembly, "Calls");
        SeedCalls(snapshotId, [(request, handler)], assembly, "Handles");
        SeedCalls(snapshotId, [(client, route)], assembly, "Calls");
        SeedCalls(snapshotId, [(route, endpoint)], assembly, "RoutesTo");

        foreach (var (source, target, kind) in new[]
                 {
                     (sender, request, "Calls"),
                     (request, handler, "Handles"),
                     (client, route, "Calls"),
                     (route, endpoint, "RoutesTo")
                 })
        {
            Assert.Equal(1L, Sql<long>(
                "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = @kind;",
                ("@s", snapshotId), ("@src", source), ("@dst", target), ("@kind", kind)));
        }

        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls';", ("@s", snapshotId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Handles';", ("@s", snapshotId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'RoutesTo';", ("@s", snapshotId)));

        foreach (var (anchorId, bridgeKind) in new[] { (handler, "Handles"), (endpoint, "RoutesTo") })
        {
            var expected = FacetOracle(snapshotId, anchorId, includeGenerated: false);
            Assert.Equal(new Oracle(1, 1, 1), expected[("incoming", "Calls")]);
            Assert.Equal(new Oracle(1, 1, 1), expected[("incoming", bridgeKind)]);
            Assert.Equal(2, expected.Count);

            using var document = await QueryJsonAsync($"--symbol={anchorId}");
            var root = document.RootElement;
            var facets = FacetsOf(root);
            Assert.Equal(expected.Keys.OrderBy(static key => key).ToList(), facets.Keys.OrderBy(static key => key).ToList());
            foreach (var (key, oracle) in expected)
                AssertFacetEquals(oracle, facets[key]);
            AssertFacetEquals(new Oracle(1, 1, 1), facets[("incoming", "Calls")]);
            AssertFacetEquals(new Oracle(1, 1, 1), facets[("incoming", bridgeKind)]);
            var scan = root.GetProperty("scan");
            Assert.Equal(JsonValueKind.Null, scan.GetProperty("stop_reason").ValueKind);
            Assert.Equal(0, scan.GetProperty("pending_edges").GetInt64());
        }
    }

    [Fact]
    public async Task MultiSeedCallsBeforeBridge()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["MultiSeed.cs"] = string.Join('\n',
                "namespace Q;",
                "",
                "public class Sender { public void Send() { } }",
                "public class Request { }",
                "public class T",
                "{",
                "    public void A_First() { }",
                "    public void B_Second() { }",
                "}",
                "")
        });
        var typeId = SymbolIdOf(snapshotId, "T:Q.T");
        var aFirst = SymbolIdOf(snapshotId, "M:Q.T.A_First");
        var bSecond = SymbolIdOf(snapshotId, "M:Q.T.B_Second");
        var request = SymbolIdOf(snapshotId, "T:Q.Request");
        var sender = SymbolIdOf(snapshotId, "M:Q.Sender.Send");
        var assembly = AssemblyOf(typeId);

        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @t AND kind = 'Declares' AND target_symbol_id IN (@a, @b);",
            ("@s", snapshotId), ("@t", typeId), ("@a", aFirst), ("@b", bSecond)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind IN ('Calls','Handles','RoutesTo','MayDispatchTo');",
            ("@s", snapshotId)));

        SeedCalls(snapshotId, [(request, aFirst), (sender, request)], assembly, "Calls");
        SeedCalls(snapshotId, [(request, bSecond)], assembly, "Handles");

        foreach (var (source, target, kind) in new[]
                 {
                     (request, aFirst, "Calls"),
                     (sender, request, "Calls"),
                     (request, bSecond, "Handles")
                 })
        {
            Assert.Equal(1L, Sql<long>(
                "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = @kind;",
                ("@s", snapshotId), ("@src", source), ("@dst", target), ("@kind", kind)));
        }
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls';", ("@s", snapshotId)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Handles';", ("@s", snapshotId)));

        var expected = FacetOracle(snapshotId, typeId, includeGenerated: false);
        Assert.Equal(new Oracle(2, 2, 2), expected[("incoming", "Calls")]);
        Assert.Equal(new Oracle(1, 1, 1), expected[("incoming", "Handles")]);
        Assert.Equal(2, expected.Count);

        using var document = await QueryJsonAsync($"--symbol={typeId}");
        var root = document.RootElement;
        var facets = FacetsOf(root);
        Assert.Equal(expected.Keys.OrderBy(static key => key).ToList(), facets.Keys.OrderBy(static key => key).ToList());
        foreach (var (key, oracle) in expected)
            AssertFacetEquals(oracle, facets[key]);
        AssertFacetEquals(new Oracle(2, 2, 2), facets[("incoming", "Calls")]);
        AssertFacetEquals(new Oracle(1, 1, 1), facets[("incoming", "Handles")]);
        var scan = root.GetProperty("scan");
        Assert.Equal(JsonValueKind.Null, scan.GetProperty("stop_reason").ValueKind);
        Assert.Equal(0, scan.GetProperty("pending_edges").GetInt64());
    }

    [Fact]
    public async Task AnchorSpans()
    {
        var part1 = string.Join('\n',
            "namespace Q;",
            "",
            "public partial class Split",
            "{",
            "    public int A;",
            "}",
            "");
        var part2 = string.Join('\n',
            "namespace Q;",
            "",
            "// part two",
            "public partial class Split",
            "{",
            "    public int B;",
            "",
            "    public int C;",
            "}",
            "");
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Part1.cs"] = part1,
            ["Part2.cs"] = part2
        });
        var anchorId = SymbolIdOf(snapshotId, "T:Q.Split");

        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM declarations WHERE symbol_id = @a;", ("@a", anchorId)));
        Assert.Equal(
            ["src/Q/Part1.cs", "src/Q/Part2.cs"],
            Strings("""
                SELECT doc.relative_path FROM declarations d
                JOIN document_versions dv ON dv.document_version_id = d.document_version_id
                JOIN documents doc ON doc.document_id = dv.document_id
                WHERE d.symbol_id = @a ORDER BY doc.relative_path;
                """, ("@a", anchorId)));

        using var document = await QueryJsonAsync($"--symbol={anchorId}");
        var anchor = document.RootElement.GetProperty("anchor");
        var spans = anchor.GetProperty("spans").EnumerateArray()
            .Select(static span => (
                span.GetProperty("document").GetString(),
                span.GetProperty("start_line").GetInt32(),
                span.GetProperty("end_line").GetInt32()))
            .ToList();
        Assert.Equal([("src/Q/Part1.cs", 3, 6), ("src/Q/Part2.cs", 3, 9)], spans);
        Assert.Equal(11, anchor.GetProperty("line_count").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("facets").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("scan").GetProperty("stop_reason").ValueKind);
    }

    [Fact]
    public async Task AnchorErrors()
    {
        var source = string.Join('\n',
            "namespace Q;",
            "public class Two",
            "{",
            "    public void Small() { }",
            "    public void Over() { }",
            "    public void Over(int x) { }",
            "}",
            "");
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string> { ["Two.cs"] = source });
        var smallId = SymbolIdOf(snapshotId, "M:Q.Two.Small");

        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id LIKE 'M:Q.Two.Over%';",
            ("@s", snapshotId)));
        var overloadIds = Strings(
            "SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id LIKE 'M:Q.Two.Over%' ORDER BY symbol_id;",
            ("@s", snapshotId));
        Assert.Equal(2, overloadIds.Count);

        async Task AssertFailure(string[] args, string message, int exitCode = 1)
        {
            var result = await QueryRawAsync(args);
            Assert.NotNull(result.Failure);
            Assert.Equal(exitCode, result.Failure!.ExitCode);
            Assert.Equal(message, result.Failure.Message);
        }

        await AssertFailure(["--file=src/Q/Two.cs"], "ERROR: --file and --line must be given together.");
        await AssertFailure(["--line=4"], "ERROR: --file and --line must be given together.");
        await AssertFailure([], "ERROR: Either --symbol or --file with --line is required.");
        await AssertFailure(["--symbol=Q.Two.Small", "--file=src/Q/Two.cs", "--line=4"],
            "ERROR: Provide either --symbol or --file with --line, not both.");
        await AssertFailure(["--file=src/Q/Two.cs", "--line=0"], "ERROR: --line must be a positive integer.");
        await AssertFailure(["--file=src/Q/Two.cs", "--line=1"],
            "ERROR: no symbol found at src/Q/Two.cs:1; query needs an anchor symbol.");
        await AssertFailure(["--file=src/Q/Two.cs", "--line=99"],
            "ERROR: no symbol found at src/Q/Two.cs:99; query needs an anchor symbol.");
        await AssertFailure(["--file=src/Q/Missing.cs", "--line=1"],
            $"ERROR: Document 'src/Q/Missing.cs' not found in snapshot '{snapshotId}'.");
        await AssertFailure(["--symbol=Q.Two.Missing"],
            $"ERROR: Symbol 'Q.Two.Missing' not found in snapshot '{snapshotId}'. {HandlerBootstrap.AcceptedSymbolFormsText}");
        await AssertFailure(["--symbol=Q.Two.Over"],
            $"ERROR: Symbol 'Q.Two.Over' matches 2 symbols in snapshot '{snapshotId}'. Pass one of these ids: {string.Join(", ", overloadIds)}.");

        using var byLine = await QueryJsonAsync("--file=src/Q/Two.cs", "--line=4");
        var anchor = byLine.RootElement.GetProperty("anchor");
        Assert.Equal(smallId, anchor.GetProperty("symbol_id").GetString());
        var span = Assert.Single(anchor.GetProperty("spans").EnumerateArray());
        Assert.Equal((4, 4), (span.GetProperty("start_line").GetInt32(), span.GetProperty("end_line").GetInt32()));
        Assert.Equal(1, anchor.GetProperty("line_count").GetInt32());
    }

    [Fact]
    public async Task Generated()
    {
        var (snapshotId, anchorId) = await IndexFacetsAsync();
        var generatedCaller = SymbolIdOf(snapshotId, "M:Q.GenCaller.Fire(Q.Anchor)");

        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM declarations WHERE symbol_id = @id AND is_generated = 1;", ("@id", generatedCaller)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @id AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@id", generatedCaller), ("@a", anchorId)));

        var hidden = FacetOracle(snapshotId, anchorId, includeGenerated: false);
        var shown = FacetOracle(snapshotId, anchorId, includeGenerated: true);

        using (var off = await QueryJsonAsync($"--symbol={anchorId}"))
        {
            var facets = FacetsOf(off.RootElement);
            AssertFacetEquals(hidden[("incoming", "Calls")], facets[("incoming", "Calls")]);
            AssertFacetEquals(new Oracle(6, 6, 7), facets[("incoming", "Calls")]);
        }

        using (var on = await QueryJsonAsync($"--symbol={anchorId}", "--include-generated"))
        {
            var facets = FacetsOf(on.RootElement);
            AssertFacetEquals(shown[("incoming", "Calls")], facets[("incoming", "Calls")]);
            AssertFacetEquals(new Oracle(7, 7, 8), facets[("incoming", "Calls")]);
        }
    }

    [Fact]
    public async Task EdgeCap()
    {
        var methods = string.Join('\n', Enumerable.Range(0, 5).Select(index => $"    public void M{index}() {{ }}"));
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = $"namespace Q;\npublic class Hub\n{{\n{methods}\n}}\n"
        });
        var typeId = SymbolIdOf(snapshotId, "T:Q.Hub");
        var methodIds = Enumerable.Range(0, 5).Select(index => SymbolIdOf(snapshotId, $"M:Q.Hub.M{index}")).ToList();
        var assembly = AssemblyOf(typeId);
        var seedIds = Strings(
            "SELECT target_symbol_id FROM edges WHERE snapshot_id = @s AND source_symbol_id = @t AND kind = 'Declares' ORDER BY target_symbol_id;",
            ("@s", snapshotId), ("@t", typeId));
        Assert.Equal(methodIds.Count, methodIds.Intersect(seedIds).Count());
        var seedCount = 1 + seedIds.Count;
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND (target_symbol_id = @t OR target_symbol_id IN (SELECT target_symbol_id FROM edges WHERE snapshot_id = @s AND source_symbol_id = @t AND kind = 'Declares')) AND kind NOT IN ('Declares','Contains','TestedBy');",
            ("@s", snapshotId), ("@t", typeId)));

        var calls = new List<(string Source, string Target)>();
        for (var caller = 0; caller < 4000; caller++)
            foreach (var method in methodIds)
                calls.Add((SyntheticId("Callers", caller, assembly), method));
        SeedCalls(snapshotId, calls, assembly);

        var incidentSql = """
            SELECT COUNT(*) FROM edges
            WHERE snapshot_id = @s AND kind NOT IN ('Declares','Contains','TestedBy')
              AND target_symbol_id IN (SELECT value FROM json_each(@ids));
            """;
        var idsJson = JsonSerializer.Serialize(seedIds.Append(typeId));
        Assert.Equal(20_000L, Sql<long>(incidentSql, ("@s", snapshotId), ("@ids", idsJson)));
        Assert.Equal(4000L, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id IN (SELECT value FROM json_each(@ids));",
            ("@s", snapshotId), ("@ids", idsJson)));

        using (var exact = await QueryJsonAsync($"--symbol={typeId}"))
        {
            var root = exact.RootElement;
            var calls20k = FacetsOf(root)[("incoming", "Calls")];
            AssertFacetEquals(new Oracle(4000, 20_000, 20_000), calls20k);
            var scan = root.GetProperty("scan");
            Assert.Equal(JsonValueKind.Null, scan.GetProperty("stop_reason").ValueKind);
            Assert.Equal(20_000, scan.GetProperty("examined_edges").GetInt64());
            Assert.Equal(0, scan.GetProperty("pending_edges").GetInt64());
            Assert.Equal(4000 + (2 * seedCount), scan.GetProperty("nodes").GetInt32());
        }

        SeedCalls(snapshotId, [(SyntheticId("Extra", 0, assembly), methodIds[0])], assembly);
        var incident = Sql<long>(incidentSql, ("@s", snapshotId), ("@ids", idsJson));
        Assert.Equal(20_001L, incident);

        using var capped = await QueryJsonAsync($"--symbol={typeId}");
        var cappedScan = capped.RootElement.GetProperty("scan");
        Assert.Equal("edge_cap", cappedScan.GetProperty("stop_reason").GetString());
        Assert.Equal(1, cappedScan.GetProperty("pending_edges").GetInt64());
        Assert.Equal(20_000, cappedScan.GetProperty("examined_edges").GetInt64());
        var cappedCalls = FacetsOf(capped.RootElement)[("incoming", "Calls")];
        Assert.Equal(4001, cappedCalls.GetProperty("symbols").GetInt32());
        Assert.Equal(20_000, cappedCalls.GetProperty("relationships").GetInt32());
        Assert.Equal(19_999, cappedCalls.GetProperty("sites").GetInt32());
        foreach (var facet in capped.RootElement.GetProperty("facets").EnumerateArray()
                     .Where(static facet => facet.GetProperty("direction").GetString() == "incoming"))
        {
            Assert.False(facet.GetProperty("exact").GetBoolean());
            Assert.False(facet.GetProperty("sites_exact").GetBoolean());
        }

    }

    [Fact]
    public async Task SeedsExceedNodeCap()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Big.cs"] = "namespace Q;\npublic class Big\n{\n}\n"
        });
        var typeId = SymbolIdOf(snapshotId, "T:Q.Big");
        var assembly = AssemblyOf(typeId);
        var members = Enumerable.Range(0, 10_005)
            .Select(index => SyntheticId("Members", index, assembly))
            .ToList();
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Declares';",
            ("@s", snapshotId)));
        SeedCalls(snapshotId, members.Select(member => (typeId, member)).ToList(), assembly, "Declares");
        Assert.Equal(10_005L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @t AND kind = 'Declares';",
            ("@s", snapshotId), ("@t", typeId)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls';",
            ("@s", snapshotId)));

        using var document = await QueryJsonAsync($"--symbol={typeId}");
        var root = document.RootElement;
        var scan = root.GetProperty("scan");
        Assert.Equal("node_cap", scan.GetProperty("stop_reason").GetString());
        Assert.Equal(0, scan.GetProperty("examined_edges").GetInt64());
        Assert.Equal(0, scan.GetProperty("pending_edges").GetInt64());
        Assert.Equal(20_012, scan.GetProperty("nodes").GetInt32());
    }

    [Fact]
    public async Task NodeCap()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Q;\npublic class Anchor\n{\n    public void Go() { }\n}\n"
        });
        var anchorId = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var assembly = AssemblyOf(anchorId);
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind NOT IN ('Declares','Contains','TestedBy');",
            ("@s", snapshotId), ("@a", anchorId)));

        SeedCalls(snapshotId,
            Enumerable.Range(0, 9_999).Select(index => (SyntheticId("Callers", index, assembly), anchorId)).ToList(),
            assembly);
        Assert.Equal(9_999L, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));

        using (var control = await QueryJsonAsync($"--symbol={anchorId}"))
        {
            var root = control.RootElement;
            AssertFacetEquals(new Oracle(9_999, 9_999, 9_999), FacetsOf(root)[("incoming", "Calls")]);
            var scan = root.GetProperty("scan");
            Assert.Equal(JsonValueKind.Null, scan.GetProperty("stop_reason").ValueKind);
            Assert.Equal(10_001, scan.GetProperty("nodes").GetInt32());
        }

        SeedCalls(snapshotId,
            [(SyntheticId("Callers", 9_999, assembly), anchorId), (SyntheticId("Callers", 10_000, assembly), anchorId)],
            assembly);
        Assert.Equal(10_001L, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));

        using var capped = await QueryJsonAsync($"--symbol={anchorId}");
        var cappedRoot = capped.RootElement;
        var cappedScan = cappedRoot.GetProperty("scan");
        Assert.Equal("node_cap", cappedScan.GetProperty("stop_reason").GetString());
        Assert.Equal(10_001, cappedScan.GetProperty("pending_edges").GetInt64());
        Assert.Equal(10_001, cappedScan.GetProperty("nodes").GetInt32());
        var facet = FacetsOf(cappedRoot)[("incoming", "Calls")];
        Assert.False(facet.GetProperty("exact").GetBoolean());
        Assert.False(facet.GetProperty("sites_exact").GetBoolean());
        Assert.Equal(9_999, facet.GetProperty("symbols").GetInt32());
    }

    [Fact]
    public async Task StaleTree()
    {
        var (snapshotId, anchorId) = await IndexFacetsAsync();

        using (var fresh = await QueryJsonAsync($"--symbol={anchorId}"))
            Assert.Equal("fresh", fresh.RootElement.GetProperty("freshness").GetProperty("state").GetString());

        WriteFile(ProjectName, "CallerB.cs", FacetSources()["CallerB.cs"] + "\n// edited\n");
        Touch(Path.Combine(TestDir, "src", ProjectName, "CallerB.cs"));

        using (var stale = await QueryJsonAsync($"--symbol={anchorId}"))
        {
            Assert.Equal(snapshotId, stale.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal("stale", stale.RootElement.GetProperty("freshness").GetProperty("state").GetString());
        }

        var refused = await QueryRawAsync($"--symbol={anchorId}", "--require-fresh");
        Assert.NotNull(refused.Failure);
        Assert.Equal(2, refused.Failure!.ExitCode);
        Assert.Contains("is not fresh (state=stale", refused.Failure.Message, StringComparison.Ordinal);
    }

    private static void AlignSeededSymbolIds(string path)
    {
        using var connection = TestDatabase.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = OFF;
            CREATE TEMP TABLE id_map AS SELECT symbol_id AS old_id, doc_comment_id || '|' || assembly_identity AS new_id FROM symbols;
            UPDATE snapshot_symbols SET symbol_id = (SELECT new_id FROM id_map WHERE old_id = snapshot_symbols.symbol_id);
            UPDATE declarations SET symbol_id = (SELECT new_id FROM id_map WHERE old_id = declarations.symbol_id);
            UPDATE edges SET source_symbol_id = (SELECT new_id FROM id_map WHERE old_id = edges.source_symbol_id),
                             target_symbol_id = (SELECT new_id FROM id_map WHERE old_id = edges.target_symbol_id);
            UPDATE annotations SET symbol_id = (SELECT new_id FROM id_map WHERE old_id = annotations.symbol_id);
            UPDATE declarations SET full_start = 0, full_end = 5;
            UPDATE symbols SET symbol_id = doc_comment_id || '|' || assembly_identity;
            """;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Pre3bSnapshot()
    {
        var seeded = Path.Combine(TestDir, "index.db");
        Storage60PlanTests.CreateSeededDatabase(seeded, 60);
        AlignSeededSymbolIds(seeded);
        var before = Path.Combine(TestDir, "before.db");
        File.Copy(seeded, before);

        Assert.Equal(60L, Sql<long>("SELECT MAX(version) FROM schema_metadata;"));
        new MigrationRunner(seeded).RunMigrations();
        new MigrationRunner(before).RunMigrations();
        Assert.Equal(5L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = 's10' AND target_symbol_id = 'T:C1|asm';"));
        Assert.Equal(0L, Sql<long>("SELECT COUNT(*) FROM edge_sites;"));

        using var document = await QueryJsonAsync("--symbol=global::C1", "--snapshot=s10");
        var root = document.RootElement;
        var facets = FacetsOf(root);

        Assert.Equal("s10", root.GetProperty("snapshot_id").GetString());
        var span = Assert.Single(root.GetProperty("anchor").GetProperty("spans").EnumerateArray());
        Assert.Equal(("src/doc-2.cs", 1, 1),
            (span.GetProperty("document").GetString(), span.GetProperty("start_line").GetInt32(), span.GetProperty("end_line").GetInt32()));
        Assert.Equal(
            [("incoming", "Calls"), ("incoming", "Inherits"), ("incoming", "Reads")],
            facets.Keys.OrderBy(static key => key).ToList());
        foreach (var (key, symbols) in new[] { (("incoming", "Calls"), 1), (("incoming", "Inherits"), 2), (("incoming", "Reads"), 2) })
        {
            var facet = facets[key];
            Assert.Equal(symbols, facet.GetProperty("symbols").GetInt32());
            Assert.Equal(symbols, facet.GetProperty("relationships").GetInt32());
            Assert.Equal(0, facet.GetProperty("sites").GetInt32());
            Assert.True(facet.GetProperty("exact").GetBoolean());
            Assert.False(facet.GetProperty("sites_exact").GetBoolean());
        }

        Assert.Equal(62L, Sql<long>("SELECT MAX(version) FROM schema_metadata;"));
        SnapshotAssertions.CompareSnapshotsAreEquivalent(before, "s10", seeded, "s10");
    }
}
