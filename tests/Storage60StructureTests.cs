using System.Text.Json;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class Storage60StructureTests : IDisposable
{
    private static readonly string[] RetiredTerms =
    [
        "symbol_target_frameworks", "idx_symbol_tfm_snapshot_tfm",
        "idx_snapshot_timings_step_name", "idx_snapshot_graph_nodes_node_id",
        "idx_diagnostics_project", "idx_annotations_symbol_id",
        "idx_edges_snapshot_target"
    ];

    private static readonly string[] PlanProbeSymbols = ["sym-1"];

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-storage60-structure-{Guid.NewGuid():N}.db");

    public void Dispose() => TestDatabase.Delete(_dbPath);

    [Fact]
    public void OneRegisteredVersionAndOnlyTheCurrentStorageObjects()
    {
        Assert.Equal(60, MigrationRunner.LatestVersion);
        Assert.Single(MigrationRunner.MigrationVersions, version => version == 60);
        Assert.Equal(Enumerable.Range(1, 60), MigrationRunner.MigrationVersions.Order());

        new MigrationRunner(_dbPath).RunMigrations();
        using var connection = TestDatabase.OpenReadOnly(_dbPath);

        Assert.Equal(0L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'symbol_target_frameworks';"));
        foreach (var retired in new[]
                 {
                     "idx_symbol_tfm_snapshot_tfm", "idx_snapshot_timings_step_name",
                     "idx_snapshot_graph_nodes_node_id", "idx_diagnostics_project",
                     "idx_annotations_symbol_id", "idx_edges_snapshot_target"
                 })
            Assert.Equal(0L, Scalar(connection,
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{retired}';"));

        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_annotations_extractor_fact';"));

        Assert.Throws<SqliteException>(() =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM symbol_target_frameworks;";
            command.ExecuteScalar();
        });

        Assert.Equal(0L, Scalar(connection,
            "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = 'none' AND symbol_id = 'none';"));
        Assert.Equal(0L, Scalar(connection,
            "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = 'none' AND node_id = 'none';"));
    }

    [Fact]
    public void ForcedIndexHintsPrepareAndUseTheIntendedIndexes()
    {
        Storage60PlanTests.CreateSeededDatabase(_dbPath, 60);
        using var connection = TestDatabase.Open(_dbPath);
        _ = new EdgeOperationsStore(connection);

        var byKindPlan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.EdgesByKindSql,
            new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@kind"] = "Calls" });
        Assert.Contains(byKindPlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_kind (snapshot_id=? AND kind=?)", StringComparison.Ordinal));

        var conventionPlan = QueryPlanFixture.Explain(connection, DeadCandidateStore.ConventionFactsSql,
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1", ["@mapsTo"] = "MapsTo", ["@inherits"] = "Inherits",
                ["@registers"] = "Registers", ["@handles"] = "Handles"
            });
        Assert.Contains(conventionPlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_kind (snapshot_id=? AND kind=?)", StringComparison.Ordinal));
        Assert.Contains(conventionPlan, detail =>
            detail.StartsWith("SEARCH e USING", StringComparison.Ordinal) &&
            detail.Contains("(snapshot_id=? AND source_symbol_id=?)", StringComparison.Ordinal));

        var childrenPlan = QueryPlanFixture.Explain(connection, DeadCandidateStore.ContainsChildrenSql,
            new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@kind"] = "Contains" });
        Assert.Contains(childrenPlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_kind (snapshot_id=? AND kind=?)", StringComparison.Ordinal));

        var incomingPlan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.IncomingEdgeSourcesSql,
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@symbolIds"] = JsonSerializer.Serialize(PlanProbeSymbols)
            });
        Assert.Equal(2, incomingPlan.Count(detail => detail.Contains("idx_edges_target_kind_source", StringComparison.Ordinal)));

        Assert.Throws<SqliteException>(() =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM edges INDEXED BY idx_edges_snapshot_target WHERE snapshot_id = 's1';";
            command.Prepare();
        });
        using (var positive = connection.CreateCommand())
        {
            positive.CommandText = "SELECT * FROM edges INDEXED BY idx_edges_target_kind_source WHERE snapshot_id = 's1';";
            positive.Prepare();
        }
    }

    [Fact]
    public void NoActiveSourceReferencesRetiredStorage()
    {
        var root = TestRepoRoot.Find();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Append(Path.Combine(root, "scripts", "parity", "shared", "SnapshotComparison.cs"));
        var references = FindRetiredReferences(files);
        Assert.Empty(references);

        var migrations = Directory.EnumerateFiles(
            Path.Combine(root, "src", "Storage", "Migrations"), "*.cs", SearchOption.AllDirectories);
        var control = FindRetiredReferences(migrations);
        Assert.Contains(control, item => item.Contains("symbol_target_frameworks", StringComparison.Ordinal));
        Assert.Contains(control, item => item.Contains("idx_edges_snapshot_target", StringComparison.Ordinal));
    }

    private static List<string> FindRetiredReferences(IEnumerable<string> files)
    {
        var result = new List<string>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var term in RetiredTerms)
                if (text.Contains(term, StringComparison.Ordinal))
                    result.Add($"{Path.GetFileName(file)}: {term}");
        }
        return result;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
