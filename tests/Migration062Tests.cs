using System.Globalization;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class Migration062Tests : IntegrationTestBase
{
    private string Workspace => WorkspaceId.Create(TestDir, Path.GetFullPath(SolutionPath)).Value;

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static long Count(SqliteConnection connection, string sql) =>
        Convert.ToInt64(Scalar(connection, sql), CultureInfo.InvariantCulture);

    private string NewDatabasePath()
    {
        var dir = Path.Combine(TestDir, "m62-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "index.db");
    }

    private async Task<string> RunIndexObservedAsync(string strategy)
    {
        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, [], strategy, false, sink, false, false, CancellationToken.None);
        return sink.Output.ToString();
    }

    [Fact]
    public void AddsFactColumnsAndKeepsRows()
    {
        var path = NewDatabasePath();
        Storage60PlanTests.CreateSeededDatabase(path, 61);
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DELETE FROM binding_incompleteness;
                DELETE FROM edge_sites;
                INSERT INTO binding_incompleteness (snapshot_id, project_name, document_path, reason, occurrence_count, extractor_version)
                VALUES ('s1', 'proj-1', '', 'extractor_failure', 1, '1.0.0');
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
                SELECT MIN(edge_id), 'compiler_proved', 'src/old.cs', 1, 1, 1, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1';
                """;
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var runner = new MigrationRunner(path);
        runner.RunMigrations();
        Assert.Equal(62, runner.GetCurrentSchemaVersion());

        using var verify = TestDatabase.OpenReadOnly(path);
        var columns = new List<(string Table, string Name, string Type, long NotNull)>();
        using (var command = verify.CreateCommand())
        {
            command.CommandText = """
                SELECT 'binding_incompleteness', name, type, [notnull] FROM pragma_table_info('binding_incompleteness') WHERE name = 'detail'
                UNION ALL
                SELECT 'edge_sites', name, type, [notnull] FROM pragma_table_info('edge_sites') WHERE name IN ('in_attribute_argument', 'target_assembly_identities_json')
                ORDER BY 1, 2;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
        }
        Assert.Equal(
            [
                ("binding_incompleteness", "detail", "TEXT", 0L),
                ("edge_sites", "in_attribute_argument", "INTEGER", 0L),
                ("edge_sites", "target_assembly_identities_json", "TEXT", 0L)
            ],
            columns);
        Assert.Equal(1L, Count(verify, "SELECT COUNT(*) FROM binding_incompleteness;"));
        Assert.Equal(1L, Count(verify, "SELECT COUNT(*) FROM edge_sites;"));
        Assert.Equal(1L, Count(verify, "SELECT COUNT(*) FROM binding_incompleteness WHERE detail IS NULL AND reason = 'extractor_failure' AND occurrence_count = 1;"));
        Assert.Equal(1L, Count(verify, "SELECT COUNT(*) FROM edge_sites WHERE in_attribute_argument IS NULL AND target_assembly_identities_json IS NULL AND document_path = 'src/old.cs';"));
        Assert.Equal(1L, Count(verify, "SELECT COUNT(*) FROM schema_metadata WHERE version = 62 AND migration_id = 'Migration_062_FailureSitesAndBoundaryIdentity';"));
        Assert.Equal(0L, Count(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
    }

    [Fact]
    public async Task Schema61SnapshotIsRebuiltOnce()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Widget.cs"] = "namespace Core;\npublic class Widget { public int Value() => 1; }\n"
        });
        RestoreSolution();
        Assert.Contains("Index complete. Snapshot:", await RunIndexObservedAsync("full"), StringComparison.Ordinal);
        string snapshotId;
        using (var store = OpenStore(DbPath))
            snapshotId = store.GetSelectedLatestSnapshotId(Workspace)!;
        using (var connection = TestDatabase.Open(DbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE snapshots SET database_schema_version = 61 WHERE snapshot_id = @id;";
            command.Parameters.AddWithValue("@id", snapshotId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var rebuild = await RunIndexObservedAsync("incremental");
        Assert.Contains("Full rebuild required", rebuild, StringComparison.Ordinal);
        Assert.Contains("was built before the minimum extraction fact generation; rebuilding", rebuild, StringComparison.Ordinal);
        using (var store = OpenStore(DbPath))
        {
            var metadata = store.LoadSnapshotMetadata(snapshotId)!;
            Assert.Equal(62, metadata.DatabaseSchemaVersion);
            Assert.Equal(SnapshotBuildStrategies.Full, metadata.BuildStrategy);
        }

        var again = await RunIndexObservedAsync("incremental");
        Assert.DoesNotContain("Full rebuild required", again, StringComparison.Ordinal);
        Assert.DoesNotContain("minimum extraction fact generation", again, StringComparison.Ordinal);
        Assert.Contains($"Index complete. Snapshot: {snapshotId}", again, StringComparison.Ordinal);
    }

    [Fact]
    public void Schema61SitePayloadsStayReadable()
    {
        var path = NewDatabasePath();
        Storage60PlanTests.CreateSeededDatabase(path, 61);
        new MigrationRunner(path).RunMigrations();
        long edgeId;
        string source;
        string target;
        using (var connection = TestDatabase.Open(path))
        {
            edgeId = Count(connection, "SELECT MIN(edge_id) FROM edges WHERE snapshot_id = 's1' AND kind = 'Calls';");
            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM edge_sites WHERE edge_id = @edge;
                UPDATE edges SET receiver_type_constraints_json = '[["A"],["B"]]', is_cross_generated = 0 WHERE edge_id = @edge;
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated, receiver_type_constraints_json)
                VALUES (@edge, 'compiler_proved', 'src/a.cs', 1, 1, 1, 2, '1.0.0', 0, '[["A"]]'),
                       (@edge, 'compiler_proved', 'obj/b.g.cs', 1, 1, 1, 2, '1.0.0', 1, '[["B"]]');
                INSERT OR IGNORE INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version, is_cross_generated)
                SELECT 's1', target_symbol_id, 'sym-impl', 'MayDispatchTo', 'possible', 'v4', 0 FROM edges WHERE edge_id = @edge;
                UPDATE snapshots SET database_schema_version = 61 WHERE snapshot_id = 's1';
                """;
            command.Parameters.AddWithValue("@edge", edgeId);
            command.ExecuteNonQuery();
            source = (string)Scalar(connection, $"SELECT source_symbol_id FROM edges WHERE edge_id = {edgeId};")!;
            target = (string)Scalar(connection, $"SELECT target_symbol_id FROM edges WHERE edge_id = {edgeId};")!;
        }
        SqliteConnection.ClearAllPools();

        using var store = new SqliteIndexStore(path);
        store.Open();
        Assert.Equal(62, store.GetCurrentSchemaVersion());
        Assert.Equal(61, store.LoadSnapshotMetadata("s1")!.DatabaseSchemaVersion);

        var relation = new EdgeRecord { SourceSymbolId = source, TargetSymbolId = target, Kind = nameof(EdgeKind.Calls) };
        var sites = store.GetEdgesAtSites("s1", [relation], false);
        var atSites = Assert.Single(sites[(source, target, nameof(EdgeKind.Calls))]);
        var evidence = Assert.Single(atSites.Evidence);
        Assert.Equal("""[["A"]]""", evidence.ReceiverTypeConstraintsJson);

        var scoped = store.ReadScopedEvidence("s1", source, [], false);
        var call = Assert.Single(scoped.Edges, edge => edge.SourceSymbolId == source && edge.TargetSymbolId == target && edge.Kind == nameof(EdgeKind.Calls));
        Assert.Equal("""[["A"]]""", call.ReceiverTypeConstraintsJson);
    }
}
