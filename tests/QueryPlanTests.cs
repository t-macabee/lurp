using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace Lurp.Tests;

public sealed class QueryPlanTests(ITestOutputHelper output) : IDisposable
{
    private static readonly bool[] Flags = [false, true];

    private static readonly ViewKind[] Views = [ViewKind.Declaration, ViewKind.Signature, ViewKind.Body];

    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var path in _paths)
            TestDatabase.Delete(path);
    }

    private string NewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lurp-query-plan-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        return path;
    }

    private void InThreeStatisticsStates(Action<SqliteConnection> assertPlans)
    {
        var freshNoStats = NewPath();
        Storage60PlanTests.CreateSeededDatabase(freshNoStats, 61);
        using (var connection = TestDatabase.Open(freshNoStats))
        {
            Assert.Equal(0L, ScalarCount(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'sqlite_stat1';"));
            assertPlans(connection);
        }

        var freshStats = NewPath();
        Storage60PlanTests.CreateSeededDatabase(freshStats, 61);
        using (var store = new SqliteIndexStore(freshStats))
        {
            store.Open();
            store.RefreshPlannerStatistics();
            store.Close();
        }

        using (var connection = TestDatabase.Open(freshStats))
        {
            Assert.True(ScalarCount(connection, "SELECT COUNT(*) FROM sqlite_stat1;") > 0);
            assertPlans(connection);
        }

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
        {
            Assert.Equal(61L, ScalarCount(connection, "SELECT MAX(version) FROM schema_metadata;"));
            assertPlans(connection);
        }
    }

    private static long ScalarCount(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void CountEdges()
    {
        InThreeStatisticsStates(connection =>
        {
            var owners = """["sym-1","sym-2"]""";
            var kinds = """["Calls","Reads"]""";

            AssertSearch(connection, EdgeOperationsStore.CountIncomingEdgesSql(true),
                new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@owners"] = owners, ["@kinds"] = kinds },
                "idx_edges_target_kind_source", "snapshot_id=? AND target_symbol_id=? AND kind=?");
            AssertSearch(connection, EdgeOperationsStore.CountIncomingEdgesSql(false),
                new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@owners"] = owners },
                "idx_edges_target_kind_source", "snapshot_id=? AND target_symbol_id=?");
            AssertSearch(connection, EdgeOperationsStore.CountOutgoingEdgesSql(true),
                new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@owners"] = owners, ["@kinds"] = kinds },
                "ux_edges_relation", "snapshot_id=? AND source_symbol_id=?");
            AssertSearch(connection, EdgeOperationsStore.CountOutgoingEdgesSql(false),
                new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@owners"] = owners },
                "ux_edges_relation", "snapshot_id=? AND source_symbol_id=?");
        });
    }

    [Fact]
    public void DeclarationParts()
    {
        InThreeStatisticsStates(connection =>
        {
            var parameters = new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@symbolIds"] = """["sym-1","sym-2"]"""
            };
            foreach (var view in Views)
                foreach (var includeContent in Flags)
                    foreach (var includeGenerated in Flags)
                    {
                        var (viewStart, viewEnd) = DeclarationReadStore.ViewColumns(view);
                        var plan = QueryPlanFixture.Explain(connection,
                            DeclarationReadStore.DeclarationPartsSql(includeGenerated, viewStart, viewEnd, includeContent), parameters);
                        var label = $"{view}/{includeContent}/{includeGenerated}: {string.Join(" | ", plan)}";
                        output.WriteLine($"PLAN {label}");
                        Assert.True(plan.Any(detail => detail.StartsWith("SEARCH ss USING", StringComparison.Ordinal) &&
                                                       detail.Contains("snapshot_id=? AND symbol_id=?", StringComparison.Ordinal)), label);
                        Assert.True(plan.Any(detail => detail.StartsWith("SEARCH d USING", StringComparison.Ordinal) &&
                                                       detail.Contains("idx_declarations_unique (symbol_id=?)", StringComparison.Ordinal)), label);
                        Assert.True(plan.Any(detail => detail.StartsWith("SEARCH sdecl USING", StringComparison.Ordinal) &&
                                                       detail.Contains("snapshot_id=? AND declaration_id=?", StringComparison.Ordinal)), label);
                        Assert.DoesNotContain(plan, detail =>
                            detail.StartsWith("SCAN ", StringComparison.Ordinal) &&
                            !detail.StartsWith("SCAN j", StringComparison.Ordinal));
                    }
        });
    }

    private void AssertSearch(SqliteConnection connection, string sql, IReadOnlyDictionary<string, object> parameters,
        string index, string constrainedTerm)
    {
        var plan = QueryPlanFixture.Explain(connection, sql, parameters);
        var label = string.Join(" | ", plan);
        output.WriteLine($"PLAN {label}");
        Assert.True(plan.Any(detail =>
            detail.StartsWith("SEARCH e USING ", StringComparison.Ordinal) &&
            detail.Contains($"INDEX {index} ({constrainedTerm})", StringComparison.Ordinal)), label);
        Assert.DoesNotContain(plan, detail => detail.StartsWith("SCAN edges", StringComparison.Ordinal) ||
                                              detail.StartsWith("SCAN e", StringComparison.Ordinal));
    }
}
