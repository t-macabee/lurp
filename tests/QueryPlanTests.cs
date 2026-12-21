using System.Text.Json;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace Lurp.Tests;

public sealed class QueryPlanTests(ITestOutputHelper output) : IDisposable
{
    private static readonly bool[] Flags = [false, true];

    private static readonly ViewKind[] Views = [ViewKind.Declaration, ViewKind.Signature, ViewKind.Body];
    private static readonly int[] ManyCounts = [1, 2000];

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

    private void InThreeStatisticsStates(Action<SqliteConnection, string> assertPlans)
    {
        var freshNoStats = NewPath();
        Storage60PlanTests.CreateSeededDatabase(freshNoStats, 61);
        using (var connection = TestDatabase.Open(freshNoStats))
        {
            Assert.Equal(0L, ScalarCount(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'sqlite_stat1';"));
            assertPlans(connection, freshNoStats);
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
            assertPlans(connection, freshStats);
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
            Assert.Equal(62L, ScalarCount(connection, "SELECT MAX(version) FROM schema_metadata;"));
            assertPlans(connection, upgraded);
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
        InThreeStatisticsStates((connection, _) =>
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
        InThreeStatisticsStates((connection, _) =>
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

    private static string EdgesAtSitesSql(string path)
    {
        using var store = new SqliteIndexStore(path);
        store.Open();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        store.GetEdgesAtSites("s1",
        [
            new EdgeRecord
            {
                SourceSymbolId = "sym-1",
                TargetSymbolId = "sym-2",
                Kind = "Registers",
                Provenance = "runtime_unknown",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/doc-1.cs"
            }
        ], includeGenerated: false);
        trace.Dispose();
        return Assert.Single(trace.Statements, static sql => sql.Contains("JOIN edge_sites es", StringComparison.Ordinal));
    }

    [Fact]
    public void EdgesAtSitesWithRegistration()
    {
        InThreeStatisticsStates((connection, path) =>
        {
            var sql = EdgesAtSitesSql(path);
            Assert.Contains("es.registration_json", sql, StringComparison.Ordinal);
            var parameters = new Dictionary<string, object>();
            if (sql.Contains("@triples", StringComparison.Ordinal))
            {
                parameters["@snapshotId"] = "s1";
                parameters["@triples"] = """[["sym-1","sym-2","Registers"]]""";
                parameters["@includeGenerated"] = 0;
            }
            connection.CreateCollation("lurp_ordinal", static (left, right) => StringComparer.Ordinal.Compare(left, right));
            var plan = QueryPlanFixture.Explain(connection, sql, parameters);
            var label = string.Join(" | ", plan);
            output.WriteLine($"PLAN edges-at-sites-registration: {label}");
            Assert.Equal(
            [
                "SCAN j VIRTUAL TABLE INDEX 1:",
                "SEARCH e USING INDEX ux_edges_relation (snapshot_id=? AND source_symbol_id=? AND target_symbol_id=? AND kind=?)",
                "SEARCH es USING INDEX sqlite_autoindex_edge_sites_1 (edge_id=?)",
                "SCALAR SUBQUERY 1",
                "SEARCH snapshots USING INDEX sqlite_autoindex_snapshots_1 (snapshot_id=?)",
                "USE TEMP B-TREE FOR ORDER BY"
            ], plan);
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
    [Fact]
    public void DeclarationPartsMany()
    {
        InThreeStatisticsStates((connection, _) =>
        {
            foreach (var view in Views)
            {
                var (viewStart, viewEnd) = DeclarationReadStore.ViewColumns(view);
                foreach (var count in ManyCounts)
                {
                    var ids = JsonSerializer.Serialize(Enumerable.Range(0, count).Select(index => $"sym-{index}").ToArray());
                    var parameters = new Dictionary<string, object>
                    {
                        ["@snapshotId"] = "s1",
                        ["@symbolIds"] = ids
                    };
                    var plan = QueryPlanFixture.Explain(connection,
                        DeclarationReadStore.DeclarationPartsSql(false, viewStart, viewEnd, false), parameters);
                    var label = $"{view}/{count}: {string.Join(" | ", plan)}";
                    output.WriteLine($"PLAN declaration-parts-many {label}");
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
            }
        });
    }

    [Fact]
    public void SnapshotDocumentsByPath()
    {
        InThreeStatisticsStates((connection, _) =>
        {
            var paths = JsonSerializer.Serialize(Enumerable.Range(0, 50).Select(index => $"src/doc-{index}.cs").ToArray());
            var parameters = new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@documentPaths"] = paths
            };
            var plan = QueryPlanFixture.Explain(connection, SnapshotDocumentStore.SnapshotDocumentsByPathSql(), parameters);
            var label = string.Join(" | ", plan);
            output.WriteLine($"PLAN snapshot-documents-by-path: {label}");
            Assert.Contains(plan, detail => detail.StartsWith("SEARCH d USING INDEX idx_documents_relative_path (relative_path=?)", StringComparison.Ordinal));
            Assert.Contains(plan, detail => detail.StartsWith("SEARCH dv USING INDEX idx_document_versions_document_id (document_id=?)", StringComparison.Ordinal));
            Assert.Contains(plan, detail => detail.StartsWith("SEARCH sd USING COVERING INDEX ux_snapshot_documents (snapshot_id=? AND document_version_id=?)", StringComparison.Ordinal));
            Assert.DoesNotContain(plan, detail =>
                detail.StartsWith("SCAN ", StringComparison.Ordinal) &&
                !detail.StartsWith("SCAN j", StringComparison.Ordinal));
        });
    }

}
