using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class SchemaMigrationRoundTripTests : IDisposable
{
    [Fact]
    public void A14_MigratedSnapshotReportsGeneratedCompletenessFalse()
    {
        const string snapshotId = "00000000000000000000000000000001";
        CreateDatabaseAtVersion(57);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO workspaces (workspace_id, git_root, solution_path) VALUES ('w', '/repo', '/repo/test.sln');
                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, status)
                VALUES (@snapshot, 'w', '2026-01-01', 'complete');
                INSERT INTO documents (document_id, relative_path) VALUES ('A.Designer.cs', 'A.Designer.cs');
                INSERT INTO document_versions (document_version_id, document_id, content_hash, is_generated)
                VALUES ('dv', 'A.Designer.cs', 'hash', 1);
                INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES (@snapshot, 'dv');
                """;
            command.Parameters.AddWithValue("@snapshot", snapshotId);
            command.ExecuteNonQuery();
        }

        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();
        using var store = new SqliteIndexStore(_dbPath);
        store.Open();
        var snapshot = store.LoadLatestSnapshot();
        Assert.NotNull(snapshot);
        Assert.Equal(snapshotId, snapshot.SnapshotId);
        Assert.False(SnapshotManifest.FromStorageManifest(snapshot).Completeness!.GeneratedTreesIncluded);

        using var verify = TestDatabase.OpenReadOnly(_dbPath);
        using var query = verify.CreateCommand();
        query.CommandText = "SELECT * FROM snapshots WHERE snapshot_id = @snapshot;";
        query.Parameters.AddWithValue("@snapshot", snapshotId);
        using (var row = query.ExecuteReader())
        {
            Assert.True(row.Read());
            var columns = Enumerable.Range(0, row.FieldCount).Select(row.GetName);
            Assert.Contains("generated_trees_included", columns);
            Assert.Equal(0L, row.GetInt64(row.GetOrdinal("generated_trees_included")));
        }

        var document = Assert.Single(snapshot.Documents);
        Assert.True(document.IsGenerated);
        Assert.Equal("source", document.Origin);
        query.CommandText = "SELECT origin FROM document_versions WHERE document_version_id = 'dv';";
        Assert.Equal("source", query.ExecuteScalar());
    }

    [Fact]
    public void Migration057_DeduplicatesUserNotesAcrossSnapshots()
    {
        CreateDatabaseAtVersion(56);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO workspaces (workspace_id, git_root, solution_path) VALUES ('w', '/repo', '/repo/test.sln');
                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc) VALUES ('s1', 'w', '2026-01-01'), ('s2', 'w', '2026-01-02');
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES ('sym', 'T:Sym', 'A', 'Type');
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn) VALUES ('s1', 'sym', 'Sym'), ('s2', 'sym', 'Sym');
                INSERT INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
                VALUES ('s1', 'sym', 'note', 'one', NULL), ('s2', 'sym', 'note', 'one', NULL), ('s2', 'sym', 'note', 'two', NULL);
                """;
            command.ExecuteNonQuery();
        }
        new MigrationRunner(_dbPath).RunMigrations();
        Assert.Equal(MigrationRunner.LatestVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
        using var store = new SqliteIndexStore(_dbPath);
        store.Open();
        Assert.Equal(["one", "two"], store.GetAnnotations("s1").Select(a => a.Value).Order());
        Assert.Equal(["one", "two"], store.GetAnnotations("s2").Select(a => a.Value).Order());
        using var verify = TestDatabase.OpenReadOnly(_dbPath);
        using var query = verify.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM annotations WHERE document_path IS NULL;";
        Assert.Equal(0L, (long)query.ExecuteScalar()!);
    }
    [Fact]
    public void RoundTrip_Migration055_AddsExcludedSymbolStorage()
    {
        new MigrationRunner(_dbPath).RunMigrations();
        using var connection = TestDatabase.Open(_dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('projects') WHERE name = 'excluded_documents_fingerprint' AND [notnull] = 0;";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('snapshot_excluded_symbols') WHERE name IN ('snapshot_id', 'project_name', 'symbol_id');";
        Assert.Equal(3L, (long)command.ExecuteScalar()!);
    }

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-schema-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    [Fact]
    public void MigrationList_MatchesTheMigrationFiles_AndLatestVersionIsTheHighest()
    {
        // Oracle: the migration source files on disk (D105), one file Migration_NNN_<Name>.cs for
        // each migration, numbered 1..N without a gap. The registered list, the migration types in
        // the assembly and LatestVersion must all agree with the files.
        var files = Directory.GetFiles(Path.Combine(TestRepoRoot.Find(), "src", "Storage", "Migrations"), "Migration_*.cs")
            .Select(static path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.Ordinal)
            .ToList();
        var fileVersions = files
            .Select(static name => int.Parse(name.AsSpan("Migration_".Length, 3), CultureInfo.InvariantCulture))
            .ToList();

        Assert.Equal(Enumerable.Range(1, files.Count), fileVersions);
        Assert.Equal(fileVersions, MigrationRunner.MigrationVersions.Order());
        Assert.Equal(fileVersions[^1], MigrationRunner.LatestVersion);

        var typeNames = typeof(MigrationRunner).Assembly
            .GetTypes()
            .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
            .Select(static t => t.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal(files, typeNames);
    }

    [Fact]
    public void RoundTrip_AllMigrations_ProducesCurrentSchema()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        var current = runner.GetCurrentSchemaVersion();
        Assert.Equal(MigrationRunner.LatestVersion, current);
    }

    [Fact]
    public void RoundTrip_SnapshotTable_HasStatusColumn()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('snapshots') WHERE name = 'status';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_EdgesTable_HasReceiverTypeConstraints()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pragma_table_info('edges') WHERE name = 'receiver_type_constraints_json';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_AnnotationsTable_HasDocumentPath()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('annotations') WHERE name = 'document_path';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_ProjectsTable_HasCompilationInputColumns()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pragma_table_info('projects') WHERE name IN ('metadata_reference_identities', 'compilation_options_fingerprint');";
        Assert.Equal(2L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_Migration056_AddsOnlyTheSnapshotConfigurationHash()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pragma_table_info('snapshots') WHERE name = 'configuration_hash';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);

        command.CommandText =
            "SELECT COUNT(*) FROM pragma_table_info('projects') WHERE name IN ('analyzer_reference_identities', 'analyzer_config_hashes');";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_ProjectsTable_HasAssemblyNameColumn()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('projects') WHERE name = 'assembly_name';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_Migration035_DeclarationIndexSet()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        // Migration 059 replaced idx_edges_snapshot_id with idx_edges_snapshot_kind.
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_edges_snapshot_kind', 'idx_annotations_snapshot_id');";
        Assert.Equal(2L, (long)command.ExecuteScalar()!);

        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_declarations_doc_version_generated', 'idx_declarations_doc_version', 'idx_declarations_generated', 'idx_declarations_symbol_id', 'idx_snapshot_symbols_snapshot_id', 'idx_snapshot_documents_snapshot_id');";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_Migration036_EdgeIndexSet()
    {
        CreateDatabaseAtVersion(59);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_edges_snapshot_kind', 'idx_edges_snapshot_target', 'ux_edges_relation');";
            Assert.Equal(3L, (long)command.ExecuteScalar()!);
        }

        new MigrationRunner(_dbPath).RunMigrations();
        using var migrated = TestDatabase.OpenReadOnly(_dbPath);
        using var query = migrated.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_edges_snapshot_kind', 'idx_edges_target_kind_source', 'ux_edges_relation');";
        Assert.Equal(3L, (long)query.ExecuteScalar()!);

        query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_edges_snapshot_target', 'idx_edges_source', 'idx_edges_target', 'idx_edges_document');";
        Assert.Equal(0L, (long)query.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_Migration059_QueryIndexSet()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        // Oracle: the P06 decision. Each new index has the table and the column list that the
        // production filter names; the two replaced single-column indexes are gone.
        var expected = new Dictionary<string, (string Table, string[] Columns)>
        {
            ["idx_declarations_document_version"] = ("declarations", ["document_version_id"]),
            ["idx_binding_incompleteness_snapshot_document"] = ("binding_incompleteness", ["snapshot_id", "document_path"]),
            ["idx_edges_snapshot_kind"] = ("edges", ["snapshot_id", "kind"]),
            ["idx_semantic_changes_to_snapshot_symbol"] = ("semantic_changes", ["to_snapshot_id", "symbol_id"])
        };
        foreach (var (name, (table, columns)) in expected)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT tbl_name FROM sqlite_master WHERE type = 'index' AND name = @name;";
            command.Parameters.AddWithValue("@name", name);
            Assert.Equal(table, command.ExecuteScalar());

            command.CommandText = "SELECT name FROM pragma_index_info(@name) ORDER BY seqno;";
            var actual = new List<string>();
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    actual.Add(reader.GetString(0));
            Assert.Equal(columns, actual);
        }

        using var absent = connection.CreateCommand();
        absent.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_edges_snapshot_id', 'idx_semantic_changes_to_snapshot');";
        Assert.Equal(0L, (long)absent.ExecuteScalar()!);
    }

    [Fact]
    public void RoundTrip_Migration037_DocumentVersionsDocumentIdIndex()
    {
        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();

        using var connection = TestDatabase.Open(_dbPath);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT tbl_name FROM sqlite_master WHERE type = 'index' AND name = 'idx_document_versions_document_id';";
        Assert.Equal("document_versions", command.ExecuteScalar());

        command.CommandText = "SELECT name FROM pragma_index_info('idx_document_versions_document_id');";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read())
            columns.Add(reader.GetString(0));
        Assert.Single(columns);
        Assert.Equal("document_id", columns[0]);
    }

    [Fact]
    public void RunMigrations_OnNewerSchema_ThrowsAndAppliesNothing()
    {
        new MigrationRunner(_dbPath).RunMigrations();
        SqliteConnection.ClearAllPools();

        var futureVersion = MigrationRunner.LatestVersion + 1;
        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({futureVersion}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var ex = Assert.Throws<NewerSchemaException>(() => new MigrationRunner(_dbPath).RunMigrations());
        Assert.Equal(SchemaVersionMessages.Newer(_dbPath, futureVersion, MigrationRunner.LatestVersion), ex.Message);
        Assert.Equal(futureVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());

        using var verify = TestDatabase.OpenReadOnly(_dbPath);
        using var countCmd = verify.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM schema_metadata;";
        Assert.Equal((long)futureVersion, (long)countCmd.ExecuteScalar()!);
    }

    [Fact]
    public void ForwardMigration_FromV1Schema_PreservesSeededData()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-e4-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                new Migration_001_InitialSchema().Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (1, '2025-01-01T00:00:00.0000000Z', 'Migration_001_InitialSchema');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws-e4', '/repo/e4', '/repo/e4/E4.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('snap-e4', 'ws-e4', '2025-01-01T00:00:00.0000000Z', '10.0.100', 1, 1);

                    INSERT INTO documents (document_id, relative_path)
                    VALUES ('doc-e4', 'src/E4Project/E4.cs');

                    INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count)
                    VALUES ('dv-e4', 'doc-e4', 'abc123', X'010203', 'utf-8', 3);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            var finalVersion = new MigrationRunner(dbPath).GetCurrentSchemaVersion();
            Assert.Equal(MigrationRunner.LatestVersion, finalVersion);

            using var store = new SqliteIndexStore(dbPath);
            store.Open();

            var snapshot = store.LoadLatestSnapshot("ws-e4");
            Assert.NotNull(snapshot);
            Assert.Equal("snap-e4", snapshot.SnapshotId);
            Assert.Equal("ws-e4", snapshot.WorkspaceId);
            Assert.Equal("/repo/e4", snapshot.GitRoot);

            var symbols = store.GetSymbolIdsInSnapshot("snap-e4");
            Assert.NotNull(symbols);
            Assert.Empty(symbols);

            var edges = store.GetEdges("snap-e4");
            Assert.NotNull(edges);
            Assert.Empty(edges);

            store.Close();
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV1Schema_RecomposesReferencedDocumentVersionId()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-e4-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                new Migration_001_InitialSchema().Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (1, '2025-01-01T00:00:00.0000000Z', 'Migration_001_InitialSchema');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws-e4', '/repo/e4', '/repo/e4/E4.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('snap-e4', 'ws-e4', '2025-01-01T00:00:00.0000000Z', '10.0.100', 1, 1);

                    INSERT INTO documents (document_id, relative_path)
                    VALUES ('doc-e4', 'src/E4Project/E4.cs');

                    INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count)
                    VALUES ('dv-e4', 'doc-e4', 'abc123', X'010203', 'utf-8', 3);

                    INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                    VALUES ('snap-e4', 'dv-e4');
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            var finalVersion = new MigrationRunner(dbPath).GetCurrentSchemaVersion();
            Assert.Equal(MigrationRunner.LatestVersion, finalVersion);

            using var verify = TestDatabase.OpenReadOnly(dbPath);

            using var childCommand = verify.CreateCommand();
            childCommand.CommandText = "SELECT document_version_id FROM snapshot_documents WHERE snapshot_id = 'snap-e4';";
            Assert.Equal("doc-e4:abc123", childCommand.ExecuteScalar());

            using var parentCommand = verify.CreateCommand();
            parentCommand.CommandText = "SELECT document_version_id FROM document_versions WHERE document_id = 'doc-e4';";
            Assert.Equal("doc-e4:abc123", parentCommand.ExecuteScalar());
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void RunMigrations_ThrowsAndRollsBack_WhenTheLastMigrationLeavesAForeignKeyViolation()
    {
        var previousVersion = MigrationRunner.LatestVersion - 1;
        CreateDatabaseAtVersion(previousVersion);

        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES ('no-such-snapshot', 'no-such-version');
                """;
            command.ExecuteNonQuery();
        }
        var schemaBefore = ReadSchema();

        var ex = Assert.Throws<InvalidOperationException>(() => new MigrationRunner(_dbPath).RunMigrations());
        Assert.Contains("snapshot_documents", ex.Message);
        Assert.Equal(previousVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
        // The rollback also undoes the schema change of the last migration.
        Assert.Equal(schemaBefore, ReadSchema());
        return;

        List<(string Type, string Name, string? Sql)> ReadSchema()
        {
            using var connection = TestDatabase.OpenReadOnly(_dbPath);
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;";
            var rows = new List<(string, string, string?)>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            return rows;
        }
    }

    [Fact]
    public void ForwardMigration_FromV37_LinksDeclarationsToTheSnapshotsThatShowThem()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v37-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo37 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 37)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo37)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (37, '2025-01-01T00:00:00.0000000Z', 'Migration_037_DocumentVersionsDocumentIdIndex');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 37, 6),
                           ('s2', 'ws1', '2025-01-02T00:00:00.0000000Z', '10.0.100', 37, 6);

                    INSERT INTO documents (document_id, relative_path)
                    VALUES ('doc1', 'src/A.cs'), ('doc2', 'src/B.cs');

                    INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count)
                    VALUES ('dv1', 'doc1', 'h1', X'01', 'utf-8', 1),
                           ('dv2', 'doc2', 'h2', X'02', 'utf-8', 1);

                    INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                    VALUES ('s1', 'dv1'), ('s2', 'dv1'), ('s2', 'dv2');

                    INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                    VALUES ('a', 'T:N.A', 'Asm', 'Class'),
                           ('b', 'T:N.B', 'Asm', 'Class'),
                           ('c', 'T:N.C', 'Asm', 'Class'),
                           ('z', 'T:N.Z', 'Asm', 'Class');

                    INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn)
                    VALUES ('s1', 'a', 'global::N.A'),
                           ('s2', 'b', 'global::N.B'),
                           ('s2', 'c', 'global::N.C');

                    INSERT INTO declarations (declaration_id, symbol_id, document_version_id, full_start, full_end)
                    VALUES (1, 'a', 'dv1', 0, 10),
                           (2, 'b', 'dv1', 0, 10),
                           (3, 'c', 'dv2', 0, 10),
                           (4, 'z', 'dv2', 0, 10);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var query = verify.CreateCommand();
            query.CommandText = "SELECT snapshot_id, declaration_id FROM snapshot_declarations ORDER BY snapshot_id, declaration_id;";
            var links = new List<(string SnapshotId, long DeclarationId)>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
                links.Add((reader.GetString(0), reader.GetInt64(1)));

            Assert.Equal(
                new (string, long)[] { ("s1", 1), ("s2", 2), ("s2", 3) },
                links);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV37_BackfillsDocumentIsGenerated()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v37-gen-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo37 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 37)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo37)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (37, '2025-01-01T00:00:00.0000000Z', 'Migration_037_DocumentVersionsDocumentIdIndex');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 37, 6);

                    INSERT INTO documents (document_id, relative_path)
                    VALUES ('doc1', 'src/Normal.cs'),
                           ('doc2', 'src/HeaderGen.cs'),
                           ('doc3', 'src/Empty.g.cs'),
                           ('doc4', 'src/Temporary_GeneratedFileX.cs');

                    INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count)
                    VALUES ('dv1', 'doc1', 'h1', X'01', 'utf-8', 1),
                           ('dv2', 'doc2', 'h2', X'02', 'utf-8', 1),
                           ('dv3', 'doc3', 'h3', X'03', 'utf-8', 1),
                           ('dv4', 'doc4', 'h4', X'04', 'utf-8', 1);

                    INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                    VALUES ('s1', 'dv1'), ('s1', 'dv2'), ('s1', 'dv3'), ('s1', 'dv4');

                    INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                    VALUES ('sym1', 'T:N.Normal', 'Asm', 'Class'),
                           ('sym2', 'T:N.HeaderGen', 'Asm', 'Class');

                    INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn)
                    VALUES ('s1', 'sym1', 'global::N.Normal'),
                           ('s1', 'sym2', 'global::N.HeaderGen');

                    INSERT INTO declarations (declaration_id, symbol_id, document_version_id, full_start, full_end, is_generated)
                    VALUES (1, 'sym1', 'dv1', 0, 10, 0),
                           (2, 'sym2', 'dv2', 0, 10, 1);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            var runner = new MigrationRunner(dbPath);
            runner.RunMigrations();
            Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var query = verify.CreateCommand();
            query.CommandText = """
                SELECT dv.document_version_id, dv.is_generated
                FROM document_versions dv
                ORDER BY dv.document_version_id;
                """;
            var flags = new List<(string Id, int IsGenerated)>();
            using (var reader = query.ExecuteReader())
            {
                while (reader.Read())
                    flags.Add((reader.GetString(0), reader.GetInt32(1)));
            }

            Assert.Equal(
                new (string, int)[] { ("dv1", 0), ("dv2", 1), ("dv3", 1), ("dv4", 0) },
                flags);

            using var idxQuery = verify.CreateCommand();
            idxQuery.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_document_versions_generated';";
            Assert.Equal(1L, (long)idxQuery.ExecuteScalar()!);

            idxQuery.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_declarations_doc_version_generated';";
            Assert.Equal(0L, (long)idxQuery.ExecuteScalar()!);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV38_DropsTheWriteOnlyColumnsAndTables()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v38-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo38 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 38)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo38)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (38, '2025-01-01T00:00:00.0000000Z', 'Migration_038_SnapshotDeclarations');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 38, 6);

                    INSERT INTO documents (document_id, relative_path, last_changed_snapshot_id)
                    VALUES ('doc1', 'src/A.cs', 's1');

                    INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind, metadata_json, fqn)
                    VALUES ('sym1', 'T:N.A', 'Asm', 'NamedType', '{"access":"public"}', 'global::N.A');

                    INSERT INTO graph_nodes (node_id, node_kind)
                    VALUES ('route://GET /items', 'Route');

                    INSERT INTO snapshot_graph_nodes (snapshot_id, node_id)
                    VALUES ('s1', 'route://GET /items');
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            using var verify = TestDatabase.OpenReadOnly(dbPath);

            var docCols = new List<string>();
            using (var cmd = verify.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM pragma_table_info('documents') ORDER BY cid;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) docCols.Add(r.GetString(0));
            }
            Assert.DoesNotContain("last_changed_snapshot_id", docCols);
            Assert.Equal(["document_id", "relative_path"], docCols);

            var symCols = new List<string>();
            using (var cmd = verify.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM pragma_table_info('symbols') ORDER BY cid;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) symCols.Add(r.GetString(0));
            }
            Assert.DoesNotContain("fqn", symCols);
            Assert.DoesNotContain("metadata_json", symCols);
            Assert.Equal(["symbol_id", "doc_comment_id", "assembly_identity", "kind"], symCols);

            using (var cmd = verify.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('graph_nodes', 'partial_declarations', 'idx_symbols_fqn');";
                Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
            }

            using (var cmd = verify.CreateCommand())
            {
                cmd.CommandText = "SELECT relative_path FROM documents WHERE document_id = 'doc1';";
                Assert.Equal("src/A.cs", cmd.ExecuteScalar());
            }

            using (var cmd = verify.CreateCommand())
            {
                cmd.CommandText = "SELECT doc_comment_id || '|' || assembly_identity || '|' || kind FROM symbols WHERE symbol_id = 'sym1';";
                Assert.Equal("T:N.A|Asm|NamedType", cmd.ExecuteScalar());
            }

            using (var cmd = verify.CreateCommand())
            {
                cmd.CommandText = "SELECT node_id FROM snapshot_graph_nodes WHERE snapshot_id = 's1';";
                Assert.Equal("route://GET /items", cmd.ExecuteScalar());
            }
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV39_BackfillsOneSiteForEachLocatedEdge()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v39-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo39 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 39)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo39)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (39, '2025-01-01T00:00:00.0000000Z', 'Migration_039_DropWriteOnlyColumns');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 39, 6);

                    INSERT INTO edges (edge_id, snapshot_id, source_symbol_id, target_symbol_id, kind, provenance,
                                       source_document_path, source_start_line, source_start_column, source_end_line, source_end_column)
                    VALUES (1, 's1', 'src1', 'tgt1', 'Calls', 'compiler_proved', 'a.cs', 1, 2, 1, 10),
                           (2, 's1', 'src2', 'tgt2', 'Calls', 'compiler_proved', 'b.cs', 3, 4, 3, 12),
                           (3, 's1', 'src3', 'tgt3', 'Declares', 'compiler_proved', NULL, NULL, NULL, NULL, NULL);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var query = verify.CreateCommand();
            query.CommandText = """
                SELECT edge_id, document_path, start_line, start_column, end_line, end_column
                FROM edge_sites
                ORDER BY edge_id, document_path, start_line, start_column, end_line, end_column;
                """;
            var rows = new List<(long EdgeId, string Doc, int Sl, int Sc, int El, int Ec)>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)));

            Assert.Equal(
                new (long, string, int, int, int, int)[]
                {
                    (1, "a.cs", 1, 2, 1, 10),
                    (2, "b.cs", 3, 4, 3, 12)
                },
                rows);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV40_SetsSelectedAtToBuiltAt()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v40-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo40 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 40)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo40)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (40, '2026-02-01T00:00:00.0000000Z', 'Migration_040_EdgeSites');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2026-01-01T00:00:00.0000000Z', '10.0.100', 40, 6),
                           ('s2', 'ws1', '2026-02-01T00:00:00.0000000Z', '10.0.100', 40, 6);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var query = verify.CreateCommand();
            query.CommandText = "SELECT snapshot_id, built_at_utc, selected_at_utc FROM snapshots ORDER BY snapshot_id;";
            var rows = new List<(string Id, string BuiltAt, string? SelectedAt)>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));

            Assert.Equal(2, rows.Count);
            Assert.Equal("s1", rows[0].Id);
            Assert.Equal("2026-01-01T00:00:00.0000000Z", rows[0].BuiltAt);
            Assert.Equal(rows[0].BuiltAt, rows[0].SelectedAt);
            Assert.Equal("s2", rows[1].Id);
            Assert.Equal("2026-02-01T00:00:00.0000000Z", rows[1].BuiltAt);
            Assert.Equal(rows[1].BuiltAt, rows[1].SelectedAt);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV41_MarksExistingSnapshotsIncremental()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v41-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo41 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 41)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo41)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (41, '2026-02-01T00:00:00.0000000Z', 'Migration_041_SnapshotSelectedAt');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, selected_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2026-01-01T00:00:00.0000000Z', '2026-01-01T00:00:00.0000000Z', '10.0.100', 41, 6),
                           ('s2', 'ws1', '2026-02-01T00:00:00.0000000Z', '2026-02-01T00:00:00.0000000Z', '10.0.100', 41, 6);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            new MigrationRunner(dbPath).RunMigrations();

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var query = verify.CreateCommand();
            query.CommandText = "SELECT snapshot_id, build_strategy FROM snapshots ORDER BY snapshot_id;";
            var rows = new List<(string Id, string Strategy)>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1)));

            Assert.Equal(
                new (string, string)[] { ("s1", "incremental"), ("s2", "incremental") },
                rows);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void ForwardMigration_FromV42_DeletesDuplicateExtractorAnnotationsAndKeepsUserAnnotations()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v42-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo42 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 42)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo42)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (42, '2026-02-01T00:00:00.0000000Z', 'Migration_042_SnapshotBuildStrategy');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, selected_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s', 'ws1', '2026-01-01T00:00:00.0000000Z', '2026-01-01T00:00:00.0000000Z', '10.0.100', 42, 6),
                           ('t', 'ws1', '2026-02-01T00:00:00.0000000Z', '2026-02-01T00:00:00.0000000Z', '10.0.100', 42, 6);

                    INSERT INTO annotations (annotation_id, snapshot_id, symbol_id, kind, value, document_path)
                    VALUES (1, 's', 'Y', 'k', 'v', 'a.cs'),
                           (2, 's', 'Y', 'k', 'v', 'a.cs'),
                           (3, 's', 'Y', 'k', 'v', 'a.cs'),
                           (4, 's', 'Y', 'k', 'v', NULL),
                           (5, 's', 'Y', 'k', 'v', NULL),
                           (6, 's', 'Y', 'k', 'v', 'b.cs'),
                           (7, 't', 'Y', 'k', 'v', 'a.cs');
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            var runner = new MigrationRunner(dbPath);
            runner.RunMigrations();
            Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var idsCmd = verify.CreateCommand();
            idsCmd.CommandText = "SELECT annotation_id FROM annotations ORDER BY annotation_id;";
            var remainingIds = new List<long>();
            using (var reader = idsCmd.ExecuteReader())
                while (reader.Read())
                    remainingIds.Add(reader.GetInt64(0));

            Assert.Equal(new long[] { 1, 6, 7 }, remainingIds);
            using var userCmd = verify.CreateCommand();
            userCmd.CommandText = "SELECT COUNT(*) FROM workspace_annotations WHERE workspace_id = 'ws1' AND symbol_id = 'Y' AND kind = 'k' AND value = 'v';";
            Assert.Equal(1L, (long)userCmd.ExecuteScalar()!);

            using var idxCmd = verify.CreateCommand();
            idxCmd.CommandText = "SELECT \"unique\", partial FROM pragma_index_list('annotations') WHERE name = 'idx_annotations_extractor_fact';";
            using var idxReader = idxCmd.ExecuteReader();
            Assert.True(idxReader.Read());
            Assert.Equal(1L, idxReader.GetInt64(0));
            Assert.Equal(0L, idxReader.GetInt64(1));
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void RoundTrip_Migration045_ProjectInternalsVisibleTo()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v37-ivt-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo37 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 37)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo37)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (37, '2025-01-01T00:00:00.0000000Z', 'Migration_037_DocumentVersionsDocumentIdIndex');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 37, 6);

                    INSERT INTO projects (snapshot_id, name, assembly_name, target_framework)
                    VALUES ('s1', 'App', 'App', 'net10.0');
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            var runner = new MigrationRunner(dbPath);
            runner.RunMigrations();
            Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using var colCmd = verify.CreateCommand();
            colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('projects') WHERE name = 'internals_visible_to';";
            Assert.Equal(1L, (long)colCmd.ExecuteScalar()!);

            using var rowCmd = verify.CreateCommand();
            rowCmd.CommandText = "SELECT internals_visible_to FROM projects WHERE snapshot_id = 's1' AND name = 'App';";
            Assert.Equal(DBNull.Value, rowCmd.ExecuteScalar());

            var facts = ProjectFacts.Load(verify, "s1");
            Assert.False(facts.GrantsInternalsOutsideSnapshot("App"));
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void RoundTrip_Migration046_ProjectFilePath()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v37-projpath-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo37 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 37)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo37)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (37, '2025-01-01T00:00:00.0000000Z', 'Migration_037_DocumentVersionsDocumentIdIndex');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 37, 6);

                    INSERT INTO projects (snapshot_id, name, assembly_name, target_framework)
                    VALUES ('s1', 'App', 'App', 'net10.0');
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            var runner = new MigrationRunner(dbPath);
            runner.RunMigrations();
            Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

            using (var verify = TestDatabase.OpenReadOnly(dbPath))
            {
                using var colCmd = verify.CreateCommand();
                colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('projects') WHERE name = 'project_path';";
                Assert.Equal(1L, (long)colCmd.ExecuteScalar()!);

                using var rowCmd = verify.CreateCommand();
                rowCmd.CommandText = "SELECT project_path FROM projects WHERE snapshot_id = 's1' AND name = 'App';";
                Assert.Equal(DBNull.Value, rowCmd.ExecuteScalar());
            }

            using var store = new SqliteIndexStore(dbPath);
            store.Open();
            try
            {
                var row = store.LoadSnapshotMetadata("s1");
                Assert.NotNull(row);
                var project = Assert.Single(row!.Projects);
                Assert.Null(project.ProjectPath);
            }
            finally
            {
                store.Close();
            }
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void RoundTrip_Migration047_SnapshotSymbolBareFqn()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v37-barefqn-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo37 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 37)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo37)
                    migration.Up(connection);

                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (37, '2025-01-01T00:00:00.0000000Z', 'Migration_037_DocumentVersionsDocumentIdIndex');

                    INSERT INTO workspaces (workspace_id, git_root, solution_path)
                    VALUES ('ws1', '/repo', '/repo/Test.slnx');

                    INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, sdk_version, database_schema_version, output_schema_version)
                    VALUES ('s1', 'ws1', '2025-01-01T00:00:00.0000000Z', '10.0.100', 37, 6);

                    INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES
                        ('M:Ns.Repo`1.Add(`0)|Asm', 'M:Ns.Repo`1.Add(`0)', 'Asm', 'Method'),
                        ('T:Ns.Plain|Asm', 'T:Ns.Plain', 'Asm', 'NamedType'),
                        ('T:Ns.NullFqn|Asm', 'T:Ns.NullFqn', 'Asm', 'NamedType');

                    INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn) VALUES
                        ('s1', 'M:Ns.Repo`1.Add(`0)|Asm', 'global::Ns.Repo<T>.Add'),
                        ('s1', 'T:Ns.Plain|Asm', 'global::Ns.Plain'),
                        ('s1', 'T:Ns.NullFqn|Asm', NULL);
                    """;
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            var runner = new MigrationRunner(dbPath);
            runner.RunMigrations();
            Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

            using var verify = TestDatabase.OpenReadOnly(dbPath);
            using (var colCmd = verify.CreateCommand())
            {
                colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('snapshot_symbols') WHERE name = 'bare_fqn';";
                Assert.Equal(1L, (long)colCmd.ExecuteScalar()!);
            }

            using (var idxCmd = verify.CreateCommand())
            {
                idxCmd.CommandText = "SELECT name FROM pragma_index_list('snapshot_symbols');";
                var indexes = new HashSet<string>(StringComparer.Ordinal);
                using var reader = idxCmd.ExecuteReader();
                while (reader.Read())
                    indexes.Add(reader.GetString(0));
                Assert.Contains("idx_snapshot_symbols_bare_fqn", indexes);
                Assert.Contains("idx_snapshot_symbols_fqn", indexes);
            }

            var bareFqns = new Dictionary<string, object?>(StringComparer.Ordinal);
            using (var rowCmd = verify.CreateCommand())
            {
                rowCmd.CommandText = "SELECT symbol_id, bare_fqn FROM snapshot_symbols WHERE snapshot_id = 's1';";
                using var reader = rowCmd.ExecuteReader();
                while (reader.Read())
                    bareFqns[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            Assert.Equal("global::Ns.Repo.Add", bareFqns["M:Ns.Repo`1.Add(`0)|Asm"]);
            Assert.Equal("global::Ns.Plain", bareFqns["T:Ns.Plain|Asm"]);
            Assert.Null(bareFqns["T:Ns.NullFqn|Asm"]);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void RoundTrip_Migration048_RecomputesLineStartsAndKeepsImmutabilityTrigger()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-v37-linestarts-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = TestDatabase.Open(dbPath))
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                pragmaCmd.ExecuteNonQuery();

                var migrationsTo37 = typeof(MigrationRunner).Assembly
                    .GetTypes()
                    .Where(static t => !t.IsAbstract && typeof(IMigration).IsAssignableFrom(t))
                    .Select(static t => (IMigration)Activator.CreateInstance(t)!)
                    .Where(static m => m.Version <= 37)
                    .OrderBy(static m => m.Version)
                    .ToList();

                foreach (var migration in migrationsTo37)
                    migration.Up(connection);

                var bytes = System.Text.Encoding.UTF8.GetBytes("a\rb\n");
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                    VALUES (37, '2025-01-01T00:00:00.0000000Z', 'Migration_037_DocumentVersionsDocumentIdIndex');

                    INSERT INTO documents (document_id, relative_path)
                    VALUES ('d1', 'src/Cr.cs');

                    INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts)
                    VALUES ('dv1', 'd1', 'h1', @content, 'utf-8', @byteCount, '[0]');
                    """;
                command.Parameters.AddWithValue("@content", bytes);
                command.Parameters.AddWithValue("@byteCount", bytes.Length);
                command.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();

            var runner = new MigrationRunner(dbPath);
            runner.RunMigrations();
            Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

            using var verify = TestDatabase.Open(dbPath);
            using (var readCmd = verify.CreateCommand())
            {
                readCmd.CommandText = "SELECT line_starts FROM document_versions WHERE document_version_id = 'dv1';";
                Assert.Equal("[0,2,4]", (string?)readCmd.ExecuteScalar());
            }

            using (var contentCmd = verify.CreateCommand())
            {
                contentCmd.CommandText = "UPDATE document_versions SET content = X'61' WHERE document_version_id = 'dv1';";
                var ex = Assert.Throws<SqliteException>(() => contentCmd.ExecuteNonQuery());
                Assert.Contains("document_versions is immutable", ex.Message, StringComparison.Ordinal);
            }

            using (var genCmd = verify.CreateCommand())
            {
                genCmd.CommandText = "UPDATE document_versions SET is_generated = 1 WHERE document_version_id = 'dv1';";
                Assert.Equal(1, genCmd.ExecuteNonQuery());
            }
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    [Fact]
    public void RoundTrip_Migration049_IndexesSiteDocumentsAndKeepsExistingSites()
    {
        CreateDatabaseAtVersion(48);
        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO workspaces (workspace_id, git_root, solution_path)
                VALUES ('w1', '/repo', '/repo/Test.slnx');

                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc)
                VALUES ('s1', 'w1', '2026-11-21T00:00:00Z');

                INSERT INTO edges (edge_id, snapshot_id, source_symbol_id, target_symbol_id, kind, source_document_path,
                                   source_start_line, source_start_column, source_end_line, source_end_column)
                VALUES (1, 's1', 'src', 'tgt', 'Calls', 'a.cs', 1, 0, 1, 5);

                INSERT INTO edge_sites (edge_id, document_path, start_line, start_column, end_line, end_column)
                VALUES (1, 'a.cs', 1, 0, 1, 5), (1, 'b.cs', 2, 3, 4, 6);
                """;
            command.ExecuteNonQuery();
        }

        var runner = new MigrationRunner(_dbPath);
        Assert.Equal(48, runner.GetCurrentSchemaVersion());
        runner.RunMigrations();
        Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

        using var verify = TestDatabase.OpenReadOnly(_dbPath);
        using var query = verify.CreateCommand();
        query.CommandText = "SELECT name FROM pragma_index_info('idx_edge_sites_document') ORDER BY seqno;";
        using (var columns = query.ExecuteReader())
        {
            Assert.True(columns.Read());
            Assert.Equal("document_path", columns.GetString(0));
            Assert.False(columns.Read());
        }

        query.CommandText = """
            SELECT e.source_document_path, s.document_path, s.start_line, s.start_column, s.end_line, s.end_column
            FROM edges e JOIN edge_sites s ON s.edge_id = e.edge_id
            WHERE e.snapshot_id = 's1' AND e.source_symbol_id = 'src' AND e.target_symbol_id = 'tgt' AND e.kind = 'Calls'
            ORDER BY s.document_path;
            """;
        using var sites = query.ExecuteReader();
        var rows = new List<(string Primary, string Site, int StartLine, int StartColumn, int EndLine, int EndColumn)>();
        while (sites.Read())
            rows.Add((sites.GetString(0), sites.GetString(1), sites.GetInt32(2), sites.GetInt32(3), sites.GetInt32(4), sites.GetInt32(5)));
        Assert.Equal([("a.cs", "a.cs", 1, 0, 1, 5), ("a.cs", "b.cs", 2, 3, 4, 6)], rows);
    }

    [Fact]
    public void RoundTrip_Migration050_GivesEachSiteTheEvidenceOfItsEdge()
    {
        CreateDatabaseAtVersion(49);
        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO workspaces (workspace_id, git_root, solution_path)
                VALUES ('w1', '/repo', '/repo/Test.slnx');

                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc)
                VALUES ('s1', 'w1', '2026-11-22T00:00:00Z');

                INSERT INTO edges (edge_id, snapshot_id, source_symbol_id, target_symbol_id, kind,
                                   provenance, extractor_version, is_cross_generated)
                VALUES (1, 's1', 'src', 'tgt', 'Calls', 'framework_derived', 'fw-1', 1),
                       (2, 's1', 'src', 'other', 'Calls', NULL, NULL, 0);

                INSERT INTO edge_sites (edge_id, document_path, start_line, start_column, end_line, end_column)
                VALUES (1, 'a.cs', 1, 0, 1, 5), (1, 'b.cs', 2, 0, 2, 5), (2, 'c.cs', 3, 0, 3, 5);
                """;
            command.ExecuteNonQuery();
        }

        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();
        Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

        using var verify = TestDatabase.Open(_dbPath);
        using var query = verify.CreateCommand();
        query.CommandText = """
            SELECT edge_id, document_path, provenance, extractor_version, is_cross_generated
            FROM edge_sites ORDER BY edge_id, document_path;
            """;
        var rows = new List<(long, string, string, string, bool)>();
        using (var sites = query.ExecuteReader())
        {
            while (sites.Read())
                rows.Add((sites.GetInt64(0), sites.GetString(1), sites.GetString(2), sites.GetString(3), sites.GetBoolean(4)));
        }

        Assert.Equal([(1L, "a.cs", "framework_derived", "fw-1", true),
            (1L, "b.cs", "framework_derived", "fw-1", true), (2L, "c.cs", "", "", false)], rows);
        Assert.Equal(["document_path"], ReadColumns("SELECT name FROM pragma_index_info('idx_edge_sites_document') ORDER BY seqno;"));
        Assert.Equal(["edge_id", "provenance", "document_path", "start_line", "start_column", "end_line", "end_column"],
            ReadColumns("SELECT name FROM pragma_table_info('edge_sites') WHERE pk > 0 ORDER BY pk;"));

        query.CommandText = """
            INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column,
                                    extractor_version, is_cross_generated)
            VALUES (1, 'convention', 'a.cs', 1, 0, 1, 5, 'cv-1', 0);
            """;
        Assert.Equal(1, query.ExecuteNonQuery());

        query.CommandText = "PRAGMA foreign_keys = ON;";
        query.ExecuteNonQuery();
        query.CommandText = "DELETE FROM edges WHERE edge_id = 1;";
        query.ExecuteNonQuery();
        query.CommandText = "SELECT edge_id FROM edge_sites;";
        using var remaining = query.ExecuteReader();
        Assert.True(remaining.Read());
        Assert.Equal(2, remaining.GetInt64(0));
        Assert.False(remaining.Read());
        return;

        List<string> ReadColumns(string sql)
        {
            query.CommandText = sql;
            var columns = new List<string>();
            using var reader = query.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(0));
            return columns;
        }
    }

    [Fact]
    public void RoundTrip_From50_PreservesDeclarationLinksAndRebuildsSymbolSearch()
    {
        CreateDatabaseAtVersion(50);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO workspaces (workspace_id, git_root, solution_path)
                VALUES ('w1', '/repo', '/repo/Test.slnx');

                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc)
                VALUES ('s1', 'w1', '2026-11-22T00:00:00Z'), ('s2', 'w1', '2026-11-23T00:00:00Z');

                INSERT INTO projects (snapshot_id, name, assembly_name, target_framework, metadata_reference_identities)
                VALUES ('s1', 'App.Tests', 'Checks', 'net10.0', '["xunit.core, Version=2.0.0.0"]');

                INSERT INTO documents (document_id, relative_path) VALUES ('doc', 'src/A.cs');
                INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count)
                VALUES ('dv', 'doc', 'hash', X'313233343536', 'utf-8', 6);
                INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES ('s1', 'dv'), ('s2', 'dv');

                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES ('T:Core.XMLParser|App', 'T:Core.XMLParser', 'App', 'Type'),
                       ('T:Core.XMLParser|Checks', 'T:Core.XMLParser', 'Checks', 'Type'),
                       ('N:Core.XMLParser|App', 'N:Core.XMLParser', 'App', 'Namespace');
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn)
                SELECT 's1', symbol_id, 'global::Core.XMLParser' FROM symbols;
                INSERT INTO declarations (declaration_id, symbol_id, document_version_id, full_start, full_end)
                VALUES (1, 'T:Core.XMLParser|App', 'dv', 0, 3);
                INSERT INTO snapshot_declarations (snapshot_id, declaration_id) VALUES ('s1', 1);
                INSERT INTO symbol_fts (symbol_id, fqn, doc_comment_id, kind, snapshot_id)
                SELECT s.symbol_id, ss.fqn, s.doc_comment_id, s.kind, ss.snapshot_id
                FROM snapshot_symbols ss JOIN symbols s USING(symbol_id);
                """;
            command.ExecuteNonQuery();
        }

        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();
        Assert.Equal(MigrationRunner.LatestVersion, runner.GetCurrentSchemaVersion());

        using var store = new SqliteIndexStore(_dbPath);
        store.Open();
        var results = store.SearchSymbolsPage("XML Par", "s1", 10, false, null, null);
        Assert.Equal(["T:Core.XMLParser|App", "N:Core.XMLParser|App", "T:Core.XMLParser|Checks"],
            results.Items.Select(item => item.SymbolId).ToArray());

        var alternate = new SymbolDeclaration
        {
            SymbolId = new SymbolId("T:Core.XMLParser", "App", "global::Core.XMLParser"),
            Kind = IndexedSymbolKind.Type,
            DocumentVersionId = "dv",
            FullSpan = new DeclarationSpan(3, 6),
            SignatureSpan = new DeclarationSpan(3, 6),
            BodySpan = new DeclarationSpan(null, null),
            NameSpan = new DeclarationSpan(3, 6)
        };
        store.SaveDeclarations("s2", [alternate, alternate]);
        Assert.Equal("123", store.GetSymbolSource(alternate.SymbolId.Value, "s1", ViewKind.Declaration));
        Assert.Equal("456", store.GetSymbolSource(alternate.SymbolId.Value, "s2", ViewKind.Declaration));
        Assert.Equal(1, store.GetSymbolInfo(alternate.SymbolId.Value, "s1")!.DeclarationCount);
        Assert.Equal(1, store.GetSymbolInfo(alternate.SymbolId.Value, "s2")!.DeclarationCount);
    }

    [Fact]
    public void AllKeptFacts_PreserveOrderedTypedRowsAndRetireOnlyTheFrameworkMap()
    {
        Storage60PlanTests.CreateSeededDatabase(_dbPath, 59);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, selected_at_utc, status, failure_reason_code, payload_pruned, database_schema_version)
                VALUES ('s-failed', 'w', '2026-02-01T00:00:00Z', '2026-02-02T00:00:00Z', 'failed', 'index_failed', 0, 59),
                       ('s-progress', 'w', '2026-02-03T00:00:00Z', '2026-02-04T00:00:00Z', 'in_progress', NULL, 0, 59);
                INSERT INTO project_references (project_id, referenced_project_name)
                SELECT project_id, 'proj-extra' FROM projects WHERE project_id <= 3;
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
                SELECT edge_id, provenance, source_document_path, source_start_line, source_start_column, source_end_line, source_end_column, extractor_version, is_cross_generated
                FROM edges WHERE edge_id <= 50;
                INSERT INTO binding_incompleteness (snapshot_id, project_name, document_path, reason, occurrence_count, extractor_version)
                VALUES ('s1', 'proj-1', 'src/doc-1.cs', 'compiler_error', 2, '1.0.0');
                INSERT INTO snapshot_excluded_symbols (snapshot_id, project_name, symbol_id)
                VALUES ('s1', 'proj-1', 'sym-excluded');
                INSERT INTO snapshot_build_inputs (snapshot_id, normalized_path, sha256)
                VALUES ('s1', 'src/doc-1.cs', 'abc');
                INSERT INTO snapshot_metrics (snapshot_id, metric_name, value)
                VALUES ('s1', 'peak_working_set_bytes', 123456);
                INSERT INTO snapshot_pins (workspace_id, pinned_snapshot_id, pinned_at_utc, previous_pinned_snapshot_id)
                VALUES ('w', 's1', '2026-01-05T00:00:00Z', 's2');
                INSERT INTO workspace_annotations (workspace_id, symbol_id, kind, value)
                VALUES ('w', 'sym-1', 'note', 'user note');
                INSERT INTO semantic_changes (from_snapshot_id, to_snapshot_id, change_type, symbol_id, detail_json, created_at_utc)
                VALUES ('s1', 's2', 'symbol_changed', 'sym-1', NULL, '2026-01-01T00:00:00Z');
                INSERT INTO source_fts (snapshot_id, document_path, content)
                SELECT 's1', relative_path, 'class C body' FROM documents WHERE document_id = 'doc-1';
                INSERT INTO symbol_fts (snapshot_id, symbol_id, fqn, doc_comment_id, kind, simple_name, name_tokens, container_tokens, kind_rank, is_test)
                VALUES ('s1', 'sym-1', 'global::C1', NULL, 'Type', 'C1', 'c1', 'global', 0, 0);
                INSERT INTO extractors (name, version) VALUES ('probe-extractor', '1.0.0');
                """;
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var beforeData = DumpData(_dbPath, skipTables: ["symbol_target_frameworks", "schema_metadata"]);
        var beforeSchema = SchemaObjects(_dbPath);
        Assert.NotEmpty(beforeData);

        var runner = new MigrationRunner(_dbPath);
        runner.RunMigrations();
        Assert.Equal(62, runner.GetCurrentSchemaVersion());

        var afterData = DumpData(_dbPath, skipTables: ["symbol_target_frameworks", "schema_metadata"]);
        Assert.Equal(beforeData.Keys.Order(StringComparer.Ordinal), afterData.Keys.Order(StringComparer.Ordinal));
        foreach (var table in beforeData.Keys)
            Assert.Equal(beforeData[table], afterData[table]);

        using (var connection = TestDatabase.OpenReadOnly(_dbPath))
        {
            using var marker = connection.CreateCommand();
            marker.CommandText = "SELECT version, migration_id FROM schema_metadata ORDER BY version;";
            using var reader = marker.ExecuteReader();
            var rows = new List<(long Version, string Migration)>();
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
            Assert.Equal((62L, "Migration_062_FailureSitesAndBoundaryIdentity"), rows[^1]);
            Assert.Equal(4, rows.Count);
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM edge_sites WHERE in_attribute_argument IS NOT NULL OR target_assembly_identities_json IS NOT NULL;"));
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM binding_incompleteness WHERE detail IS NOT NULL;"));
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM edge_sites WHERE catch_filter_json IS NOT NULL OR registration_json IS NOT NULL OR type_arguments_json IS NOT NULL OR receiver_type_constraints_json IS NOT NULL;"));
            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM schema_metadata WHERE version = 61 AND migration_id = 'Migration_061_ExtractionFacts';"));
            Assert.Equal(2L, Convert.ToInt64(Scalar(connection, "SELECT COUNT(*) FROM snapshots WHERE snapshot_id IN ('s-failed','s-progress') AND database_schema_version = 59;"), CultureInfo.InvariantCulture));
            Assert.Equal("ok", Scalar(connection, "PRAGMA integrity_check;"));
            using var fk = connection.CreateCommand();
            fk.CommandText = "PRAGMA foreign_key_check;";
            using var fkReader = fk.ExecuteReader();
            Assert.False(fkReader.Read());
        }

        var schemaAfter = SchemaObjects(_dbPath);
        Assert.DoesNotContain(schemaAfter, item => item.Name == "symbol_target_frameworks");
        Assert.NotEqual(beforeSchema.Count, schemaAfter.Count);

        var markerCount = DumpData(_dbPath, skipTables: [] )["schema_metadata"].Count;
        Assert.True(markerCount > 0);
        SqliteConnection.ClearAllPools();
        runner.RunMigrations();
        using (var connection = TestDatabase.OpenReadOnly(_dbPath))
            Assert.Equal((long)markerCount, Convert.ToInt64(Scalar(connection, "SELECT COUNT(*) FROM schema_metadata;"), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void AtomicUpgrade_RollsBackCollisionAndMarkerAbortThenRetries()
    {
        Storage60PlanTests.CreateSeededDatabase(_dbPath, 59);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE INDEX idx_edges_target_kind_source ON edges(edge_id);";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var before = DumpData(_dbPath, skipTables: [] );
        var beforeSchema = SchemaObjects(_dbPath);
        Assert.Throws<SqliteException>(() => new MigrationRunner(_dbPath).RunMigrations());
        Assert.Equal(59, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
        Assert.Equal(beforeSchema, SchemaObjects(_dbPath));
        Assert.Equal(before, DumpData(_dbPath, skipTables: [] ));

        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP INDEX idx_edges_target_kind_source;";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        new MigrationRunner(_dbPath).RunMigrations();
        Assert.Equal(62, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());

        var second = Path.Combine(Path.GetTempPath(), $"lurp-storage60-marker-{Guid.NewGuid():N}.db");
        try
        {
            Storage60PlanTests.CreateSeededDatabase(second, 59);
            using (var connection = TestDatabase.Open(second))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TRIGGER abort_marker BEFORE INSERT ON schema_metadata
                    WHEN NEW.version = 60
                    BEGIN
                        SELECT RAISE(ABORT, 'marker abort');
                    END;
                    """;
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            var markerBefore = DumpData(second, skipTables: [] );
            var markerSchema = SchemaObjects(second);
            Assert.Throws<SqliteException>(() => new MigrationRunner(second).RunMigrations());
            Assert.Equal(59, new MigrationRunner(second).GetCurrentSchemaVersion());
            Assert.Equal(markerSchema, SchemaObjects(second));
            Assert.Equal(markerBefore, DumpData(second, skipTables: [] ));
            using (var connection = TestDatabase.Open(second))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DROP TRIGGER abort_marker;";
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            new MigrationRunner(second).RunMigrations();
            Assert.Equal(62, new MigrationRunner(second).GetCurrentSchemaVersion());
        }
        finally
        {
            TestDatabase.Delete(second);
        }
    }

    [Fact]
    public void AtomicUpgrade_RollsBackFinalForeignKeyFailureThenRetries()
    {
        Storage60PlanTests.CreateSeededDatabase(_dbPath, 59);
        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                VALUES ('orphan-snapshot', 'sym-1', 'global::C1', 'global::C1', NULL);
                """;
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var before = DumpData(_dbPath, skipTables: []);
        var beforeSchema = SchemaObjects(_dbPath);

        var ex = Assert.Throws<InvalidOperationException>(() => new MigrationRunner(_dbPath).RunMigrations());
        Assert.Contains("Foreign key check failed after the migrations", ex.Message, StringComparison.Ordinal);
        Assert.Equal(59, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
        Assert.Equal(beforeSchema, SchemaObjects(_dbPath));
        Assert.Equal(before, DumpData(_dbPath, skipTables: []));

        using (var connection = TestDatabase.Open(_dbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM snapshot_symbols WHERE snapshot_id = 'orphan-snapshot';";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        new MigrationRunner(_dbPath).RunMigrations();
        Assert.Equal(62, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task AtomicUpgrade_RollsBackChildInterruptionAfterDropsThenRetries()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lurp-storage60-interrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "index.db");
        try
        {
            Storage60PlanTests.CreateSeededDatabase(path, 59);
            using (var connection = TestDatabase.Open(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    WITH RECURSIVE a(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM a WHERE x < 1000),
                                   b(y) AS (SELECT 1 UNION ALL SELECT y + 1 FROM b WHERE y < 100)
                    INSERT OR IGNORE INTO edges
                        (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version)
                    SELECT 's' || (((b.y - 1) % 10) + 1),
                           'sym-' || a.x,
                           'sym-' || b.y,
                           'Calls', 'compiler_proved', '1.0.0'
                    FROM a CROSS JOIN b;

                    CREATE TABLE stall(x INTEGER);
                    WITH RECURSIVE s(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM s WHERE x < 2000)
                    INSERT INTO stall(x) SELECT x FROM s;

                    CREATE TRIGGER stall_marker BEFORE INSERT ON schema_metadata
                    WHEN NEW.version = 60
                    BEGIN
                        SELECT count(*) FROM stall a, stall b, stall c;
                    END;
                    """;
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            var before = DumpData(path, skipTables: []);
            var beforeSchema = SchemaObjects(path);

            var argv = LurpTool.Argv("--mode=pin-snapshot", $"--output-dir={dir}", "--clear");
            var psi = new ProcessStartInfo
            {
                FileName = argv[0],
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in argv[1..])
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                var walPath = path + "-wal";
                var deadline = Stopwatch.StartNew();
                while (true)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException($"Child exited before lock detection: exit={process.ExitCode}, stderr={await stderr}");
                    var walLength = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
                    if (walLength > 0 && IsWriteLocked(path))
                        break;
                    if (deadline.Elapsed > TimeSpan.FromSeconds(60))
                        throw new TimeoutException("Child did not hold the write lock with a nonempty WAL within 60 s.");
                    Thread.Sleep(10);
                }
                var recordedWalSize = new FileInfo(walPath).Length;
                Assert.True(recordedWalSize > 0);
                process.Kill(entireProcessTree: true);
                Assert.True(process.WaitForExit(60_000));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(60_000);
                }
                await Task.WhenAll(stdout, stderr);
            }
            SqliteConnection.ClearAllPools();

            Assert.Equal(59, new MigrationRunner(path).GetCurrentSchemaVersion());
            Assert.Equal(beforeSchema, SchemaObjects(path));
            Assert.Equal(before, DumpData(path, skipTables: []));
            using (var connection = TestDatabase.OpenReadOnly(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA integrity_check;";
                Assert.Equal("ok", command.ExecuteScalar());
            }

            using (var connection = TestDatabase.Open(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DROP TRIGGER stall_marker; DROP TABLE stall;";
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            new MigrationRunner(path).RunMigrations();
            Assert.Equal(62, new MigrationRunner(path).GetCurrentSchemaVersion());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDatabase.DeleteDirectory(dir);
        }
    }

    private static bool IsWriteLocked(string path)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ConnectionString);
            connection.Open();
            SQLitePCL.raw.sqlite3_busy_timeout(connection.Handle, 0);
            var rc = SQLitePCL.raw.sqlite3_prepare_v2(connection.Handle, "BEGIN IMMEDIATE;", out var statement, out _);
            if (rc == SQLitePCL.raw.SQLITE_BUSY)
                return true;
            if (rc != SQLitePCL.raw.SQLITE_OK)
                return false;
            try
            {
                rc = SQLitePCL.raw.sqlite3_step(statement);
            }
            finally
            {
                SQLitePCL.raw.sqlite3_finalize(statement);
            }
            if (rc == SQLitePCL.raw.SQLITE_BUSY)
                return true;
            if (rc != SQLitePCL.raw.SQLITE_DONE)
                return false;
            using var rollback = connection.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
            return false;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
        {
            return true;
        }
    }

    [Fact]
    public async Task Refuse62_LeavesTheDatabaseBytesAndReadsUnchangedUntilLurpIsUpdated()
    {
        var root = Path.Combine(Path.GetTempPath(), $"lurp-refuse62-{Guid.NewGuid():N}");
        var outputDir = Path.Combine(root, "output");
        var dbPath = Path.Combine(outputDir, "index.db");
        Directory.CreateDirectory(outputDir);
        try
        {
            Storage60PlanTests.CreateSeededDatabase(dbPath, 61);
            using (var connection = TestDatabase.Open(dbPath))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00Z', 'Future');";
                command.ExecuteNonQuery();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            var bytesBefore = SHA256.HashData(File.ReadAllBytes(dbPath));
            var expected = SchemaVersionMessages.Newer(dbPath, MigrationRunner.LatestVersion + 1, MigrationRunner.LatestVersion);
            var handlerMessage = "ERROR: " + expected;

            var ex = Assert.Throws<NewerSchemaException>(() => new MigrationRunner(dbPath).RunMigrations());
            Assert.Equal(expected, ex.Message);
            Assert.Equal(bytesBefore, SHA256.HashData(File.ReadAllBytes(dbPath)));
            Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(dbPath).GetCurrentSchemaVersion());

            var readEx = Assert.Throws<CliExitException>(() =>
                GrepHandler.Run([$"--output-dir={outputDir}", "--query=Foo"], new CapturingOutputSink()));
            Assert.Equal(handlerMessage, readEx.Message);
            Assert.Equal(bytesBefore, SHA256.HashData(File.ReadAllBytes(dbPath)));
            Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(dbPath).GetCurrentSchemaVersion());

            var slnPath = Path.Combine(root, "x.sln");
            File.WriteAllText(slnPath, string.Empty);
            var writeEx = await Assert.ThrowsAsync<CliExitException>(() =>
                IndexHandler.Run([$"--output-dir={outputDir}", $"--solution={slnPath}"], new CapturingOutputSink()));
            Assert.Equal(handlerMessage, writeEx.Message);
            Assert.Equal(bytesBefore, SHA256.HashData(File.ReadAllBytes(dbPath)));
            Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(dbPath).GetCurrentSchemaVersion());
        }
        finally
        {
            TestDatabase.DeleteDirectory(root);
        }
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static List<(string Type, string Name, string? Sql)> SchemaObjects(string path)
    {
        using var connection = TestDatabase.OpenReadOnly(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;";
        var rows = new List<(string, string, string?)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return rows;
    }

    private static Dictionary<string, List<string>> DumpData(string path, HashSet<string> skipTables)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var connection = TestDatabase.OpenReadOnly(path);
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        foreach (var table in tables)
        {
            if (skipTables.Contains(table))
                continue;
            var rows = new List<string>();
            using var command = connection.CreateCommand();
            command.CommandText = table switch
            {
                "edge_sites" => "SELECT edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated FROM edge_sites;",
                "binding_incompleteness" => "SELECT snapshot_id, project_name, document_path, reason, occurrence_count, extractor_version FROM binding_incompleteness;",
                _ => $"SELECT * FROM \"{table}\";"
            };
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var cells = new List<string>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.IsDBNull(i))
                        cells.Add("N");
                    else
                    {
                        var value = reader.GetValue(i);
                        cells.Add(value is byte[] blob
                            ? "B:" + Convert.ToHexString(blob)
                            : $"{value.GetType().Name}:{Convert.ToString(value, CultureInfo.InvariantCulture)}");
                    }
                }
                rows.Add(string.Join("\u001f", cells));
            }
            rows.Sort(StringComparer.Ordinal);
            result[table] = rows;
        }
        return result;
    }

    private void CreateDatabaseAtVersion(int version)
    {
        using var connection = TestDatabase.Open(_dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = OFF;";
        command.ExecuteNonQuery();

        var migrations = typeof(MigrationRunner).Assembly.GetTypes()
            .Where(static type => !type.IsAbstract && typeof(IMigration).IsAssignableFrom(type))
            .Select(static type => (IMigration)Activator.CreateInstance(type)!)
            .Where(migration => migration.Version <= version)
            .OrderBy(static migration => migration.Version);
        foreach (var migration in migrations)
            migration.Up(connection);

        command.CommandText = """
            INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
            VALUES (@version, '2026-11-22T00:00:00Z', @migration);
            """;
        command.Parameters.AddWithValue("@version", version);
        command.Parameters.AddWithValue("@migration", migrations.Last().GetType().Name);
        command.ExecuteNonQuery();
    }
}

public sealed class IndexHandlerSchemaTests : IntegrationTestBase
{
    [Fact]
    public async Task IndexHandler_Run_AgainstFixtureSolution_CompletesWithoutThrowing()
    {
        CreateProject("SchemaProbe", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace SchemaProbe { public class A { public void Foo() {} } }"
        });
        var handlerOut = Path.Combine(TestDir, "handler-out");
        Directory.CreateDirectory(handlerOut);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={handlerOut}" };
        var ex = await Record.ExceptionAsync(() => Lurp.Handlers.IndexHandler.Run(args, new CapturingOutputSink(), CancellationToken.None));
        Assert.Null(ex);
        var dbPath = Path.Combine(handlerOut, "index.db");
        Assert.True(File.Exists(dbPath));
        using var store = new SqliteIndexStore(dbPath);
        store.Open();
        try
        {
            var latest = store.GetLatestSnapshotId();
            Assert.NotNull(latest);
            Assert.False(string.IsNullOrWhiteSpace(latest));
        }
        finally
        {
            store.Close();
        }
    }
}
