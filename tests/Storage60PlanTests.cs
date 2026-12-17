using System.Globalization;
using System.Reflection;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class Storage60PlanTests : IDisposable
{
    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var path in _paths)
            TestDatabase.Delete(path);
    }

    private string NewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lurp-storage60-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        return path;
    }

    [Fact]
    public void V59ChoicesAreMissingRetiredObjectsPresentAndUpgradeReplacesThem()
    {
        var path = NewPath();
        CreateSeededDatabase(path, 59);

        using (var connection = TestDatabase.Open(path))
        {
            AssertChildIndexMissing(connection, "snapshot_symbols", "symbol_id");
            AssertChildIndexMissing(connection, "snapshot_documents", "document_version_id");
            AssertChildIndexMissing(connection, "projects", "snapshot_id");
            AssertChildIndexMissing(connection, "project_references", "project_id");

            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'symbol_target_frameworks';"));
            foreach (var retired in new[]
                     {
                         "idx_symbol_tfm_snapshot_tfm", "idx_snapshot_timings_step_name",
                         "idx_snapshot_graph_nodes_node_id", "idx_diagnostics_project",
                         "idx_annotations_symbol_id", "idx_edges_snapshot_target"
                     })
                Assert.Equal(1L, Scalar(connection,
                    $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{retired}';"));

            Assert.Equal(1L, Scalar(connection,
                "SELECT partial FROM pragma_index_list('annotations') WHERE name = 'idx_annotations_extractor_fact';"));
            Assert.Equal(["project_name"], IndexColumns(connection, "idx_diagnostics_project"));
            Assert.Equal(["snapshot_id", "target_symbol_id"], IndexColumns(connection, "idx_edges_snapshot_target"));

            foreach (var replacement in new[]
                     {
                         "idx_snapshot_symbols_symbol", "idx_snapshot_documents_version",
                         "idx_projects_snapshot", "idx_project_references_project",
                         "idx_diagnostics_snapshot_project", "idx_edges_target_kind_source"
                     })
                Assert.Equal(0L, Scalar(connection,
                    $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{replacement}';"));
            foreach (var kept in new[]
                     {
                         "idx_declarations_document_version",
                         "idx_binding_incompleteness_snapshot_document",
                         "idx_edges_snapshot_kind",
                         "idx_semantic_changes_to_snapshot_symbol",
                         "idx_diagnostics_snapshot_id"
                     })
                Assert.Equal(1L, Scalar(connection,
                    $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{kept}';"));
        }

        new MigrationRunner(path).RunMigrations();
        Assert.Equal(61, new MigrationRunner(path).GetCurrentSchemaVersion());

        using var upgraded = TestDatabase.OpenReadOnly(path);
        Assert.Equal(0L, Scalar(upgraded,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'symbol_target_frameworks';"));
        foreach (var retired in new[]
                 {
                     "idx_symbol_tfm_snapshot_tfm", "idx_snapshot_timings_step_name",
                     "idx_snapshot_graph_nodes_node_id", "idx_diagnostics_project",
                     "idx_annotations_symbol_id", "idx_edges_snapshot_target"
                 })
            Assert.Equal(0L, Scalar(upgraded,
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{retired}';"));

        Assert.Equal(["symbol_id"], IndexColumns(upgraded, "idx_snapshot_symbols_symbol"));
        Assert.Equal(["document_version_id"], IndexColumns(upgraded, "idx_snapshot_documents_version"));
        Assert.Equal(["snapshot_id"], IndexColumns(upgraded, "idx_projects_snapshot"));
        Assert.Equal(["project_id"], IndexColumns(upgraded, "idx_project_references_project"));
        Assert.Equal(["snapshot_id", "project_name"], IndexColumns(upgraded, "idx_diagnostics_snapshot_project"));
        Assert.Equal(["snapshot_id", "symbol_id", "kind", "value", "document_path"],
            IndexColumns(upgraded, "idx_annotations_extractor_fact"));
        Assert.Equal(["snapshot_id", "target_symbol_id", "kind", "source_symbol_id", "provenance"],
            IndexColumns(upgraded, "idx_edges_target_kind_source"));
        Assert.Equal(1L, Scalar(upgraded,
            "SELECT \"unique\" FROM pragma_index_list('annotations') WHERE name = 'idx_annotations_extractor_fact';"));
        Assert.Equal(0L, Scalar(upgraded,
            "SELECT partial FROM pragma_index_list('annotations') WHERE name = 'idx_annotations_extractor_fact';"));
        foreach (var kept in new[]
                 {
                     "idx_declarations_document_version",
                     "idx_binding_incompleteness_snapshot_document",
                     "idx_edges_snapshot_kind",
                     "idx_semantic_changes_to_snapshot_symbol",
                     "idx_diagnostics_snapshot_id"
                 })
            Assert.Equal(1L, Scalar(upgraded,
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{kept}';"));
        Assert.Equal("ok", Scalar(upgraded, "PRAGMA integrity_check;"));
        using var fk = upgraded.CreateCommand();
        fk.CommandText = "PRAGMA foreign_key_check;";
        using var fkReader = fk.ExecuteReader();
        Assert.False(fkReader.Read());
    }

    [Fact]
    public void NewIndexesAreSearchedInFreshNoStatsFreshProductStatsAndUpgradedStates()
    {
        var freshNoStats = NewPath();
        CreateSeededDatabase(freshNoStats, 61);
        using (var connection = TestDatabase.Open(freshNoStats)) AssertPlans(connection);

        var freshStats = NewPath();
        CreateSeededDatabase(freshStats, 61);
        using (var store = new SqliteIndexStore(freshStats))
        {
            store.Open();
            store.RefreshPlannerStatistics();
            store.Close();
        }
        using (var connection = TestDatabase.Open(freshStats)) AssertPlans(connection);

        var upgraded = NewPath();
        CreateSeededDatabase(upgraded, 59);
        using (var store = new SqliteIndexStore(upgraded))
        {
            store.Open();
            store.RefreshPlannerStatistics();
            store.Close();
        }
        new MigrationRunner(upgraded).RunMigrations();
        using (var connection = TestDatabase.Open(upgraded))
        {
            var newIndexesWithoutStats = Convert.ToInt64(Scalar(connection,
                """
                SELECT COUNT(*) FROM sqlite_stat1
                WHERE idx IN ('idx_snapshot_symbols_symbol', 'idx_snapshot_documents_version',
                              'idx_projects_snapshot', 'idx_project_references_project',
                              'idx_diagnostics_snapshot_project', 'idx_annotations_extractor_fact',
                              'idx_edges_target_kind_source');
                """), CultureInfo.InvariantCulture);
            Assert.Equal(0L, newIndexesWithoutStats);
            AssertPlans(connection);
        }
    }

    [Fact]
    public void AnnotationUniquenessAndNullPathsSurviveTheNonPartialIndex()
    {
        var path = NewPath();
        CreateSeededDatabase(path, 61);
        using var connection = TestDatabase.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
            VALUES ('s1', 'sym-1', 'k', 'v', 'src/doc-1.cs');

            INSERT OR IGNORE INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
            VALUES ('s1', 'sym-1', 'k', 'v', 'src/doc-1.cs');

            INSERT INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
            VALUES ('s1', 'sym-1', 'k', 'v', NULL), ('s1', 'sym-1', 'k', 'v', NULL), ('s2', 'sym-1', 'k', 'v', 'src/doc-1.cs');
            """;
        command.ExecuteNonQuery();
        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM annotations WHERE snapshot_id = 's1' AND symbol_id = 'sym-1' AND kind = 'k' AND value = 'v' AND document_path = 'src/doc-1.cs';"));
        Assert.Equal(2L, Scalar(connection,
            "SELECT COUNT(*) FROM annotations WHERE snapshot_id = 's1' AND symbol_id = 'sym-1' AND kind = 'k' AND value = 'v' AND document_path IS NULL;"));
        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM annotations WHERE snapshot_id = 's2' AND symbol_id = 'sym-1' AND kind = 'k' AND value = 'v' AND document_path = 'src/doc-1.cs';"));
    }

    private static void AssertPlans(SqliteConnection connection)
    {
        AssertSearch(QueryPlanFixture.Explain(connection,
            "SELECT symbol_id FROM snapshot_symbols WHERE symbol_id = @id;",
            new Dictionary<string, object> { ["@id"] = "sym-1" }),
            "snapshot_symbols", "idx_snapshot_symbols_symbol", "symbol_id=?");

        AssertSearch(QueryPlanFixture.Explain(connection,
            "SELECT snapshot_id FROM snapshot_documents WHERE document_version_id = @v;",
            new Dictionary<string, object> { ["@v"] = "v-1" }),
            "snapshot_documents", "idx_snapshot_documents_version", "document_version_id=?");

        AssertSearch(QueryPlanFixture.Explain(connection,
            "SELECT project_id FROM projects WHERE snapshot_id = @s;",
            new Dictionary<string, object> { ["@s"] = "s1" }),
            "projects", "idx_projects_snapshot", "snapshot_id=?");

        AssertSearch(QueryPlanFixture.Explain(connection,
            "SELECT referenced_project_name FROM project_references WHERE project_id = @p;",
            new Dictionary<string, object> { ["@p"] = 1L }),
            "project_references", "idx_project_references_project", "project_id=?");

        AssertSearch(QueryPlanFixture.Explain(connection,
            "SELECT diagnostic_id FROM diagnostics WHERE snapshot_id = @s AND project_name = @p ORDER BY diagnostic_id;",
            new Dictionary<string, object> { ["@s"] = "s1", ["@p"] = "proj-1" }),
            "diagnostics", "idx_diagnostics_snapshot_project", "snapshot_id=? AND project_name=?");

        AssertSearch(QueryPlanFixture.Explain(connection,
            "SELECT annotation_id FROM annotations WHERE snapshot_id = @s AND symbol_id = @id AND kind = @k;",
            new Dictionary<string, object> { ["@s"] = "s1", ["@id"] = "sym-1", ["@k"] = "kind-1" }),
            "annotations", "idx_annotations_extractor_fact", "snapshot_id=? AND symbol_id=? AND kind=?");


        var symbolIds = new Dictionary<string, object>
        {
            ["@snapshotId"] = "s1",
            ["@symbolIds"] = "[\"sym-1\",\"sym-2\"]"
        };
        var incomingSources = QueryPlanFixture.Explain(connection, EdgeOperationsStore.IncomingEdgeSourcesSql, symbolIds);
        Assert.Contains(incomingSources, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_target_kind_source (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));
        Assert.Contains(incomingSources, detail =>
            detail.StartsWith("SEARCH e USING COVERING INDEX idx_edges_target_kind_source (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));
        Assert.DoesNotContain(incomingSources, detail => detail.Contains("TEMP B-TREE FOR DISTINCT", StringComparison.Ordinal));

        var deadIncoming = QueryPlanFixture.Explain(connection, DeadCandidateStore.IncomingEdgesSql(DeadCandidateLiveness.LiveEdgeKinds), symbolIds);
        Assert.Contains(deadIncoming, detail =>
            detail.StartsWith("SEARCH edges USING COVERING INDEX idx_edges_target_kind_source (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));

        var (prefixStart, prefixEnd) = DeadCandidateStore.AssemblyScanPrefixRange();
        var assemblyScan = QueryPlanFixture.Explain(connection, DeadCandidateStore.AssemblyScanOwnersSql(),
            new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@prefixStart"] = prefixStart, ["@prefixEnd"] = prefixEnd });
        Assert.Contains(assemblyScan, detail =>
            detail.StartsWith("SEARCH edges USING COVERING INDEX idx_edges_target_kind_source (snapshot_id=? AND target_symbol_id>? AND target_symbol_id<?)", StringComparison.Ordinal));

        var projectDelete = QueryPlanFixture.Explain(connection,
            "DELETE FROM projects WHERE project_id = @p;",
            new Dictionary<string, object> { ["@p"] = 1L });
        Assert.Contains(projectDelete, detail => detail.StartsWith("SEARCH projects USING INTEGER PRIMARY KEY", StringComparison.Ordinal));
        var versionDelete = QueryPlanFixture.Explain(connection,
            "DELETE FROM document_versions WHERE document_version_id = @v;",
            new Dictionary<string, object> { ["@v"] = "v-1" });
        Assert.Contains(versionDelete, detail => detail.StartsWith("SEARCH document_versions USING", StringComparison.Ordinal));
        var symbolDelete = QueryPlanFixture.Explain(connection,
            "DELETE FROM symbols WHERE symbol_id = @id;",
            new Dictionary<string, object> { ["@id"] = "sym-1" });
        Assert.Contains(symbolDelete, detail => detail.StartsWith("SEARCH symbols USING", StringComparison.Ordinal));
    }

    private static void AssertSearch(List<string> plan, string table, string index, string constrainedTerm)
    {
        Assert.Contains(plan, detail =>
            detail.StartsWith($"SEARCH {table} USING ", StringComparison.Ordinal) &&
            detail.Contains($"INDEX {index} ({constrainedTerm})", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, detail => detail.StartsWith($"SCAN {table}", StringComparison.Ordinal));
    }

    private static void AssertChildIndexMissing(SqliteConnection connection, string table, string leadingColumn)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_index_list('{table}');";
        var names = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                names.Add(reader.GetString(0));
        foreach (var name in names)
            Assert.NotEqual(leadingColumn, IndexColumns(connection, name)[0]);
    }

    private static string[] IndexColumns(SqliteConnection connection, string index)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_index_info('{index}') ORDER BY seqno;";
        var columns = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(0));
        Assert.NotEmpty(columns);
        return [.. columns];
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    internal static void CreateSeededDatabase(string path, int version)
    {
        using (var connection = TestDatabase.Open(path))
        {
            using var off = connection.CreateCommand();
            off.CommandText = "PRAGMA foreign_keys = OFF;";
            off.ExecuteNonQuery();

            var migrations = typeof(MigrationRunner).Assembly.GetTypes()
                .Where(static type => !type.IsAbstract && typeof(IMigration).IsAssignableFrom(type))
                .Select(static type => (IMigration)Activator.CreateInstance(type)!)
                .Where(migration => migration.Version <= version)
                .OrderBy(static migration => migration.Version)
                .ToList();
            foreach (var migration in migrations)
                migration.Up(connection);

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                VALUES ({version}, '2026-11-22T00:00:00Z', '{migrations[^1].GetType().Name}');

                INSERT INTO workspaces (workspace_id, git_root, solution_path) VALUES ('w', '/repo', '/repo/Test.slnx');
                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10)
                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, selected_at_utc, status, database_schema_version)
                SELECT 's' || n, 'w', printf('2026-01-%02dT00:00:00Z', n), printf('2026-01-%02dT00:00:00Z', n), 'complete', {version}
                FROM s;

                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               p(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM p WHERE m < 20)
                INSERT INTO projects (snapshot_id, name, target_framework, assembly_name)
                SELECT 's' || n, 'proj-' || m, 'net10.0', 'proj-' || m FROM s CROSS JOIN p;

                INSERT INTO project_references (project_id, referenced_project_name)
                SELECT project_id, 'proj-' || ((project_id % 20) + 1) FROM projects;

                WITH RECURSIVE d(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM d WHERE n < 200)
                INSERT INTO documents (document_id, relative_path) SELECT 'doc-' || n, 'src/doc-' || n || '.cs' FROM d;
                WITH RECURSIVE d(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM d WHERE n < 200)
                INSERT INTO document_versions
                    (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                SELECT 'v-' || n, 'doc-' || n, 'hash-' || n, CAST('class C' || n || ' body' AS BLOB), 'utf-8',
                       length(CAST('class C' || n || ' body' AS BLOB)), '[0]', 0, 'source' FROM d;
                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               d(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM d WHERE m < 200)
                INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                SELECT 's' || n, 'v-' || m FROM s CROSS JOIN d;

                WITH RECURSIVE y(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM y WHERE n < 1000)
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                SELECT 'sym-' || n, 'T:C' || n, 'asm', 'Type' FROM y;
                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               y(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM y WHERE m < 1000)
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                SELECT 's' || n, 'sym-' || m, 'global::C' || m, 'global::C' || m, NULL FROM s CROSS JOIN y;

                WITH RECURSIVE y(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM y WHERE n < 1000)
                INSERT INTO declarations (symbol_id, document_version_id, full_start, full_end, is_partial, is_generated)
                SELECT 'sym-' || n, 'v-' || ((n % 200) + 1), n, n + 1, 0, 0 FROM y;
                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10)
                INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT 's' || n, declaration_id FROM s CROSS JOIN declarations;

                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               e(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM e WHERE m < 500)
                INSERT INTO edges
                    (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version,
                     source_document_path, source_start_line, source_start_column, source_end_line, source_end_column,
                     is_cross_generated)
                SELECT 's' || n, 'sym-' || ((m % 1000) + 1), 'sym-' || ((m % 100) + 1),
                       CASE m % 3 WHEN 0 THEN 'Calls' WHEN 1 THEN 'Reads' ELSE 'Inherits' END,
                       'compiler_proved', '1.0.0', 'src/doc-' || ((m % 200) + 1) || '.cs', m, 0, m, 5, 0
                FROM s CROSS JOIN e;

                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               e(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM e WHERE m < 200)
                INSERT INTO diagnostics (snapshot_id, project_name, document_path, severity, id, message)
                SELECT 's' || n, 'proj-' || ((m % 20) + 1), 'src/doc-' || m || '.cs', 'Warning', 'CS0001', 'msg'
                FROM s CROSS JOIN e;

                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               a(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM a WHERE m < 100)
                INSERT INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
                SELECT 's' || n, 'sym-' || m, 'kind-' || ((m % 5) + 1), 'value-' || m,
                       CASE WHEN n = 1 AND m = 1 THEN NULL ELSE 'src/doc-' || m || '.cs' END
                FROM s CROSS JOIN a;

                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               t(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM t WHERE m < 10)
                INSERT INTO snapshot_timings (snapshot_id, step_name, elapsed_ms, created_at_utc)
                SELECT 's' || n, 'step-' || (m % 3), m, '2026-01-01T00:00:00Z' FROM s CROSS JOIN t;
                WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                               t(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM t WHERE m < 10)
                INSERT INTO snapshot_graph_nodes (snapshot_id, node_id)
                SELECT 's' || n, 'node-' || n || '-' || m FROM s CROSS JOIN t;
                """;
            if (version < 60)
            {
                command.CommandText += """
                    WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 10),
                                   y(m) AS (SELECT 1 UNION ALL SELECT m + 1 FROM y WHERE m < 1000)
                    INSERT INTO symbol_target_frameworks (snapshot_id, symbol_id, tfm)
                    SELECT 's' || n, 'sym-' || m, 'net10.0' FROM s CROSS JOIN y;
                    """;
            }
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }
}
