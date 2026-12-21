using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class Upgrade61Tests : IDisposable
{
    private readonly List<string> _paths = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lurp-upgrade61-{Guid.NewGuid():N}");

    public Upgrade61Tests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TestDatabase.DeleteDirectory(_root);
        foreach (var path in _paths)
            TestDatabase.Delete(path);
    }

    private string NewPath(string name = "index.db")
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        _paths.Add(path);
        return path;
    }

    private static void SeedHistorical(string path, int version)
    {
        using var connection = TestDatabase.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO snapshot_pins (workspace_id, pinned_snapshot_id, pinned_at_utc, previous_pinned_snapshot_id)
            VALUES ('w', 's3', '2026-02-01T00:00:00Z', NULL);

            UPDATE edges SET type_arguments_json = '[["Old"]]', receiver_type_constraints_json = '[["R"]]'
            WHERE edge_id IN (SELECT edge_id FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 3);
            UPDATE snapshot_symbols SET metadata_json = '{"is_const":true}'
            WHERE snapshot_id = 's1' AND symbol_id = 'sym-1';
            UPDATE declarations SET signature_start = 1, signature_end = 2, body_start = 2, body_end = 3,
                   name_start = 1, name_end = 2
            WHERE declaration_id = (SELECT MIN(declaration_id) FROM declarations);

            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
            SELECT edge_id, 'compiler_proved', 'src/old.cs', 1, 1, 1, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 6;
            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
            SELECT edge_id, 'framework_derived', 'src/old.cs', 2, 1, 2, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 5;
            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
            SELECT edge_id, 'possible', 'src/old.cs', 3, 1, 3, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 4;
            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
            SELECT edge_id, 'convention', 'src/old.cs', 4, 1, 4, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 3;
            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
            SELECT edge_id, 'name_candidate', 'src/old.cs', 5, 1, 5, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 2;
            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
            SELECT edge_id, 'runtime_unknown', 'src/old.cs', 6, 1, 6, 2, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1' ORDER BY edge_id LIMIT 1;

            INSERT OR IGNORE INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version)
            VALUES ('s1', 'sym-1', 'runtime:unknown', 'Registers', 'runtime_unknown', 'di-v3');
            INSERT OR IGNORE INTO snapshot_graph_nodes (snapshot_id, node_id) VALUES ('s1', 'runtime:unknown');

            INSERT OR IGNORE INTO source_fts (snapshot_id, document_path, content)
            SELECT 's1', relative_path, 'real search body' FROM documents WHERE document_id = 'doc-1';
            INSERT OR IGNORE INTO symbol_fts (snapshot_id, symbol_id, fqn, doc_comment_id, kind, simple_name, name_tokens, container_tokens, kind_rank, is_test)
            VALUES ('s1', 'sym-1', 'global::C1', NULL, 'Type', 'C1', 'c1', 'global', 0, 0);
            """;
        command.ExecuteNonQuery();
    }

    private static Dictionary<string, List<string>> DumpHistorical(string path, HashSet<string> skipTables)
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
            var columns = table == "edge_sites"
                ? "provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated"
                : "*";
            var rows = new List<string>();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {columns} FROM \"{table}\";";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var cells = new List<string>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.IsDBNull(i)) cells.Add("N");
                    else
                    {
                        var value = reader.GetValue(i);
                        cells.Add(value is byte[] blob ? "B:" + Convert.ToHexString(blob) : $"{value.GetType().Name}:{Convert.ToString(value, CultureInfo.InvariantCulture)}");
                    }
                }
                rows.Add(string.Join("\u001f", cells));
            }
            rows.Sort(StringComparer.Ordinal);
            result[table] = rows;
        }
        return result;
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

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static string ScalarPath(string path, string sql)
    {
        using var connection = TestDatabase.OpenReadOnly(path);
        return Convert.ToString(Scalar(connection, sql), CultureInfo.InvariantCulture) ?? "";
    }

    private static void SeedOrphan(string path)
    {
        using var connection = TestDatabase.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = OFF;
            INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
            VALUES ('orphan-snapshot', 'sym-1', 'global::C1', 'global::C1', NULL);
            """;
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(59)]
    [InlineData(60)]
    public void PreservesHistoricalRowsAndReadsOldRanges(int startVersion)
    {
        var path = NewPath();
        Storage60PlanTests.CreateSeededDatabase(path, startVersion);
        SeedHistorical(path, startVersion);
        var skip = new HashSet<string>(StringComparer.Ordinal) { "schema_metadata", "symbol_target_frameworks" };
        var before = DumpHistorical(path, skip);
        var pinBefore = ScalarPath(path, "SELECT pinned_snapshot_id FROM snapshot_pins WHERE workspace_id = 'w';");
        using (var beforeStore = new SqliteIndexStore(path))
        {
            beforeStore.Open();
            Assert.Equal(startVersion, beforeStore.GetCurrentSchemaVersion());
            Assert.Equal("s3", beforeStore.GetPinnedSnapshot("w")!.PinnedSnapshotId);
            Assert.NotEqual(beforeStore.GetSelectedLatestSnapshotId("w"), beforeStore.GetPinnedSnapshot("w")!.PinnedSnapshotId);
        }

        var runner = new MigrationRunner(path);
        runner.RunMigrations();
        Assert.Equal(62, runner.GetCurrentSchemaVersion());

        using (var upgraded = new SqliteIndexStore(path))
        {
            upgraded.Open();
            var evidence = upgraded.ReadScopedEvidence("s1", "sym-1", [], false);
            Assert.DoesNotContain(evidence.Scope, item => item.SymbolId == "runtime:unknown");
            Assert.Contains(evidence.Edges, edge => edge.SourceSymbolId == "sym-1" && edge.TargetSymbolId == "sym-1" &&
                edge.Kind == "Registers" && edge.Provenance == "runtime_unknown");
            Assert.Contains(upgraded.GetEdgesByKind("s1", "Registers"), edge => edge.TargetSymbolId == "runtime:unknown");
        }
        var after = DumpHistorical(path, skip);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (var table in before.Keys)
            Assert.Equal(before[table], after[table]);

        using (var connection = TestDatabase.OpenReadOnly(path))
        {
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM edge_sites WHERE catch_filter_json IS NOT NULL OR registration_json IS NOT NULL OR type_arguments_json IS NOT NULL OR receiver_type_constraints_json IS NOT NULL;"));
            Assert.Equal(6L, Scalar(connection, "SELECT COUNT(DISTINCT provenance) FROM edge_sites;"));
            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM snapshot_pins WHERE workspace_id = 'w' AND pinned_snapshot_id = 's3';"));
            Assert.Equal((long)startVersion, Scalar(connection, "SELECT database_schema_version FROM snapshots WHERE snapshot_id = 's1';"));
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
            Assert.Equal("ok", Scalar(connection, "PRAGMA integrity_check;"));
            var markers = new List<(long, string)>();
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "SELECT version, migration_id FROM schema_metadata ORDER BY version;";
                using var reader = check.ExecuteReader();
                while (reader.Read()) markers.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            Assert.Equal(startVersion, markers[0].Item1);
            Assert.Equal("Migration_062_FailureSitesAndBoundaryIdentity", markers[^1].Item2);
            Assert.Equal(1, markers.Count(m => m.Item1 == 61));
            if (startVersion == 60)
                Assert.Equal(3, markers.Count);
            else
                Assert.Equal(4, markers.Count);
        }

        var fresh = NewPath();
        new MigrationRunner(fresh).RunMigrations();
        Assert.Equal(SchemaObjects(fresh), SchemaObjects(path));

        var markerCount = ScalarPath(path, "SELECT COUNT(*) FROM schema_metadata;");
        var dumpAfterFirst = DumpHistorical(path, new HashSet<string>(StringComparer.Ordinal) { "schema_metadata" });
        var schemaAfterFirst = SchemaObjects(path);
        runner.RunMigrations();
        Assert.Equal(62, runner.GetCurrentSchemaVersion());
        Assert.Equal(markerCount, ScalarPath(path, "SELECT COUNT(*) FROM schema_metadata;"));
        Assert.Equal(dumpAfterFirst, DumpHistorical(path, new HashSet<string>(StringComparer.Ordinal) { "schema_metadata" }));
        Assert.Equal(schemaAfterFirst, SchemaObjects(path));

        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT OR IGNORE INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES ('T:Ctor|asm', 'T:Ctor', 'asm', 'Type');
                INSERT INTO declarations (symbol_id, document_version_id, full_start, full_end, is_partial, is_generated)
                VALUES ('T:Ctor|asm', 'v-4', 3, 4, 0, 0);
                INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT 's1', MAX(declaration_id) FROM declarations WHERE symbol_id = 'T:Ctor|asm' AND document_version_id = 'v-4';
                """;
            command.ExecuteNonQuery();
        }
        using (var store = new SqliteIndexStore(path))
        {
            store.Open();
            var symbol = new SymbolId("T:Ctor", "asm", "global::Ctor");
            var historical = new SymbolDeclaration
            {
                SymbolId = symbol,
                Kind = IndexedSymbolKind.Type,
                DocumentVersionId = "v-4",
                FullSpan = new DeclarationSpan(3, 4),
                SignatureSpan = new DeclarationSpan(null, null),
                BodySpan = new DeclarationSpan(null, null),
                NameSpan = new DeclarationSpan(null, null)
            };
            store.SaveDeclarations("s3", [historical]);
            var updated = new SymbolDeclaration
            {
                SymbolId = symbol,
                Kind = IndexedSymbolKind.Type,
                DocumentVersionId = "v-4",
                FullSpan = new DeclarationSpan(3, 4),
                SignatureSpan = new DeclarationSpan(2, 3),
                BodySpan = new DeclarationSpan(3, 4),
                NameSpan = new DeclarationSpan(2, 3)
            };
            store.SaveDeclarations("s3", [updated]);
            store.SaveDeclarations("s3", [updated]);
            store.Close();
        }
        using (var connection = TestDatabase.OpenReadOnly(path))
        {
            using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT sd.snapshot_id, d.signature_start, d.body_start
                FROM snapshot_declarations sd
                JOIN declarations d ON d.declaration_id = sd.declaration_id
                WHERE sd.snapshot_id IN ('s1', 's3')
                  AND d.symbol_id = 'T:Ctor|asm' AND d.document_version_id = 'v-4'
                  AND d.full_start = 3 AND d.full_end = 4
                ORDER BY sd.snapshot_id, d.declaration_id;
                """;
            using var reader = query.ExecuteReader();
            var rows = new List<(string Snapshot, object? Signature, object? Body)>();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
            Assert.Contains(rows, row => row.Snapshot == "s1" && row.Signature == null && row.Body == null);
            Assert.Single(rows, row => row.Snapshot == "s3" && Convert.ToInt64(row.Signature, CultureInfo.InvariantCulture) == 2 && Convert.ToInt64(row.Body, CultureInfo.InvariantCulture) == 3);
        }
    }

    [Fact]
    public void Migration61Structure()
    {
        var path = NewPath();
        Storage60PlanTests.CreateSeededDatabase(path, 59);
        SeedHistorical(path, 59);
        var runner = new MigrationRunner(path);
        runner.RunMigrations();
        Assert.Equal(62, runner.GetCurrentSchemaVersion());
        Assert.Single(MigrationRunner.MigrationVersions, v => v == 61);
        Assert.Equal(Enumerable.Range(1, 62), MigrationRunner.MigrationVersions.Order());

        using var connection = TestDatabase.OpenReadOnly(path);
        var columns = new List<(string Name, string Type, long NotNull)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name, type, [notnull] FROM pragma_table_info('edge_sites') WHERE name IN ('catch_filter_json','registration_json','type_arguments_json','receiver_type_constraints_json') ORDER BY name;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) columns.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }
        Assert.Equal(
            [("catch_filter_json", "TEXT", 0L), ("receiver_type_constraints_json", "TEXT", 0L), ("registration_json", "TEXT", 0L), ("type_arguments_json", "TEXT", 0L)],
            columns);
        var indexSql = Convert.ToString(Scalar(connection, "SELECT sql FROM sqlite_master WHERE type='index' AND name='idx_declarations_unique';"), CultureInfo.InvariantCulture) ?? "";
        foreach (var part in new[] { "symbol_id", "document_version_id", "COALESCE(full_start, -1)", "COALESCE(full_end, -1)", "COALESCE(signature_start, -1)", "COALESCE(signature_end, -1)", "COALESCE(body_start, -1)", "COALESCE(body_end, -1)", "COALESCE(name_start, -1)", "COALESCE(name_end, -1)" })
            Assert.Contains(part, indexSql, StringComparison.Ordinal);
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM schema_metadata WHERE version IN (59, 60, 61);"));
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM schema_metadata WHERE version = 61 AND migration_id = 'Migration_061_ExtractionFacts';"));
        Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
    }

    [Theory]
    [InlineData(58, "marker")]
    [InlineData(59, "marker")]
    [InlineData(60, "marker")]
    [InlineData(58, "collision")]
    [InlineData(59, "collision")]
    [InlineData(60, "collision")]
    [InlineData(58, "fk")]
    [InlineData(59, "fk")]
    [InlineData(60, "fk")]
    public void Atomic061RollbackAndRetry(int startVersion, string failure)
    {
        var path = NewPath();
        Storage60PlanTests.CreateSeededDatabase(path, startVersion);
        SeedHistorical(path, startVersion);
        if (failure == "fk")
            SeedOrphan(path);
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            if (failure == "marker")
            {
                command.CommandText = """
                    CREATE TRIGGER abort_061 BEFORE INSERT ON schema_metadata
                    WHEN NEW.version = 61
                    BEGIN
                        SELECT RAISE(ABORT, 'marker 61 abort');
                    END;
                    """;
                command.ExecuteNonQuery();
            }
            else if (failure == "collision")
            {
                command.CommandText = "ALTER TABLE edge_sites ADD COLUMN catch_filter_json TEXT;";
                command.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools();
        var skip = new HashSet<string>(StringComparer.Ordinal) { "schema_metadata", "symbol_target_frameworks" };
        var before = DumpHistorical(path, skip);
        var schemaBefore = SchemaObjects(path);
        var markersBefore = ScalarPath(path, "SELECT group_concat(version || ':' || migration_id, '|') FROM (SELECT version, migration_id FROM schema_metadata ORDER BY version);");

        if (failure == "fk")
        {
            var ex = Assert.Throws<InvalidOperationException>(() => new MigrationRunner(path).RunMigrations());
            Assert.Contains("Foreign key check failed after the migrations", ex.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Throws<SqliteException>(() => new MigrationRunner(path).RunMigrations());
        }
        Assert.Equal(startVersion, new MigrationRunner(path).GetCurrentSchemaVersion());
        Assert.Equal(before, DumpHistorical(path, skip));
        Assert.Equal(schemaBefore, SchemaObjects(path));
        Assert.Equal(markersBefore, ScalarPath(path, "SELECT group_concat(version || ':' || migration_id, '|') FROM (SELECT version, migration_id FROM schema_metadata ORDER BY version);"));

        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            if (failure == "marker")
                command.CommandText = "DROP TRIGGER abort_061;";
            else if (failure == "collision")
                command.CommandText = "ALTER TABLE edge_sites DROP COLUMN catch_filter_json;";
            else
                command.CommandText = "DELETE FROM snapshot_symbols WHERE snapshot_id = 'orphan-snapshot';";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        new MigrationRunner(path).RunMigrations();
        Assert.Equal(62, new MigrationRunner(path).GetCurrentSchemaVersion());
        using var verify = TestDatabase.OpenReadOnly(path);
        Assert.Equal(0L, Scalar(verify, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
        Assert.Equal("ok", Scalar(verify, "PRAGMA integrity_check;"));
    }

    [Theory]
    [InlineData(59)]
    [InlineData(60)]
    public async Task Atomic061ChildInterruptionAtMarkerRollsBackDirtyWal(int startVersion)
    {
        var dir = Path.Combine(_root, $"interrupt-{startVersion}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "index.db");
        Storage60PlanTests.CreateSeededDatabase(path, startVersion);
        var sentinel = $"LURP_SENTINEL_61_{startVersion}_{Guid.NewGuid():N}";
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                CREATE TABLE spill_sentinel(payload TEXT);
                CREATE TABLE filler(payload TEXT);
                WITH RECURSIVE f(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM f WHERE x < 3000)
                INSERT INTO filler(payload) SELECT 'filler-' || x || '-' || hex(randomblob(1000)) FROM f;
                CREATE TABLE stall(x INTEGER);
                WITH RECURSIVE s(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM s WHERE x < 2000)
                INSERT INTO stall(x) SELECT x FROM s;
                CREATE TRIGGER stall_marker BEFORE INSERT ON schema_metadata
                WHEN NEW.version = 61
                BEGIN
                    INSERT INTO spill_sentinel(payload) VALUES ('{sentinel}');
                    INSERT INTO spill_sentinel(payload) SELECT payload FROM filler;
                    SELECT count(*) FROM stall a, stall b, stall c;
                END;
                """;
            command.ExecuteNonQuery();
        }
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        foreach (var suffix in new[] { "-wal", "-shm" })
            if (File.Exists(path + suffix)) TestFiles.DeleteFile(path + suffix);
        var skip = new HashSet<string>(StringComparer.Ordinal) { "schema_metadata", "symbol_target_frameworks" };
        var before = DumpHistorical(path, skip);
        var schemaBefore = SchemaObjects(path);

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
            var needle = Encoding.UTF8.GetBytes(sentinel);
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Child exited before lock detection: exit={process.ExitCode}, stderr={await stderr}");
                if (File.Exists(walPath) && IsWriteLocked(path))
                {
                    byte[] bytes;
                    using (var stream = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var memory = new MemoryStream())
                    {
                        stream.CopyTo(memory);
                        bytes = memory.ToArray();
                    }
                    if (bytes.AsSpan().IndexOf(needle) >= 0)
                        break;
                }
                if (deadline.Elapsed > TimeSpan.FromSeconds(60))
                    throw new TimeoutException("Child did not write the sentinel to the WAL and hold the writer lock within 60 s.");
                Thread.Sleep(10);
            }
            Assert.False(process.HasExited);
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
        Assert.Equal(startVersion, new MigrationRunner(path).GetCurrentSchemaVersion());
        Assert.Equal(before, DumpHistorical(path, skip));
        Assert.Equal(schemaBefore, SchemaObjects(path));
        using (var connection = TestDatabase.OpenReadOnly(path))
        {
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM spill_sentinel;"));
            Assert.Equal("ok", Scalar(connection, "PRAGMA integrity_check;"));
        }
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER stall_marker; DROP TABLE stall; DROP TABLE spill_sentinel; DROP TABLE filler;";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        new MigrationRunner(path).RunMigrations();
        Assert.Equal(62, new MigrationRunner(path).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task Future62RefusedByRunnerCliAndMcpWithIdenticalHashes()
    {
        var dir = Path.Combine(_root, "future");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "index.db");
        Storage60PlanTests.CreateSeededDatabase(path, 60);
        new MigrationRunner(path).RunMigrations();
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00Z', 'Future_{MigrationRunner.LatestVersion + 1:D3}');";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var hash = SHA256.HashData(File.ReadAllBytes(path));
        var expected = SchemaVersionMessages.Newer(path, MigrationRunner.LatestVersion + 1, MigrationRunner.LatestVersion);
        var handlerMessage = "ERROR: " + expected;

        var ex = Assert.Throws<NewerSchemaException>(() => new MigrationRunner(path).RunMigrations());
        Assert.Equal(expected, ex.Message);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(path).GetCurrentSchemaVersion());

        var readEx = Assert.Throws<CliExitException>(() =>
            GrepHandler.Run([$"--output-dir={dir}", "--query=Foo"], new CapturingOutputSink()));
        Assert.Equal(handlerMessage, readEx.Message);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(path)));

        var slnPath = Path.Combine(dir, "x.sln");
        File.WriteAllText(slnPath, string.Empty);
        var writeEx = await Assert.ThrowsAsync<CliExitException>(() =>
            IndexHandler.Run([$"--output-dir={dir}", $"--solution={slnPath}"], new CapturingOutputSink()));
        Assert.Equal(handlerMessage, writeEx.Message);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(path)));

        var sessionEx = Assert.Throws<CliExitException>(() => McpSessionContext.Create([$"--output-dir={dir}"]));
        Assert.Equal(handlerMessage, sessionEx.Message);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(path).GetCurrentSchemaVersion());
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
            if (rc == SQLitePCL.raw.SQLITE_BUSY) return true;
            if (rc != SQLitePCL.raw.SQLITE_OK) return false;
            try { rc = SQLitePCL.raw.sqlite3_step(statement); }
            finally { SQLitePCL.raw.sqlite3_finalize(statement); }
            if (rc == SQLitePCL.raw.SQLITE_BUSY) return true;
            if (rc != SQLitePCL.raw.SQLITE_DONE) return false;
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
}
