using System.Globalization;
using System.Text.Json;

namespace Lurp.Tests;

public sealed class QueryGroupTests : QueryFixture
{
    private const string FingerprintMismatch =
        "ERROR: Cursor does not match the current query filters or order; request a fresh page instead of resuming with a different query.";

    private sealed record GroupRow(string Direction, string? Project, string? Relation, string? DispatchRoute, int Symbols, int Relationships, int Sites, bool Exact, bool SitesExact);

    private static GroupRow GroupOf(JsonElement group) => new(
        group.GetProperty("direction").GetString()!,
        group.GetProperty("project").ValueKind == JsonValueKind.Null ? null : group.GetProperty("project").GetString(),
        group.GetProperty("relation").ValueKind == JsonValueKind.Null ? null : group.GetProperty("relation").GetString(),
        group.GetProperty("dispatch_route").ValueKind == JsonValueKind.Null ? null : group.GetProperty("dispatch_route").GetString(),
        group.GetProperty("symbols").GetInt32(),
        group.GetProperty("relationships").GetInt32(),
        group.GetProperty("sites").GetInt32(),
        group.GetProperty("exact").GetBoolean(),
        group.GetProperty("sites_exact").GetBoolean());

    private async Task<JsonElement> FetchAsync(params string[] extra)
    {
        var raw = await QueryRawAsync(extra);
        Assert.True(raw.Failure is null, raw.Failure?.Message ?? "request failed");
        using var document = JsonDocument.Parse(raw.Stdout);
        return document.RootElement.Clone();
    }

    private async Task AssertFailureAsync(string[] args, string message)
    {
        var result = await QueryRawAsync(args);
        Assert.True(result.Failure is not null, "expected a failure");
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal(message, result.Failure.Message);
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private async Task<(string SnapshotId, string AnchorId)> IndexHubAsync()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Anchor.cs"] = string.Join('\n',
                "namespace Core;",
                "public interface IGo { void Go(); }",
                "public class Anchor : IGo { public void Go() { } }",
                "")
        });
        CreateProject("App", new Dictionary<string, string>
        {
            ["Callers.cs"] = string.Join('\n',
                "namespace App;",
                "public class Callers",
                "{",
                "    public void A1(global::Core.Anchor a) => a.Go();",
                "    public void A2(global::Core.Anchor a) => a.Go();",
                "    public void AContract(global::Core.IGo g) => g.Go();",
                "}",
                "")
        }, projectReferences: ["Core"]);
        CreateProject("Tools", new Dictionary<string, string>
        {
            ["Callers.cs"] = string.Join('\n',
                "namespace Tools;",
                "public class Callers",
                "{",
                "    public void T1(global::Core.Anchor a) => a.Go();",
                "    public void TContract1(global::Core.IGo g) => g.Go();",
                "    public void TContract2(global::Core.IGo g) => g.Go();",
                "}",
                "")
        }, projectReferences: ["Core"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchor = SymbolIdOf(snapshotId, "M:Core.Anchor.Go");
        return (snapshotId, anchor);
    }

    private List<GroupRow> HubOracle(string snapshotId, string anchorId, string igoId)
    {
        var rows = new List<GroupRow>();
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH raw AS (
                SELECT e.edge_id, e.provenance, e.source_symbol_id AS far,
                       substr(e.source_symbol_id, instr(e.source_symbol_id, '|') + 1) AS assembly,
                       CASE WHEN e.target_symbol_id = @a THEN 'direct' ELSE 'via_contract' END AS route
                FROM edges e
                WHERE e.snapshot_id = @s AND e.kind = 'Calls'
                  AND e.target_symbol_id IN (@a, @i)
                  AND e.source_symbol_id NOT IN (@a, @i)
            ),
            rel AS (
                SELECT edge_id, provenance, far, route,
                       CASE WHEN instr(assembly, ',') > 0
                            THEN substr(assembly, 1, instr(assembly, ',') - 1)
                            ELSE assembly END AS project
                FROM raw
            ),
            groups AS (
                SELECT project, route, COUNT(DISTINCT far) AS symbols, COUNT(DISTINCT edge_id) AS relationships
                FROM rel GROUP BY project, route
            )
            SELECT g.project, g.route, g.symbols, g.relationships,
                   (SELECT COUNT(*) FROM (
                       SELECT DISTINCT es.document_path, es.start_line, es.start_column, es.end_line, es.end_column
                       FROM rel r JOIN edge_sites es ON es.edge_id = r.edge_id AND es.provenance = r.provenance
                       WHERE r.project = g.project AND r.route = g.route AND es.is_cross_generated = 0)) AS sites
            FROM groups g
            ORDER BY g.project COLLATE BINARY, g.route COLLATE BINARY;
            """;
        command.Parameters.AddWithValue("@s", snapshotId);
        command.Parameters.AddWithValue("@a", anchorId);
        command.Parameters.AddWithValue("@i", igoId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new GroupRow("incoming", reader.GetString(0), null, reader.GetString(1),
                reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), true, true));
        return rows;
    }

    [Fact]
    public async Task HubGroups()
    {
        var (snapshotId, anchor) = await IndexHubAsync();
        var igoGo = SymbolIdOf(snapshotId, "M:Core.IGo.Go");
        var igoType = SymbolIdOf(snapshotId, "T:Core.IGo");
        Assert.Equal(3L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls' AND source_symbol_id <> @a;",
            ("@s", snapshotId), ("@a", anchor)));
        Assert.Equal(3L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @i AND kind = 'Calls' AND source_symbol_id <> @i;",
            ("@s", snapshotId), ("@i", igoGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @i AND target_symbol_id = @a AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@i", igoGo), ("@a", anchor)));
        Assert.Equal("Interface", Sql<string>(
            "SELECT json_extract(metadata_json, '$.type_kind') FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id = @i;",
            ("@s", snapshotId), ("@i", igoType)));
        Assert.Equal(6L, Sql<long>(
            "SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id WHERE e.snapshot_id = @s AND e.kind = 'Calls' AND e.target_symbol_id IN (@a, @i) AND es.is_cross_generated = 0;",
            ("@s", snapshotId), ("@a", anchor), ("@i", igoGo)));

        var oracle = HubOracle(snapshotId, anchor, igoGo);
        Assert.Equal(
            ["App direct 2 2 2", "App via_contract 1 1 1", "Tools direct 1 1 1", "Tools via_contract 2 2 2"],
            oracle.Select(static row => $"{row.Project} {row.DispatchRoute} {row.Symbols} {row.Relationships} {row.Sites}").ToArray());

        var root = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--group-by=project,dispatch_route", "--limit=500");
        Assert.True(root.TryGetProperty("groups", out var groupsElement), "response has groups");
        var groups = groupsElement.EnumerateArray().Select(GroupOf).ToList();
        Assert.Equal(oracle, groups);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("rows").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("facets").ValueKind);
        Assert.All(groupsElement.EnumerateArray(), group => Assert.Equal(0, group.GetProperty("rows").GetArrayLength()));
        Assert.Equal(6, root.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(6, root.GetProperty("counts").GetProperty("relationships").GetProperty("shown").GetInt32());
        Assert.Equal(0, root.GetProperty("counts").GetProperty("relationships").GetProperty("remaining").GetInt32());

        var oneKey = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--group-by=dispatch_route", "--limit=500");
        var oneKeyGroups = oneKey.GetProperty("groups").EnumerateArray().Select(GroupOf).ToList();
        Assert.Equal(2, oneKeyGroups.Count);
        Assert.All(oneKeyGroups, static group =>
        {
            Assert.Null(group.Project);
            Assert.Null(group.Relation);
            Assert.NotNull(group.DispatchRoute);
        });
        Assert.Equal(3, oneKeyGroups.Single(static group => group.DispatchRoute == "direct").Symbols);
        Assert.Equal(3, oneKeyGroups.Single(static group => group.DispatchRoute == "via_contract").Symbols);
        Assert.Equal(JsonValueKind.Null, oneKey.GetProperty("rows").ValueKind);

        var threeKeys = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--group-by=project,relation,dispatch_route", "--limit=500");
        var threeKeyGroups = threeKeys.GetProperty("groups").EnumerateArray().Select(GroupOf).ToList();
        Assert.Equal(oracle.Select(static row => row with { Relation = "Calls" }), threeKeyGroups);
        Assert.Equal(JsonValueKind.Null, threeKeys.GetProperty("rows").ValueKind);
    }

    [Fact]
    public async Task GroupPaging()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Q; public class Anchor { public void Go() { } }"
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var assembly = AssemblyOf(anchor);
        var callers = Enumerable.Range(0, 120)
            .Select(index => (SyntheticId("Caller", index, $"P{index:D3}"), anchor))
            .ToList();
        SeedCalls(snapshotId, callers, assembly);
        Assert.Equal(120L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));
        Assert.Equal(120L, Sql<long>(
            "SELECT COUNT(DISTINCT substr(source_symbol_id, instr(source_symbol_id, '|') + 1)) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));

        var pages = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var args = new List<string>
            {
                $"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
                "--dispatch=direct", "--group-by=project", "--limit=50"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var page = await FetchAsync([.. args]);
            pages.Add(page);
            cursor = page.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : page.GetProperty("page").GetProperty("next_cursor").GetString();
            Assert.True(pages.Count <= 10, "cursor does not advance");
        } while (cursor != null);

        Assert.Equal(3, pages.Count);
        var expectedCounts = new[] { 50, 50, 20 };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var consumed = 0;
        for (var index = 0; index < pages.Count; index++)
        {
            var root = pages[index];
            var groups = root.GetProperty("groups").EnumerateArray().ToList();
            Assert.Equal(expectedCounts[index], groups.Count);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("rows").ValueKind);
            foreach (var group in groups)
            {
                var value = GroupOf(group);
                Assert.Equal("incoming", value.Direction);
                Assert.NotNull(value.Project);
                Assert.Null(value.Relation);
                Assert.Null(value.DispatchRoute);
                Assert.Equal(1, value.Symbols);
                Assert.Equal(1, value.Relationships);
                Assert.Equal(1, value.Sites);
                Assert.True(value.Exact);
                Assert.True(value.SitesExact);
                Assert.Equal(0, group.GetProperty("rows").GetArrayLength());
                Assert.True(seen.Add(value.Project!), $"duplicate group {value.Project}");
            }
            consumed += groups.Count;
            var counts = root.GetProperty("counts");
            Assert.Equal(120, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(groups.Count, counts.GetProperty("relationships").GetProperty("shown").GetInt32());
            Assert.Equal(120 - consumed, counts.GetProperty("relationships").GetProperty("remaining").GetInt32());
            Assert.Equal(120 - consumed, counts.GetProperty("symbols").GetProperty("remaining").GetInt32());
            Assert.Equal(120 - consumed, counts.GetProperty("sites").GetProperty("remaining").GetInt32());
            if (index < pages.Count - 1)
            {
                Assert.Equal("limit", root.GetProperty("page").GetProperty("page_end").GetString());
                Assert.Equal(JsonValueKind.String, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            }
        }

        var expectedProjects = callers.Select(static caller => caller.Item1[(caller.Item1.IndexOf('|') + 1)..]).ToList();
        Assert.Equal(expectedProjects.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task LowerBoundGroup()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Anchor { public void Go() { } }",
                "public class Real { public void Call(Anchor a) => a.Go(); }",
                "")
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var real = SymbolIdOf(snapshotId, "M:Q.Real.Call(Q.Anchor)");
        var assembly = AssemblyOf(anchor);
        var lost = SyntheticId("Lost", 0, "PUnlocated");
        SeedCalls(snapshotId, [(lost, anchor)], assembly);
        Execute("""
            UPDATE edges SET source_document_path = NULL, source_start_line = NULL, source_start_column = NULL,
                             source_end_line = NULL, source_end_column = NULL
            WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @a AND kind = 'Calls';
            """, ("@s", snapshotId), ("@src", lost), ("@a", anchor));
        Execute("DELETE FROM edge_sites WHERE edge_id IN (SELECT edge_id FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src);",
            ("@s", snapshotId), ("@src", lost));

        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @a AND kind = 'Calls' AND source_document_path IS NULL;",
            ("@s", snapshotId), ("@src", lost), ("@a", anchor)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id WHERE e.snapshot_id = @s AND e.source_symbol_id = @src;",
            ("@s", snapshotId), ("@src", lost)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", real), ("@a", anchor)));
        var realSiteCount = Sql<long>("""
            SELECT COUNT(*) FROM (
                SELECT DISTINCT es.document_path, es.start_line, es.start_column, es.end_line, es.end_column
                FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                WHERE e.snapshot_id = @s AND e.source_symbol_id = @src AND e.target_symbol_id = @a AND e.kind = 'Calls'
                  AND es.provenance = e.provenance AND es.is_cross_generated = 0);
            """, ("@s", snapshotId), ("@src", real), ("@a", anchor));
        Assert.True(realSiteCount >= 1, $"visible site rows for the real caller: {realSiteCount}");

        var root = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--dispatch=direct", "--group-by=project", "--limit=500");
        var groups = root.GetProperty("groups").EnumerateArray().Select(GroupOf).ToList();
        Assert.Equal(2, groups.Count);
        var lostGroup = groups.Single(static group => group.Project == "PUnlocated");
        Assert.Equal(1, lostGroup.Symbols);
        Assert.Equal(1, lostGroup.Relationships);
        Assert.Equal(0, lostGroup.Sites);
        Assert.True(lostGroup.Exact);
        Assert.False(lostGroup.SitesExact);
        var realGroup = groups.Single(static group => group.Project == "Q");
        Assert.Equal(1, realGroup.Symbols);
        Assert.Equal(1, realGroup.Relationships);
        Assert.Equal((int)realSiteCount, realGroup.Sites);
        Assert.True(realGroup.Exact);
        Assert.True(realGroup.SitesExact);
        Assert.False(root.GetProperty("counts").GetProperty("sites").GetProperty("exact").GetBoolean());
        Assert.True(root.GetProperty("counts").GetProperty("relationships").GetProperty("exact").GetBoolean());
    }

    [Fact]
    public async Task CapLowerBound()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Q; public class Anchor { public void Go() { } }"
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var assembly = AssemblyOf(anchor);
        var callers = Enumerable.Range(0, 10_001)
            .Select(index => (SyntheticId("CapCaller", index, index % 2 == 0 ? "PA" : "PB"), anchor))
            .ToList();
        SeedCalls(snapshotId, callers, assembly);
        Assert.Equal(10_001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));

        var root = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--dispatch=direct", "--group-by=project", "--limit=500");
        Assert.Equal("node_cap", root.GetProperty("scan").GetProperty("stop_reason").GetString());
        var groups = root.GetProperty("groups").EnumerateArray().Select(GroupOf).ToList();
        Assert.Equal(2, groups.Count);
        Assert.All(groups, static group =>
        {
            Assert.False(group.Exact);
            Assert.False(group.SitesExact);
            Assert.Equal(group.Symbols, group.Relationships);
            Assert.Equal(group.Symbols, group.Sites);
        });
        Assert.Equal(9_999, groups.Sum(static group => group.Symbols));
        Assert.False(root.GetProperty("counts").GetProperty("relationships").GetProperty("exact").GetBoolean());
    }

    [Fact]
    public async Task CursorOrderMismatch()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Q; public class Anchor { public void Go() { } }"
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var assembly = AssemblyOf(anchor);
        SeedCalls(snapshotId,
            [(SyntheticId("Caller", 0, "PA"), anchor), (SyntheticId("Caller", 1, "PB"), anchor)],
            assembly);
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));

        var baseArgs = new[]
        {
            $"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--dispatch=direct", "--limit=1"
        };
        string[] groupedArgs = [.. baseArgs, "--group-by=project,relation"];
        var first = await FetchAsync(groupedArgs);
        Assert.Equal(JsonValueKind.String, first.GetProperty("page").GetProperty("next_cursor").ValueKind);
        var cursor = first.GetProperty("page").GetProperty("next_cursor").GetString()!;
        var resumed = await FetchAsync([.. groupedArgs, $"--cursor={cursor}"]);
        Assert.Single(resumed.GetProperty("groups").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, resumed.GetProperty("page").GetProperty("next_cursor").ValueKind);

        await AssertFailureAsync([.. baseArgs, $"--cursor={cursor}", "--group-by=project,relation,dispatch_route"],
            FingerprintMismatch);
        await AssertFailureAsync([.. baseArgs, $"--cursor={cursor}", "--group-by=relation,project"],
            FingerprintMismatch);
        await AssertFailureAsync([
            $"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--dispatch=direct",
            "--limit=1", $"--cursor={cursor}"
        ], FingerprintMismatch);
        await AssertFailureAsync([$"--symbol={anchor}", "--group-by=project"],
            "ERROR: --group-by requires --direction.");
        await AssertFailureAsync([$"--symbol={anchor}", "--direction=incoming", "--group-by=banana"],
            "ERROR: Unknown group key 'banana' in --group-by. Use one of: project, relation, dispatch_route (case-insensitive).");
        await AssertFailureAsync([$"--symbol={anchor}", "--direction=incoming", "--group-by=project,"],
            "ERROR: --group-by contains an empty item.");
        await AssertFailureAsync([$"--symbol={anchor}", "--direction=incoming", "--group-by="],
            "ERROR: --group-by must name at least one group key. Use one of: project, relation, dispatch_route (case-insensitive).");
    }
}
