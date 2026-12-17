using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class EdgeBatchQueryPlanTests : IDisposable
{
    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var path in _paths)
            TestDatabase.Delete(path);
    }

    private string NewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lurp-edge-batch-plan-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        return path;
    }

    [Fact]
    public void FirstAndContinuationSeeks_UseExactIndexesWithoutSort_InThreeStatisticsStates()
    {
        var freshNoStats = NewPath();
        Storage60PlanTests.CreateSeededDatabase(freshNoStats, 61);
        using (var connection = TestDatabase.Open(freshNoStats))
            AssertPlans(connection);

        var freshStats = NewPath();
        Storage60PlanTests.CreateSeededDatabase(freshStats, 61);
        using (var store = new SqliteIndexStore(freshStats))
        {
            store.Open();
            store.Open();
            store.RefreshPlannerStatistics();
            store.Close();
        }
        using (var connection = TestDatabase.Open(freshStats))
            AssertPlans(connection);

        var upgraded = NewPath();
        Storage60PlanTests.CreateSeededDatabase(upgraded, 59);
        using (var store = new SqliteIndexStore(upgraded))
        {
            store.Open();
            store.RefreshPlannerStatistics();
            store.Close();
        }
        new MigrationRunner(upgraded).RunMigrations();
        using (var connection = TestDatabase.Open(upgraded))
            AssertPlans(connection);
    }

    private static void AssertPlans(SqliteConnection connection)
    {
        var baseParameters = new Dictionary<string, object>
        {
            ["@snapshotId"] = "s1",
            ["@owners"] = """["sym-1","sym-2"]""",
            ["@kinds"] = """["Calls","Reads"]""",
            ["@limit"] = 257
        };

        AssertSeek(connection, EdgeOperationsStore.IncomingPageOwnersSql(true), baseParameters,
            "idx_edges_target_kind_source", "snapshot_id=? AND target_symbol_id=?");
        AssertSeek(connection, EdgeOperationsStore.IncomingPageOwnersSql(false),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owners"] = """["sym-1","sym-2"]""",
                ["@limit"] = 257
            },
            "idx_edges_target_kind_source", "snapshot_id=? AND target_symbol_id=?");

        AssertSeek(connection, EdgeOperationsStore.IncomingPageSameKindSql(true),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owner"] = "sym-1",
                ["@kind"] = "Calls",
                ["@source"] = "sym-10",
                ["@kinds"] = """["Calls","Reads"]""",
                ["@limit"] = 257
            },
            "idx_edges_target_kind_source",
            "snapshot_id=? AND target_symbol_id=? AND kind=? AND source_symbol_id>?");
        AssertSeek(connection, EdgeOperationsStore.IncomingPageSameKindSql(false),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owner"] = "sym-1",
                ["@kind"] = "Calls",
                ["@source"] = "sym-10",
                ["@limit"] = 257
            },
            "idx_edges_target_kind_source",
            "snapshot_id=? AND target_symbol_id=? AND kind=? AND source_symbol_id>?");

        AssertSeek(connection, EdgeOperationsStore.IncomingPageLaterKindsSql(true),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owner"] = "sym-1",
                ["@kinds"] = """["Reads","Writes"]""",
                ["@limit"] = 257
            },
            "idx_edges_target_kind_source", "snapshot_id=? AND target_symbol_id=? AND kind=?");
        AssertSeek(connection, EdgeOperationsStore.IncomingPageLaterKindsSql(false),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owner"] = "sym-1",
                ["@kind"] = "Calls",
                ["@limit"] = 257
            },
            "idx_edges_target_kind_source", "snapshot_id=? AND target_symbol_id=? AND kind>?");

        AssertSeek(connection, EdgeOperationsStore.OutgoingPageOwnersSql(true), baseParameters,
            "ux_edges_relation", "snapshot_id=? AND source_symbol_id=?");
        AssertSeek(connection, EdgeOperationsStore.OutgoingPageOwnersSql(false),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owners"] = """["sym-1","sym-2"]""",
                ["@limit"] = 257
            },
            "ux_edges_relation", "snapshot_id=? AND source_symbol_id=?");

        var outgoingSame = new Dictionary<string, object>
        {
            ["@snapshotId"] = "s1",
            ["@owner"] = "sym-1",
            ["@target"] = "sym-10",
            ["@kind"] = "Calls",
            ["@kinds"] = """["Calls","Reads"]""",
            ["@limit"] = 257
        };
        AssertSeek(connection, EdgeOperationsStore.OutgoingPageSameOwnerSql(true), outgoingSame,
            "ux_edges_relation", "snapshot_id=? AND source_symbol_id=? AND target_symbol_id>?");
        AssertSeek(connection, EdgeOperationsStore.OutgoingPageSameOwnerSql(false),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@owner"] = "sym-1",
                ["@target"] = "sym-10",
                ["@kind"] = "Calls",
                ["@limit"] = 257
            },
            "ux_edges_relation", "snapshot_id=? AND source_symbol_id=? AND target_symbol_id>?");
    }

    private static void AssertSeek(SqliteConnection connection, string sql, IReadOnlyDictionary<string, object> parameters,
        string index, string constrainedTerm)
    {
        var plan = QueryPlanFixture.Explain(connection, sql, parameters);
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH edges USING ", StringComparison.Ordinal) &&
            detail.Contains($"INDEX {index} ({constrainedTerm}", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, detail => detail.Contains("TEMP B-TREE FOR ORDER BY", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, detail => detail.StartsWith("SCAN edges", StringComparison.Ordinal));
        if (index == "ux_edges_relation")
        {
            var sites = plan.Where(detail => detail.StartsWith("SEARCH s USING", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, sites.Count);
            Assert.All(sites, detail => Assert.Contains("edge_id=?", detail, StringComparison.Ordinal));
        }
    }
}
