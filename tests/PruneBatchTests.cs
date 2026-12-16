using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Lurp.Tests;

public sealed class PruneBatchTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-prune-batch-{Guid.NewGuid():N}.db");
    private readonly List<string> _controlPaths = [];

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
        foreach (var path in _controlPaths)
            TestDatabase.Delete(path);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        return store;
    }

    private SqliteConnection OpenFixtureConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false
        };
        var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        return connection;
    }

    private static SnapshotRow MakeSnapshot(string id, string workspaceId, DateTime createdAtUtc)
    {
        return new SnapshotRow
        {
            SnapshotId = id,
            WorkspaceId = workspaceId,
            GitRoot = "/repo",
            SolutionPath = "/repo/Test.slnx",
            SdkVersion = "10.0.100",
            CompilerVersion = "4.0",
            CreatedAtUtc = createdAtUtc,
            DatabaseSchemaVersion = MigrationRunner.LatestVersion,
            OutputSchemaVersion = VersionConstants.OutputSchemaVersion,
            ExtractorVersion = VersionConstants.ExtractorVersion,
            ToolVersion = VersionConstants.ToolVersion,
            PreviousSnapshotId = null,
            Projects = [],
            Documents = [],
            SkippedAdapters = []
        };
    }

    private static void InsertComplete(SqliteIndexStore store, string id, string workspaceId, DateTime createdAtUtc)
    {
        store.SaveSnapshot(MakeSnapshot(id, workspaceId, createdAtUtc));
        store.MarkSnapshotComplete(id);
    }

    private static void InsertInProgress(SqliteIndexStore store, string id, string workspaceId, DateTime createdAtUtc)
    {
        store.SaveSnapshot(MakeSnapshot(id, workspaceId, createdAtUtc));
    }

    private void ExecuteSql(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = OpenFixtureConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private object? ExecuteScalarSql(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = OpenFixtureConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteScalar();
    }

    private List<string> ForeignKeyViolations()
    {
        using var connection = OpenFixtureConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check;";
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join("|", values.Select(static value => Convert.ToString(value, CultureInfo.InvariantCulture))));
        }
        return rows;
    }

    private static string NormalizeSql(string sql) =>
        string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void ExecuteKnown(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteScalar();
    }

    private static List<string> TraceOperation(SqliteIndexStore store, Action action)
    {
        var connection = WriteObserver.GetStoreConnection(store);
        var trace = new StatementTrace(connection);
        trace.Start();
        try
        {
            ExecuteKnown(connection, "SELECT 1;");
            Assert.Single(trace.Statements);
            Assert.Contains("SELECT 1", trace.Statements[0], StringComparison.OrdinalIgnoreCase);
            trace.Clear();
            ExecuteKnown(connection, "SELECT 2;");
            ExecuteKnown(connection, "SELECT 2;");
            Assert.Equal(2, trace.Statements.Count);
            trace.Clear();

            action();
            Assert.Same(connection, WriteObserver.GetStoreConnection(store));
            var statements = trace.Statements.Select(NormalizeSql).ToList();
            trace.Dispose();
            ExecuteKnown(connection, "SELECT 3;");
            Assert.Equal(statements.Count, trace.Statements.Count);
            return statements;
        }
        finally
        {
            trace.Dispose();
        }
    }

    private static List<string> TraceFailingOperation(SqliteIndexStore store, Action action)
    {
        var connection = WriteObserver.GetStoreConnection(store);
        var trace = new StatementTrace(connection);
        trace.Start();
        try
        {
            Assert.Throws<SqliteException>(action);
            Assert.Same(connection, WriteObserver.GetStoreConnection(store));
            return trace.Statements.Select(NormalizeSql).ToList();
        }
        finally
        {
            trace.Dispose();
        }
    }

    private static string[] ChildTablesAtCurrentSchema =>
    [
        "edges", "diagnostics", "snapshot_declarations", "snapshot_symbols",
        "projects", "snapshot_documents", "snapshot_build_inputs", "source_fts", "symbol_fts",
        "snapshot_excluded_symbols", "annotations", "snapshot_timings", "snapshot_metrics",
        "snapshot_graph_nodes", "binding_incompleteness"
    ];

    private void SeedVictimChildren(SqliteIndexStore store, string snapshotId, int count, bool populatedSearchData)
    {
        using var connection = OpenFixtureConnection();
        using (var transaction = connection.BeginTransaction())
        {
            void Run(string sql)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@sid", snapshotId);
                command.Parameters.AddWithValue("@n", count);
                command.ExecuteNonQuery();
            }

            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO projects (snapshot_id, name, target_framework, assembly_name)
                SELECT @sid, 'proj-' || x, 'net10.0', 'proj-' || x FROM seq;
                """);
            Run("""
                INSERT INTO project_references (project_id, referenced_project_name)
                SELECT project_id, 'ref-' || name FROM projects WHERE snapshot_id = @sid;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO documents (document_id, relative_path)
                SELECT @sid || '-doc-' || x, 'src/' || @sid || '/doc-' || x || '.cs' FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO document_versions
                    (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                SELECT @sid || '-v-' || x,
                       @sid || '-doc-' || x,
                       'hash-' || x,
                       CAST('class C' || x || ' { void SharedToken' || x || '() {} }' AS BLOB),
                       'utf-8',
                       length(CAST('class C' || x || ' { void SharedToken' || x || '() {} }' AS BLOB)),
                       '[0]',
                       0,
                       'source'
                FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                SELECT @sid, @sid || '-v-' || x FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                SELECT @sid || '-sym-' || x,
                       'T:C' || x,
                       'asm',
                       'Type'
                FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                SELECT @sid, @sid || '-sym-' || x, 'global::C' || x, 'global::C' || x, NULL FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO declarations
                    (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end,
                     body_start, body_end, name_start, name_end, is_partial, is_generated, generator_identity)
                SELECT @sid || '-sym-' || x,
                       @sid || '-v-' || x,
                       x,
                       x + 1,
                       x,
                       x + 1,
                       x,
                       x + 1,
                       x,
                       x + 1,
                       0,
                       0,
                       NULL
                FROM seq;
                """);
            Run("""
                INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT @sid, d.declaration_id
                FROM declarations d
                JOIN snapshot_symbols ss ON ss.symbol_id = d.symbol_id AND ss.snapshot_id = @sid;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_build_inputs (snapshot_id, normalized_path, sha256)
                SELECT @sid, 'path-' || x, 'sha-' || x FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO edges
                    (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version, is_cross_generated)
                SELECT @sid,
                       @sid || '-src-' || x,
                       @sid || '-tgt-' || x,
                       'Calls',
                       'compiler_proved',
                       '1.0.0',
                       0
                FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO diagnostics
                    (snapshot_id, project_name, document_path, severity, id, message, start_line, start_column, end_line, end_column)
                SELECT @sid,
                       'proj-1',
                       'src/' || @sid || '/doc-' || x || '.cs',
                       'Warning',
                       'CS0001',
                       'msg-' || x,
                       1,
                       1,
                       1,
                       2
                FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
                SELECT @sid,
                       @sid || '-sym-' || x,
                       'kind-' || x,
                       'value-' || x,
                       'src/' || @sid || '/doc-' || x || '.cs'
                FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_timings (snapshot_id, step_name, elapsed_ms, created_at_utc)
                SELECT @sid, 'step-' || x, x, '2026-01-01T00:00:00.0000000Z' FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_metrics (snapshot_id, metric_name, value)
                SELECT @sid, 'metric-' || x, x FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_graph_nodes (snapshot_id, node_id)
                SELECT @sid, @sid || '-node-' || x FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO binding_incompleteness
                    (snapshot_id, project_name, document_path, reason, occurrence_count, extractor_version)
                SELECT @sid, 'proj-1', 'doc-' || x || '.cs', 'compiler_error', 1, '1.0.0' FROM seq;
                """);
            Run("""
                WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < @n)
                INSERT INTO snapshot_excluded_symbols (snapshot_id, project_name, symbol_id)
                SELECT @sid, 'proj-1', 'excluded-' || x FROM seq;
                """);

            transaction.Commit();
        }

        if (populatedSearchData)
            store.BuildSearchIndex(snapshotId);
    }

    private SqliteIndexStore CreateRetentionFixture(
        int victims, int children, bool populatedSearchData, out List<string> victimIds, out List<string> keptIds)
    {
        var store = OpenStore();
        const string workspaceId = "ws-retention";
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        victimIds = [];
        keptIds = [];
        for (var i = 0; i < victims; i++)
        {
            var id = $"victim-{i}";
            victimIds.Add(id);
            InsertComplete(store, id, workspaceId, baseTime.AddMinutes(i));
            SeedVictimChildren(store, id, children, populatedSearchData);
            ExecuteSql("""
                INSERT INTO semantic_changes
                    (change_id, from_snapshot_id, to_snapshot_id, change_type, symbol_id, detail_json, created_at_utc)
                VALUES (@changeId, @from, @to, 'symbol_changed', @symbolId, NULL, '2026-01-01T00:00:00.0000000Z');
                """,
                ("@changeId", $"change-{id}"),
                ("@from", id),
                ("@to", id),
                ("@symbolId", $"{id}-sym-1"));
        }

        for (var i = 0; i < 3; i++)
        {
            var id = $"keep-{i}";
            keptIds.Add(id);
            InsertComplete(store, id, workspaceId, baseTime.AddHours(1 + i));
        }

        Assert.Empty(ForeignKeyViolations());
        return store;
    }

    private SqliteIndexStore CreateIncompleteFixture(
        int victims, int children, bool populatedSearchData, out List<string> victimIds)
    {
        var store = OpenStore();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        victimIds = [];
        for (var i = 0; i < victims; i++)
        {
            var id = $"incomplete-{i}";
            var workspaceId = $"ws-incomplete-{i % 2}";
            victimIds.Add(id);
            InsertInProgress(store, id, workspaceId, baseTime.AddMinutes(i));
            SeedVictimChildren(store, id, children, populatedSearchData);
            ExecuteSql("""
                INSERT INTO semantic_changes
                    (change_id, from_snapshot_id, to_snapshot_id, change_type, symbol_id, detail_json, created_at_utc)
                VALUES (@changeId, @from, @to, 'symbol_changed', @symbolId, NULL, '2026-01-01T00:00:00.0000000Z');
                """,
                ("@changeId", $"change-{id}"),
                ("@from", id),
                ("@to", id),
                ("@symbolId", $"{id}-sym-1"));
        }

        Assert.Empty(ForeignKeyViolations());
        return store;
    }

    private static void WarmFts(SqliteConnection connection)
    {
        using var source = connection.CreateCommand();
        source.CommandText = "SELECT COUNT(*) FROM source_fts;";
        source.ExecuteScalar();
        using var symbol = connection.CreateCommand();
        symbol.CommandText = "SELECT COUNT(*) FROM symbol_fts;";
        symbol.ExecuteScalar();
    }

    private int MeasureControlInternalStatements(SqliteIndexStore store, IReadOnlyList<string> victimOrder, bool retention)
    {
        var controlPath = Path.Combine(Path.GetTempPath(), $"lurp-prune-control-{Guid.NewGuid():N}.db");
        _controlPaths.Add(controlPath);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = controlPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false
        };
        using (var destination = new SqliteConnection(builder.ConnectionString))
        {
            destination.Open();
            WriteObserver.GetStoreConnection(store).BackupDatabase(destination);
        }

        using var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        WarmFts(connection);
        var trace = new StatementTrace(connection);
        trace.Start();
        var logical = 1;
        try
        {
            using var transaction = connection.BeginTransaction();
            void Run(string sql, string? snapshotId = null)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                if (snapshotId != null)
                    command.Parameters.AddWithValue("@sid", snapshotId);
                command.ExecuteNonQuery();
                logical++;
            }

            foreach (var snapshotId in victimOrder)
            {
                Run("DELETE FROM project_references WHERE project_id IN (SELECT project_id FROM projects WHERE snapshot_id = @sid);", snapshotId);
                foreach (var table in ChildTablesAtCurrentSchema)
                    Run($"DELETE FROM {table} WHERE snapshot_id = @sid;", snapshotId);
                Run("DELETE FROM semantic_changes WHERE from_snapshot_id = @sid OR to_snapshot_id = @sid;", snapshotId);
                if (retention)
                {
                    Run("UPDATE snapshot_pins SET previous_pinned_snapshot_id = NULL WHERE previous_pinned_snapshot_id = @sid;", snapshotId);
                    Run("DELETE FROM snapshots WHERE snapshot_id = @sid;", snapshotId);
                }
                else
                {
                    Run("UPDATE snapshots SET payload_pruned = 1 WHERE snapshot_id = @sid;", snapshotId);
                    Run("DELETE FROM snapshots WHERE snapshot_id = @sid AND status = 'in_progress';", snapshotId);
                }
            }

            Run("DELETE FROM declarations WHERE NOT EXISTS (SELECT 1 FROM snapshot_declarations sdecl WHERE sdecl.declaration_id = declarations.declaration_id);");
            Run("DELETE FROM symbols WHERE NOT EXISTS (SELECT 1 FROM declarations d WHERE d.symbol_id = symbols.symbol_id) AND NOT EXISTS (SELECT 1 FROM snapshot_symbols ss WHERE ss.symbol_id = symbols.symbol_id);");
            Run("DELETE FROM document_versions WHERE NOT EXISTS (SELECT 1 FROM snapshot_documents sd WHERE sd.document_version_id = document_versions.document_version_id) AND NOT EXISTS (SELECT 1 FROM declarations d WHERE d.document_version_id = document_versions.document_version_id);");
            Run("DELETE FROM documents WHERE NOT EXISTS (SELECT 1 FROM document_versions dv WHERE dv.document_id = documents.document_id);");
            transaction.Commit();
            logical++;
        }
        finally
        {
            trace.Dispose();
        }

        return trace.Statements.Count - logical;
    }

    private static string CategoryOf(string sql, IReadOnlySet<string> childTables)
    {
        if (sql.StartsWith("SELECT DISTINCT workspace_id FROM snapshots", StringComparison.Ordinal))
            return "workspace-list";
        if (sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
            return "begin";
        if (sql.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase))
            return "commit";
        if (sql.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase))
            return "rollback";
        if (sql.StartsWith("SELECT snapshot_id FROM snapshots", StringComparison.Ordinal)
            && sql.Contains("status = 'complete'", StringComparison.Ordinal))
            return "complete-list";
        if (sql.StartsWith("SELECT f.snapshot_id", StringComparison.Ordinal))
            return "failed-list";
        if (sql.StartsWith("SELECT pinned_snapshot_id FROM snapshot_pins", StringComparison.Ordinal))
            return "pin-list";
        if (sql.StartsWith("SELECT snapshot_id FROM snapshots", StringComparison.Ordinal)
            && sql.Contains("payload_pruned", StringComparison.Ordinal))
            return "incomplete-list";
        if (sql.StartsWith("SELECT 1 FROM snapshot_pins", StringComparison.Ordinal))
            return "pin-check";
        if (sql.StartsWith("DELETE FROM project_references", StringComparison.Ordinal))
            return "reference-delete";
        foreach (var table in childTables)
        {
            if (sql.StartsWith($"DELETE FROM {table} WHERE snapshot_id =", StringComparison.Ordinal))
                return $"child:{table}";
        }
        if (sql.StartsWith("DELETE FROM semantic_changes", StringComparison.Ordinal))
            return "semantic-delete";
        if (sql.StartsWith("UPDATE snapshot_pins SET previous_pinned_snapshot_id = NULL", StringComparison.Ordinal))
            return "previous-pin-update";
        if (sql.StartsWith("UPDATE snapshots SET payload_pruned = 1", StringComparison.Ordinal))
            return "payload-pruned-update";
        if (sql.StartsWith("DELETE FROM snapshots WHERE snapshot_id =", StringComparison.Ordinal))
            return sql.Contains("status = 'in_progress'", StringComparison.Ordinal) ? "conditional-parent-delete" : "parent-delete";
        if (sql.StartsWith("DELETE FROM declarations WHERE NOT EXISTS", StringComparison.Ordinal))
            return "global:declarations";
        if (sql.StartsWith("DELETE FROM symbols WHERE NOT EXISTS", StringComparison.Ordinal))
            return "global:symbols";
        if (sql.StartsWith("DELETE FROM document_versions WHERE NOT EXISTS", StringComparison.Ordinal))
            return "global:document-versions";
        if (sql.StartsWith("DELETE FROM documents WHERE NOT EXISTS", StringComparison.Ordinal))
            return "global:documents";
        if (sql.StartsWith("DELETE FROM source_fts", StringComparison.Ordinal))
            return "fts:source";
        if (sql.StartsWith("DELETE FROM symbol_fts", StringComparison.Ordinal))
            return "fts:symbol";
        return "unknown";
    }

    private static string InternalCategory(string sql)
    {
        if (sql.StartsWith("--", StringComparison.Ordinal))
            return "internal:fts";
        if (sql.StartsWith("SELECT k, v FROM 'main'.", StringComparison.Ordinal))
            return "internal:fts-config";
        return "unknown";
    }

    private static List<(string Sql, int Index, string Category)> ClassifyStatements(
        IReadOnlyList<string> statements, IReadOnlySet<string> childTables, bool allowUnknown = false)
    {
        var result = new List<(string Sql, int Index, string Category)>();
        var seenEdgeDeletes = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < statements.Count; index++)
        {
            var sql = statements[index];
            var internalCategory = InternalCategory(sql);
            string category;
            if (internalCategory != "unknown")
            {
                category = internalCategory;
            }
            else
            {
                category = CategoryOf(sql, childTables);
                if (category == "child:edges" && !seenEdgeDeletes.Add(sql))
                    category = "internal:edge-cascade";
                if (category == "unknown")
                {
                    if (!allowUnknown)
                        Assert.Fail($"Unclassified statement: {sql}\nAll statements:\n{string.Join("\n", statements)}");
                    category = "other";
                }
            }
            result.Add((sql, index, category));
        }
        return result;
    }

    private static Dictionary<string, int> CountCategories(IReadOnlyList<string> statements, IReadOnlySet<string> childTables)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in ClassifyStatements(statements, childTables))
        {
            counts[item.Category] = counts.GetValueOrDefault(item.Category) + 1;
        }
        return counts;
    }

    private static readonly HashSet<string> ChildTableSet = new(ChildTablesAtCurrentSchema, StringComparer.Ordinal);
    private static readonly string[] ExpectedSweepOwners = ["DeleteIncompleteSnapshots", "DeleteSnapshotData", "DeleteSnapshotForRebuild", "PruneWorkspace"];

    private static void AssertGlobalSweepCounts(Dictionary<string, int> counts)
    {
        Assert.Equal(1, counts.GetValueOrDefault("global:declarations"));
        Assert.Equal(1, counts.GetValueOrDefault("global:symbols"));
        Assert.Equal(1, counts.GetValueOrDefault("global:document-versions"));
        Assert.Equal(1, counts.GetValueOrDefault("global:documents"));
    }

    private static void AssertSingleSweepBlock(List<string> statements, bool allowUnknown = false)
    {
        var logical = ClassifyStatements(statements, ChildTableSet, allowUnknown)
            .Where(static item => !item.Category.StartsWith("internal:", StringComparison.Ordinal))
            .ToList();
        var sweep = logical
            .Select((item, position) => (item, position))
            .Where(static pair => pair.item.Category is "global:declarations" or "global:symbols" or "global:document-versions" or "global:documents")
            .ToList();
        Assert.Equal(4, sweep.Count);
        Assert.Equal(
            ["global:declarations", "global:symbols", "global:document-versions", "global:documents"],
            sweep.Select(pair => pair.item.Category).ToList());
        for (var i = 1; i < sweep.Count; i++)
            Assert.Equal(sweep[i - 1].position + 1, sweep[i].position);
    }

    private static void AssertSingleSweepTail(List<string> statements)
    {
        AssertSingleSweepBlock(statements);
        var logical = ClassifyStatements(statements, ChildTableSet)
            .Where(static item => !item.Category.StartsWith("internal:", StringComparison.Ordinal))
            .ToList();
        var sweep = logical
            .Select((item, position) => (item, position))
            .Where(static pair => pair.item.Category is "global:declarations" or "global:symbols" or "global:document-versions" or "global:documents")
            .ToList();
        Assert.StartsWith("COMMIT", logical[^1].Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(logical.Count - 2, sweep[^1].position);
        var beginPosition = logical.FindIndex(static item => item.Sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase));
        Assert.True(beginPosition >= 0);
        Assert.True(sweep[0].position > beginPosition);
        var lastVictimPosition = logical
            .Select((item, position) => (item, position))
            .Where(static pair => pair.item.Category is "parent-delete" or "conditional-parent-delete" or "reference-delete" or "semantic-delete"
                || pair.item.Category.StartsWith("child:", StringComparison.Ordinal))
            .Max(static pair => pair.position);
        Assert.True(sweep[0].position > lastVictimPosition);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WedgeAndRetry(bool reverseInsertion)
    {
        using var store = OpenStore();
        const string workspaceId = "ws-wedge";
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (!reverseInsertion)
        {
            InsertInProgress(store, "a", workspaceId, baseTime);
            InsertInProgress(store, "b", workspaceId, baseTime.AddMinutes(1));
        }
        else
        {
            InsertInProgress(store, "b", workspaceId, baseTime);
            InsertInProgress(store, "a", workspaceId, baseTime.AddMinutes(1));
        }

        var linkedSnapshot = reverseInsertion ? "a" : "b";
        ExecuteSql("""
            INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
            VALUES ('z', '', 'asm', 'Type');
            INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
            VALUES (@snapshotId, 'z', 'z', 'z', NULL);
            """, ("@snapshotId", linkedSnapshot));
        Assert.Empty(ForeignKeyViolations());

        var statements = TraceOperation(store, store.DeleteIncompleteSnapshots);

        Assert.Null(store.LoadSnapshot("a"));
        Assert.Null(store.LoadSnapshot("b"));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols WHERE symbol_id = 'z';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM snapshot_symbols;"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());

        var firstVictim = statements.First(static sql => sql.StartsWith("DELETE FROM project_references", StringComparison.Ordinal));
        var expectedFirst = reverseInsertion ? "b" : "a";
        Assert.Contains($"snapshot_id = '{expectedFirst}'", firstVictim, StringComparison.Ordinal);
        AssertSingleSweepTail(statements);
        var counts = CountCategories(statements, ChildTableSet);
        Assert.Equal(2, counts.GetValueOrDefault("reference-delete"));
        foreach (var table in ChildTablesAtCurrentSchema)
            Assert.Equal(2, counts.GetValueOrDefault($"child:{table}"));
        Assert.Equal(2, counts.GetValueOrDefault("semantic-delete"));
        Assert.Equal(2, counts.GetValueOrDefault("payload-pruned-update"));
        Assert.Equal(2, counts.GetValueOrDefault("conditional-parent-delete"));
        AssertGlobalSweepCounts(counts);

        var retryStatements = TraceOperation(store, store.DeleteIncompleteSnapshots);
        Assert.Equal(3, retryStatements.Count);
        var retryCounts = CountCategories(retryStatements, ChildTableSet);
        Assert.Equal(1, retryCounts.GetValueOrDefault("begin"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("incomplete-list"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("commit"));
        Assert.DoesNotContain(retryCounts.Keys, static key => key.StartsWith("global:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedLink(bool pinnedInOtherWorkspace)
    {
        using var store = OpenStore();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string retainedWorkspace;
        string victimWorkspace;
        if (!pinnedInOtherWorkspace)
        {
            retainedWorkspace = "ws-retained";
            victimWorkspace = retainedWorkspace;
            InsertComplete(store, "a", victimWorkspace, baseTime);
            InsertComplete(store, "b", retainedWorkspace, baseTime.AddHours(1));
        }
        else
        {
            retainedWorkspace = "ws-pin-other";
            victimWorkspace = "ws-victim";
            InsertComplete(store, "b", retainedWorkspace, baseTime);
            for (var i = 1; i < 4; i++)
                InsertComplete(store, $"b-{i}", retainedWorkspace, baseTime.AddHours(i));
            for (var i = 0; i < 4; i++)
                InsertComplete(store, $"a-{i}", victimWorkspace, baseTime.AddMinutes(i));
            store.SetPinnedSnapshot("b");
        }

        using (var connection = OpenFixtureConnection())
        using (var transaction = connection.BeginTransaction())
        {
            void Run(string sql)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            Run("""
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES ('z', '', 'asm', 'Type'),
                       ('y', 'T:Y', 'asm', 'Type'),
                       ('orphan', '', 'asm', 'Type');
                """);
            Run("""
                INSERT INTO documents (document_id, relative_path)
                VALUES ('y-doc', 'y.cs');
                INSERT INTO document_versions
                    (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                VALUES ('y-v', 'y-doc', 'y-h', NULL, 'utf-8', 1, '[0]', 0, 'source');
                INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                VALUES ('b', 'y-v');
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                VALUES ('b', 'z', 'z', 'z', NULL);
                INSERT INTO declarations (symbol_id, document_version_id, full_start, full_end)
                VALUES ('y', 'y-v', 0, 1);
                INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT 'b', declaration_id FROM declarations WHERE symbol_id = 'y';
                """);
            transaction.Commit();
        }

        Assert.Empty(ForeignKeyViolations());
        var statements = TraceOperation(store, () =>
        {
            if (!pinnedInOtherWorkspace)
                store.PruneOldSnapshots(1);
            else
                store.PruneOldSnapshots(3);
        });

        if (!pinnedInOtherWorkspace)
        {
            Assert.Null(store.LoadSnapshot("a"));
        }
        else
        {
            Assert.Null(store.LoadSnapshot("a-0"));
            for (var i = 1; i < 4; i++)
                Assert.NotNull(store.LoadSnapshot($"a-{i}"));
            for (var i = 0; i < 4; i++)
                Assert.NotNull(store.LoadSnapshot(i == 0 ? "b" : $"b-{i}"));
            Assert.Equal("b", store.GetPinnedSnapshot(retainedWorkspace)?.PinnedSnapshotId);
        }

        Assert.NotNull(store.LoadSnapshot("b"));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols WHERE symbol_id = 'z';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols WHERE symbol_id = 'y';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols WHERE symbol_id = 'orphan';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM declarations WHERE symbol_id = 'y';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions WHERE document_version_id = 'y-v';"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());
        AssertSingleSweepTail(statements);

        if (pinnedInOtherWorkspace)
        {
            store.ClearPinnedSnapshot(retainedWorkspace);
            Assert.Contains("b", store.GetSnapshotIds(retainedWorkspace));
        }

        store.DeleteSnapshotData("b");
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols WHERE symbol_id IN ('z', 'y');"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM declarations;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents;"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());
    }

    [Fact]
    public void RetainedVersionLink()
    {
        using var store = OpenStore();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const string victimWorkspace = "ws-retained-version-victim";
        const string retainedWorkspace = "ws-retained-version-link";
        for (var i = 0; i < 4; i++)
            InsertComplete(store, $"a-{i}", victimWorkspace, baseTime.AddMinutes(i));
        InsertInProgress(store, "b", retainedWorkspace, baseTime.AddHours(1));

        using (var connection = OpenFixtureConnection())
        using (var transaction = connection.BeginTransaction())
        {
            void Run(string sql)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            Run("""
                INSERT INTO documents (document_id, relative_path)
                VALUES ('vx-doc', 'vx.cs');
                INSERT INTO document_versions
                    (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                VALUES ('vx', 'vx-doc', 'h', NULL, 'utf-8', 1, '[0]', 0, 'source');
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES ('y', 'T:Y', 'asm', 'Type');
                INSERT INTO declarations (symbol_id, document_version_id, full_start, full_end)
                VALUES ('y', 'vx', 0, 1);
                INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT 'b', declaration_id FROM declarations WHERE symbol_id = 'y';
                """);
            transaction.Commit();
        }

        Assert.Empty(ForeignKeyViolations());
        var statements = TraceOperation(store, () => store.PruneOldSnapshots(3));

        Assert.Null(store.LoadSnapshot("a-0"));
        Assert.NotNull(store.LoadSnapshot("b"));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM snapshot_documents WHERE document_version_id = 'vx';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM declarations WHERE document_version_id = 'vx';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions WHERE document_version_id = 'vx';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'vx-doc';"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());
        AssertSingleSweepTail(statements);

        store.DeleteSnapshotData("b");
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM declarations;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols;"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, 1024, false)]
    [InlineData(1, 1024, true)]
    [InlineData(8, 1, false)]
    [InlineData(8, 1, true)]
    [InlineData(8, 1024, false)]
    [InlineData(8, 1024, true)]
    public void OneSweepPerTransaction_Retention(int victims, int children, bool populatedSearchData)
    {
        using var store = CreateRetentionFixture(victims, children, populatedSearchData, out var victimIds, out var keptIds);
        var storeConnection = WriteObserver.GetStoreConnection(store);
        WarmFts(storeConnection);
        var internalExpected = MeasureControlInternalStatements(store, victimIds.AsEnumerable().Reverse().ToList(), retention: true);
        var statements = TraceOperation(store, () => store.PruneOldSnapshots(3));
        var logicalExpected = 10 + (19 * victims);
        Assert.Equal(logicalExpected + internalExpected, statements.Count);
        var counts = CountCategories(statements, ChildTableSet);
        Assert.Equal(1, counts.GetValueOrDefault("workspace-list"));
        Assert.Equal(1, counts.GetValueOrDefault("begin"));
        Assert.Equal(1, counts.GetValueOrDefault("complete-list"));
        Assert.Equal(1, counts.GetValueOrDefault("failed-list"));
        Assert.Equal(1, counts.GetValueOrDefault("pin-list"));
        Assert.Equal(1, counts.GetValueOrDefault("commit"));
        Assert.Equal(victims, counts.GetValueOrDefault("reference-delete"));
        foreach (var table in ChildTablesAtCurrentSchema)
            Assert.Equal(victims, counts.GetValueOrDefault($"child:{table}"));
        Assert.Equal(victims, counts.GetValueOrDefault("semantic-delete"));
        Assert.Equal(victims, counts.GetValueOrDefault("previous-pin-update"));
        Assert.Equal(victims, counts.GetValueOrDefault("parent-delete"));
        AssertGlobalSweepCounts(counts);
        Assert.Equal(internalExpected, counts.Where(static pair => pair.Key.StartsWith("internal:", StringComparison.Ordinal)).Sum(static pair => pair.Value));
        Assert.Equal(logicalExpected, counts.Where(static pair => !pair.Key.StartsWith("internal:", StringComparison.Ordinal)).Sum(static pair => pair.Value));
        AssertSingleSweepTail(statements);

        foreach (var id in victimIds)
            Assert.Null(store.LoadSnapshot(id));
        foreach (var id in keptIds)
            Assert.NotNull(store.LoadSnapshot(id));
        foreach (var table in ChildTablesAtCurrentSchema)
            Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql($"SELECT COUNT(*) FROM {table};"), CultureInfo.InvariantCulture));
        var remainingDeclarations = Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM declarations;"), CultureInfo.InvariantCulture);
        var remainingSymbols = Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols;"), CultureInfo.InvariantCulture);
        var remainingVersions = Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions;"), CultureInfo.InvariantCulture);
        var remainingDocuments = Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents;"), CultureInfo.InvariantCulture);
        Assert.Equal(0L, remainingDeclarations);
        Assert.Equal(0L, remainingSymbols);
        Assert.Equal(0L, remainingVersions);
        Assert.Equal(0L, remainingDocuments);
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM project_references;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM projects;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM source_fts WHERE snapshot_id LIKE 'victim-%';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbol_fts WHERE snapshot_id LIKE 'victim-%';"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());

        var retryStatements = TraceOperation(store, () => store.PruneOldSnapshots(3));
        Assert.Equal(5, retryStatements.Count);
        var retryCounts = CountCategories(retryStatements, ChildTableSet);
        Assert.Equal(1, retryCounts.GetValueOrDefault("workspace-list"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("begin"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("complete-list"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("failed-list"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("commit"));
        Assert.DoesNotContain(retryCounts.Keys, static key => key.StartsWith("global:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, 1024, false)]
    [InlineData(1, 1024, true)]
    [InlineData(8, 1, false)]
    [InlineData(8, 1, true)]
    [InlineData(8, 1024, false)]
    [InlineData(8, 1024, true)]
    public void OneSweepPerTransaction_Incomplete(int victims, int children, bool populatedSearchData)
    {
        using var store = CreateIncompleteFixture(victims, children, populatedSearchData, out var victimIds);
        var storeConnection = WriteObserver.GetStoreConnection(store);
        WarmFts(storeConnection);
        var internalExpected = MeasureControlInternalStatements(store, victimIds, retention: false);
        var statements = TraceOperation(store, store.DeleteIncompleteSnapshots);
        var logicalExpected = 7 + (19 * victims);
        Assert.Equal(logicalExpected + internalExpected, statements.Count);
        var counts = CountCategories(statements, ChildTableSet);
        Assert.Equal(1, counts.GetValueOrDefault("begin"));
        Assert.Equal(1, counts.GetValueOrDefault("incomplete-list"));
        Assert.Equal(1, counts.GetValueOrDefault("commit"));
        Assert.Equal(victims, counts.GetValueOrDefault("reference-delete"));
        foreach (var table in ChildTablesAtCurrentSchema)
            Assert.Equal(victims, counts.GetValueOrDefault($"child:{table}"));
        Assert.Equal(victims, counts.GetValueOrDefault("semantic-delete"));
        Assert.Equal(victims, counts.GetValueOrDefault("payload-pruned-update"));
        Assert.Equal(victims, counts.GetValueOrDefault("conditional-parent-delete"));
        AssertGlobalSweepCounts(counts);
        Assert.Equal(internalExpected, counts.Where(static pair => pair.Key.StartsWith("internal:", StringComparison.Ordinal)).Sum(static pair => pair.Value));
        Assert.Equal(logicalExpected, counts.Where(static pair => !pair.Key.StartsWith("internal:", StringComparison.Ordinal)).Sum(static pair => pair.Value));
        AssertSingleSweepTail(statements);

        foreach (var id in victimIds)
            Assert.Null(store.LoadSnapshot(id));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM declarations;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM symbols;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions;"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents;"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());

        var retryStatements = TraceOperation(store, store.DeleteIncompleteSnapshots);
        Assert.Equal(3, retryStatements.Count);
        var retryCounts = CountCategories(retryStatements, ChildTableSet);
        Assert.Equal(1, retryCounts.GetValueOrDefault("begin"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("incomplete-list"));
        Assert.Equal(1, retryCounts.GetValueOrDefault("commit"));
        Assert.DoesNotContain(retryCounts.Keys, static key => key.StartsWith("global:", StringComparison.Ordinal));
    }

    [Fact]
    public void OneSweepPerTransaction_Singleton()
    {
        using var store = OpenStore();
        const string workspaceId = "ws-singleton";
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        InsertComplete(store, "solo", workspaceId, baseTime);
        SeedVictimChildren(store, "solo", 1, false);
        var storeConnection = WriteObserver.GetStoreConnection(store);
        WarmFts(storeConnection);
        var internalExpected = MeasureControlInternalStatements(store, ["solo"], retention: true);
        var statements = TraceOperation(store, () => store.DeleteSnapshotData("solo"));
        var logicalExpected = 26;
        Assert.Equal(logicalExpected + internalExpected, statements.Count);
        var counts = CountCategories(statements, ChildTableSet);
        Assert.Equal(1, counts.GetValueOrDefault("begin"));
        Assert.Equal(1, counts.GetValueOrDefault("pin-check"));
        Assert.Equal(1, counts.GetValueOrDefault("reference-delete"));
        foreach (var table in ChildTablesAtCurrentSchema)
            Assert.Equal(1, counts.GetValueOrDefault($"child:{table}"));
        Assert.Equal(1, counts.GetValueOrDefault("semantic-delete"));
        Assert.Equal(1, counts.GetValueOrDefault("previous-pin-update"));
        Assert.Equal(1, counts.GetValueOrDefault("parent-delete"));
        Assert.Equal(1, counts.GetValueOrDefault("commit"));
        AssertGlobalSweepCounts(counts);
        Assert.Equal(internalExpected, counts.Where(static pair => pair.Key.StartsWith("internal:", StringComparison.Ordinal)).Sum(static pair => pair.Value));
        Assert.Equal(logicalExpected, counts.Where(static pair => !pair.Key.StartsWith("internal:", StringComparison.Ordinal)).Sum(static pair => pair.Value));
        AssertSingleSweepTail(statements);
        Assert.Null(store.LoadSnapshot("solo"));
        Assert.Empty(ForeignKeyViolations());
    }

    [Fact]
    public void OneSweepPerTransaction_EmptyAndAllPinnedArms()
    {
        using (var store = OpenStore())
        {
            const string workspaceId = "ws-empty";
            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 3; i++)
                InsertComplete(store, $"empty-{i}", workspaceId, baseTime.AddMinutes(i));
            var statements = TraceOperation(store, () => store.PruneOldSnapshots(3));
            Assert.Equal(5, statements.Count);
            var counts = CountCategories(statements, ChildTableSet);
            Assert.Equal(1, counts.GetValueOrDefault("workspace-list"));
            Assert.Equal(1, counts.GetValueOrDefault("begin"));
            Assert.Equal(1, counts.GetValueOrDefault("complete-list"));
            Assert.Equal(1, counts.GetValueOrDefault("failed-list"));
            Assert.Equal(1, counts.GetValueOrDefault("commit"));
            Assert.DoesNotContain(counts.Keys, static key => key.StartsWith("global:", StringComparison.Ordinal));
        }

        TestDatabase.Delete(_dbPath);
        using (var store = OpenStore())
        {
            const string workspaceId = "ws-all-pinned";
            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 4; i++)
                InsertComplete(store, $"pinned-{i}", workspaceId, baseTime.AddMinutes(i));
            store.SetPinnedSnapshot("pinned-0");
            var statements = TraceOperation(store, () => store.PruneOldSnapshots(3));
            Assert.Equal(6, statements.Count);
            var counts = CountCategories(statements, ChildTableSet);
            Assert.Equal(1, counts.GetValueOrDefault("workspace-list"));
            Assert.Equal(1, counts.GetValueOrDefault("begin"));
            Assert.Equal(1, counts.GetValueOrDefault("complete-list"));
            Assert.Equal(1, counts.GetValueOrDefault("failed-list"));
            Assert.Equal(1, counts.GetValueOrDefault("pin-list"));
            Assert.Equal(1, counts.GetValueOrDefault("commit"));
            Assert.DoesNotContain(counts.Keys, static key => key.StartsWith("global:", StringComparison.Ordinal));
            Assert.Equal(4, store.GetSnapshotIds(workspaceId).Count);
        }

        TestDatabase.Delete(_dbPath);
        using (var store = OpenStore())
        {
            var emptyStatements = TraceOperation(store, store.DeleteIncompleteSnapshots);
            Assert.Equal(3, emptyStatements.Count);
            var emptyCounts = CountCategories(emptyStatements, ChildTableSet);
            Assert.Equal(1, emptyCounts.GetValueOrDefault("begin"));
            Assert.Equal(1, emptyCounts.GetValueOrDefault("incomplete-list"));
            Assert.Equal(1, emptyCounts.GetValueOrDefault("commit"));
            Assert.DoesNotContain(emptyCounts.Keys, static key => key.StartsWith("global:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void LifecycleAndRollback_SharedDocumentsReferencesAndSearch()
    {
        using var store = OpenStore();
        const string workspaceId = "ws-shared";
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var sharedDoc = new DocumentVersion(System.Text.Encoding.UTF8.GetBytes("class Shared { void SharedToken() {} }"))
        {
            DocumentId = "shared-doc",
            FilePath = "src/Shared.cs",
            ContentHash = "shared-hash",
            Encoding = "utf-8",
            LineStarts = "[0]"
        };
        var onlyA = new DocumentVersion(System.Text.Encoding.UTF8.GetBytes("class OnlyA { void OnlyAToken() {} }"))
        {
            DocumentId = "a-doc",
            FilePath = "src/OnlyA.cs",
            ContentHash = "a-hash",
            Encoding = "utf-8",
            LineStarts = "[0]"
        };
        var onlyB = new DocumentVersion(System.Text.Encoding.UTF8.GetBytes("class OnlyB { void OnlyBToken() {} }"))
        {
            DocumentId = "b-doc",
            FilePath = "src/OnlyB.cs",
            ContentHash = "b-hash",
            Encoding = "utf-8",
            LineStarts = "[0]"
        };
        var a = MakeSnapshot("a", workspaceId, baseTime);
        a.Documents.AddRange([sharedDoc, onlyA]);
        a.Projects.Add(new ProjectRow { Name = "ProjA", References = ["RefA"] });
        store.SaveSnapshot(a);
        store.MarkSnapshotComplete("a");
        var b = MakeSnapshot("b", workspaceId, baseTime.AddHours(1));
        b.Documents.AddRange([sharedDoc, onlyB]);
        b.Projects.Add(new ProjectRow { Name = "ProjB", References = ["ProjA", "RefB"] });
        store.SaveSnapshot(b);
        store.MarkSnapshotComplete("b");
        store.BuildSearchIndex("a");
        store.BuildSearchIndex("b");

        Assert.Empty(ForeignKeyViolations());
        var statements = TraceOperation(store, () => store.PruneOldSnapshots(1));
        AssertSingleSweepTail(statements);

        Assert.Null(store.LoadSnapshot("a"));
        Assert.NotNull(store.LoadSnapshot("b"));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'shared-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions WHERE document_id = 'shared-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'a-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'b-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM document_versions WHERE document_id = 'b-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM snapshot_documents WHERE snapshot_id = 'b' AND document_version_id = 'shared-doc:shared-hash';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM projects WHERE snapshot_id = 'b' AND name = 'ProjB';"), CultureInfo.InvariantCulture));
        Assert.Equal(2L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM project_references pr JOIN projects p ON p.project_id = pr.project_id WHERE p.snapshot_id = 'b';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM projects WHERE snapshot_id = 'a';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM source_fts WHERE snapshot_id = 'a';"), CultureInfo.InvariantCulture));
        Assert.True(Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM source_fts WHERE snapshot_id = 'b';"), CultureInfo.InvariantCulture) >= 2);
        Assert.Contains(store.SearchSource("OnlyBToken", "b"), result => result.DocumentPath == "src/OnlyB.cs");
        Assert.Contains(store.SearchSource("SharedToken", "b"), result => result.DocumentPath == "src/Shared.cs");
        Assert.Empty(ForeignKeyViolations());
    }

    [Fact]
    public void LifecycleAndRollback_FailedHistoryAndMixedWorkspaces()
    {
        using var store = OpenStore();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        store.SaveSnapshot(MakeSnapshot("failed-old", "ws-failed-1", baseTime));
        store.MarkSnapshotFailed("failed-old", "failed_test", "old failure");
        InsertComplete(store, "complete-a", "ws-failed-1", baseTime.AddHours(1));
        store.SaveSnapshot(MakeSnapshot("failed-new", "ws-failed-2", baseTime.AddHours(2)));
        store.MarkSnapshotFailed("failed-new", "failed_test", "new failure");
        InsertInProgress(store, "in-progress-1", "ws-failed-2", baseTime.AddHours(3));
        SeedVictimChildren(store, "failed-old", 1, false);
        SeedVictimChildren(store, "failed-new", 1, false);
        SeedVictimChildren(store, "in-progress-1", 1, false);

        var statements = TraceOperation(store, store.DeleteIncompleteSnapshots);
        AssertSingleSweepTail(statements);
        var counts = CountCategories(statements, ChildTableSet);
        Assert.Equal(3, counts.GetValueOrDefault("reference-delete"));
        Assert.Equal(3, counts.GetValueOrDefault("payload-pruned-update"));
        Assert.Equal(3, counts.GetValueOrDefault("conditional-parent-delete"));
        AssertGlobalSweepCounts(counts);

        Assert.Null(store.LoadSnapshot("in-progress-1"));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT payload_pruned FROM snapshots WHERE snapshot_id = 'failed-old';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT payload_pruned FROM snapshots WHERE snapshot_id = 'failed-new';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM snapshots WHERE snapshot_id = 'complete-a';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM edges WHERE snapshot_id IN ('failed-old', 'failed-new', 'in-progress-1');"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());

        store.PruneOldSnapshots(3);
        Assert.Null(store.LoadSnapshot("failed-old"));
        Assert.NotNull(store.LoadSnapshot("failed-new"));
        Assert.Equal("failed-new", store.GetLatestSnapshotFailure("ws-failed-2")?.SnapshotId);
        Assert.Null(store.GetLatestSnapshotFailure("ws-failed-1"));
        Assert.Empty(ForeignKeyViolations());
    }

    [Fact]
    public void LifecycleAndRollback_PinsPreviousPinsAndRefusal()
    {
        using var store = OpenStore();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const string workspaceId = "ws-pins-lifecycle";
        InsertComplete(store, "snap-1", workspaceId, baseTime);
        SeedVictimChildren(store, "snap-1", 1, false);
        InsertComplete(store, "snap-2", workspaceId, baseTime.AddHours(1));
        InsertComplete(store, "snap-0", workspaceId, baseTime.AddHours(2));
        store.SetPinnedSnapshot("snap-1");
        store.SetPinnedSnapshot("snap-2");
        Assert.Equal("snap-1", store.GetPinnedSnapshot(workspaceId)!.PreviousPinnedSnapshotId);

        var statements = TraceOperation(store, () => store.PruneOldSnapshots(1));
        AssertSingleSweepTail(statements);
        Assert.Null(store.LoadSnapshot("snap-1"));
        Assert.NotNull(store.LoadSnapshot("snap-2"));
        Assert.Equal("snap-2", store.GetPinnedSnapshot(workspaceId)!.PinnedSnapshotId);
        Assert.Null(store.GetPinnedSnapshot(workspaceId)!.PreviousPinnedSnapshotId);
        Assert.Empty(ForeignKeyViolations());

        InsertComplete(store, "snap-3", workspaceId, baseTime.AddHours(3));
        SeedVictimChildren(store, "snap-3", 2, true);
        store.SetPinnedSnapshot("snap-3");
        var pinnedBefore = Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = 'snap-3';"), CultureInfo.InvariantCulture);
        Assert.Throws<InvalidOperationException>(() => store.DeleteSnapshotData("snap-3"));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM snapshots WHERE snapshot_id = 'snap-3';"), CultureInfo.InvariantCulture));
        Assert.Equal(pinnedBefore, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = 'snap-3';"), CultureInfo.InvariantCulture));

        var replacement = MakeSnapshot("snap-3", workspaceId, baseTime.AddHours(3));
        Assert.Throws<InvalidOperationException>(() => store.SaveSnapshot(replacement, replaceExisting: true));
        Assert.Equal(pinnedBefore, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = 'snap-3';"), CultureInfo.InvariantCulture));
        Assert.Empty(ForeignKeyViolations());
    }

    [Fact]
    public void LifecycleAndRollback_RebuildSemanticHistoryAndPromotion()
    {
        using var store = OpenStore();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const string workspaceId = "ws-rebuild";
        InsertComplete(store, "older", workspaceId, baseTime);
        InsertComplete(store, "target", workspaceId, baseTime.AddHours(1));
        SeedVictimChildren(store, "target", 1, false);
        store.SaveSemanticChanges("older", "target",
        [
            new SemanticChange
            {
                ChangeId = "to-target",
                FromSnapshotId = "older",
                ToSnapshotId = "target",
                ChangeType = "symbol_changed",
                SymbolId = "target-sym-1",
                CreatedAtUtc = baseTime
            }
        ]);
        store.SaveSemanticChanges("target", "older",
        [
            new SemanticChange
            {
                ChangeId = "from-target",
                FromSnapshotId = "target",
                ToSnapshotId = "older",
                ChangeType = "symbol_changed",
                SymbolId = "target-sym-1",
                CreatedAtUtc = baseTime
            }
        ]);
        var newDoc = new DocumentVersion(System.Text.Encoding.UTF8.GetBytes("class Rebuilt { void RebuiltToken() {} }"))
        {
            DocumentId = "rebuilt-doc",
            FilePath = "src/Rebuilt.cs",
            ContentHash = "rebuilt-hash",
            Encoding = "utf-8",
            LineStarts = "[0]"
        };
        var rebuilt = MakeSnapshot("target", workspaceId, baseTime.AddHours(2));
        rebuilt.Documents.Add(newDoc);
        rebuilt.Projects.Add(new ProjectRow { Name = "RebuiltProj", References = ["RefRebuilt"] });
        var rebuildStatements = TraceOperation(store, () => store.SaveSnapshot(rebuilt, replaceExisting: true));
        AssertSingleSweepBlock(rebuildStatements, allowUnknown: true);
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM semantic_changes WHERE change_id = 'to-target';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM semantic_changes WHERE change_id = 'from-target';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'rebuilt-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'target-doc-1';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = 'target';"), CultureInfo.InvariantCulture));

        store.MarkSnapshotComplete("target");
        InsertComplete(store, "pin-holder", workspaceId, baseTime.AddHours(3));
        store.SetPinnedSnapshot("target");
        store.SetPinnedSnapshot("pin-holder");
        Assert.Equal("target", store.GetPinnedSnapshot(workspaceId)!.PreviousPinnedSnapshotId);

        InsertInProgress(store, "staging", workspaceId, baseTime.AddHours(4));
        using (var connection = OpenFixtureConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO documents (document_id, relative_path) VALUES ('staging-doc', 'src/Staging.cs');
                INSERT INTO document_versions
                    (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                VALUES ('staging-v', 'staging-doc', 'staging-hash',
                        CAST('class Staging { void StagingToken() {} }' AS BLOB), 'utf-8', 36, '[0]', 0, 'source');
                INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES ('staging', 'staging-v');
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES ('staging-sym', 'T:Staging', 'asm', 'Type');
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                VALUES ('staging', 'staging-sym', 'global::Staging', 'global::Staging', NULL);
                """;
            command.ExecuteNonQuery();
        }
        store.SaveEdges("staging",
        [
            new EdgeRecord
            {
                SourceSymbolId = "staging-sym",
                TargetSymbolId = "other",
                Kind = "Calls",
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0"
            }
        ]);

        var promoteStatements = TraceOperation(store, () =>
            store.PromoteAndCompleteIndex("staging", "target", CancellationToken.None));
        AssertSingleSweepBlock(promoteStatements, allowUnknown: true);
        Assert.Null(store.LoadSnapshot("staging"));
        var promoted = store.LoadSnapshot("target");
        Assert.NotNull(promoted);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus("target", workspaceId));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'staging-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM documents WHERE document_id = 'rebuilt-doc';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = 'target' AND source_symbol_id = 'staging-sym';"), CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM snapshot_documents WHERE snapshot_id = 'target' AND document_version_id = 'staging-v';"), CultureInfo.InvariantCulture));
        Assert.Equal(0L, Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM source_fts WHERE snapshot_id = 'staging';"), CultureInfo.InvariantCulture));
        Assert.True(Convert.ToInt64(ExecuteScalarSql("SELECT COUNT(*) FROM source_fts WHERE snapshot_id = 'target';"), CultureInfo.InvariantCulture) >= 1);
        Assert.Equal("target", store.GetPinnedSnapshot(workspaceId)!.PreviousPinnedSnapshotId);
        Assert.Equal("pin-holder", store.GetPinnedSnapshot(workspaceId)!.PinnedSnapshotId);
        Assert.Contains(store.SearchSource("StagingToken", "target"), result => result.DocumentPath == "src/Staging.cs");
        Assert.Empty(ForeignKeyViolations());
    }

    [Fact]
    public void LifecycleAndRollback_LateSweepFailureRollsBackAndRetrySucceeds()
    {
        using var store = CreateRetentionFixture(2, 1, false, out var victimIds, out var keptIds);
        var beforeRows = ReadAllRows();
        ExecuteSql("""
            CREATE TRIGGER abort_late_global_delete
            BEFORE DELETE ON documents
            WHEN OLD.document_id = 'victim-1-doc-1'
            BEGIN
                SELECT RAISE(ABORT, 'late global delete failed');
            END;
            """);

        var failureStatements = TraceFailingOperation(store, () => store.PruneOldSnapshots(3));
        Assert.Contains(failureStatements, sql => sql.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(failureStatements, sql => sql.StartsWith("DELETE FROM declarations WHERE NOT EXISTS", StringComparison.Ordinal));
        Assert.Contains(failureStatements, sql => sql.StartsWith("DELETE FROM documents WHERE NOT EXISTS", StringComparison.Ordinal));
        Assert.Equal(beforeRows, ReadAllRows());
        foreach (var id in victimIds)
            Assert.NotNull(store.LoadSnapshot(id));
        foreach (var id in keptIds)
            Assert.NotNull(store.LoadSnapshot(id));
        Assert.Empty(ForeignKeyViolations());

        ExecuteSql("DROP TRIGGER abort_late_global_delete;");
        var retryStatements = TraceOperation(store, () => store.PruneOldSnapshots(3));
        AssertSingleSweepTail(retryStatements);
        foreach (var id in victimIds)
            Assert.Null(store.LoadSnapshot(id));
        foreach (var id in keptIds)
            Assert.NotNull(store.LoadSnapshot(id));
        Assert.Empty(ForeignKeyViolations());
    }

    private Dictionary<string, List<string>> ReadAllRows()
    {
        using var connection = OpenFixtureConnection();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = list.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\";";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(string.Join('|', values.Select(static value => value switch
                {
                    null => "<null>",
                    DBNull => "<null>",
                    byte[] bytes => "0x" + Convert.ToHexString(bytes),
                    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                    _ => value.ToString() ?? string.Empty
                })));
            }
            rows.Sort(StringComparer.Ordinal);
            result[table] = rows;
        }
        return result;
    }

    [Fact]
    public void CleanupTransactionOrder()
    {
        using (var store = CreateRetentionFixture(2, 1, false, out _, out _))
        {
            var statements = TraceOperation(store, () => store.PruneOldSnapshots(3));
            AssertSingleSweepTail(statements);
            Assert.Equal(1, statements.Count(sql => sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(1, statements.Count(sql => sql.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase)));
            Assert.DoesNotContain(statements, sql => sql.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase));
            var workspaceListIndex = statements.FindIndex(sql => sql.StartsWith("SELECT DISTINCT workspace_id FROM snapshots", StringComparison.Ordinal));
            var beginIndex = statements.FindIndex(sql => sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase));
            Assert.True(workspaceListIndex >= 0 && workspaceListIndex < beginIndex);
            var firstVictimIndex = statements.FindIndex(sql => sql.StartsWith("DELETE FROM project_references", StringComparison.Ordinal));
            var sweepIndex = statements.FindIndex(sql => sql.StartsWith("DELETE FROM declarations WHERE NOT EXISTS", StringComparison.Ordinal));
            Assert.True(firstVictimIndex > beginIndex && sweepIndex > firstVictimIndex);
            var parentDeleteIndices = statements
                .Select((sql, index) => (sql, index))
                .Where(static item => CategoryOf(item.sql, ChildTableSet) == "parent-delete")
                .Select(static item => item.index)
                .ToList();
            Assert.Equal(2, parentDeleteIndices.Count);
            Assert.All(parentDeleteIndices, index => Assert.True(index < sweepIndex));
        }

        TestDatabase.Delete(_dbPath);
        using (var store = CreateIncompleteFixture(2, 1, false, out _))
        {
            var statements = TraceOperation(store, store.DeleteIncompleteSnapshots);
            AssertSingleSweepTail(statements);
            Assert.Equal(1, statements.Count(sql => sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(1, statements.Count(sql => sql.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase)));
            Assert.DoesNotContain(statements, sql => sql.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase));
            var beginIndex = statements.FindIndex(sql => sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase));
            var listIndex = statements.FindIndex(sql => sql.StartsWith("SELECT snapshot_id", StringComparison.Ordinal) && sql.Contains("payload_pruned", StringComparison.Ordinal));
            var sweepIndex = statements.FindIndex(sql => sql.StartsWith("DELETE FROM declarations WHERE NOT EXISTS", StringComparison.Ordinal));
            Assert.True(beginIndex >= 0 && listIndex > beginIndex && sweepIndex > listIndex);
        }
    }

    [Fact]
    public void CleanupOwnership()
    {
        var root = TestRepoRoot.Find();
        var productionFiles = new[]
        {
            "src/Storage/SnapshotPruner.cs",
            "src/Storage/SnapshotLifecycleStore.cs"
        };
        var trees = productionFiles
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, file)), path: file))
            .ToArray();
        var compilation = Compile(trees);
        AssertOwnershipCompiles(compilation);
        var violations = AnalyzeOwnership(compilation, trees);
        Assert.True(violations.Count == 0, string.Join("\n", violations));

        var sweepInLoopTree = ParseSpecimen(SpecimenWithSweepInLoop);
        var sweepInLoopCompilation = Compile([sweepInLoopTree]);
        AssertOwnershipCompiles(sweepInLoopCompilation);
        Assert.Contains("sweep-in-control-flow", AnalyzeOwnership(sweepInLoopCompilation, [sweepInLoopTree]));

        var brokenTransactionsTree = ParseSpecimen(SpecimenWithBrokenTransactions);
        var brokenTransactionsCompilation = Compile([brokenTransactionsTree]);
        AssertOwnershipCompiles(brokenTransactionsCompilation);
        Assert.Contains("tx-owner:rollback:PruneWorkspace", AnalyzeOwnership(brokenTransactionsCompilation, [brokenTransactionsTree]));

        var rebuildTransactionTree = ParseSpecimen(SpecimenWithRebuildTransaction);
        var rebuildTransactionCompilation = Compile([rebuildTransactionTree]);
        AssertOwnershipCompiles(rebuildTransactionCompilation);
        Assert.Contains("rebuild-tx", AnalyzeOwnership(rebuildTransactionCompilation, [rebuildTransactionTree]));

        var promoteSweepTree = ParseSpecimen(SpecimenWithPromoteSweep);
        var promoteSweepCompilation = Compile([promoteSweepTree]);
        AssertOwnershipCompiles(promoteSweepCompilation);
        Assert.Contains("promote-direct-sweep", AnalyzeOwnership(promoteSweepCompilation, [promoteSweepTree]));
    }

    private static SyntaxTree ParseSpecimen(string text)
    {
        return CSharpSyntaxTree.ParseText(text, path: "specimen.cs");
    }

    private static List<string> SnapshotCompilationErrors(CSharpCompilation compilation)
    {
        return [.. compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.ToString())];
    }

    private static void AssertOwnershipCompiles(CSharpCompilation compilation)
    {
        var errors = SnapshotCompilationErrors(compilation);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    private static CSharpCompilation Compile(SyntaxTree[] trees)
    {
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists).Select(path => MetadataReference.CreateFromFile(path)));
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteConnection).Assembly.Location));
        var lurpAssembly = Path.Combine(Path.GetDirectoryName(typeof(SqliteIndexStore).Assembly.Location)!, "Lurp.dll");
        if (File.Exists(lurpAssembly))
            references.Add(MetadataReference.CreateFromFile(lurpAssembly));
        var globalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Globalization;
            global using System.IO;
            global using System.Linq;
            global using System.Text;
            global using System.Text.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using Lurp.Helpers;
            global using Lurp.Shared;
            global using Lurp.Storage;
            """);
        return CSharpCompilation.Create("Lurp.Tests", trees.Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static List<string> AnalyzeOwnership(CSharpCompilation compilation, SyntaxTree[] trees)
    {
        var violations = new List<string>();
        var classDeclarations = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Where(cls => cls.Identifier.ValueText == "SnapshotPruner")
            .ToList();
        if (classDeclarations.Count != 1)
        {
            violations.Add("snapshot-pruner-class");
            return violations;
        }

        var classSyntax = classDeclarations[0];
        var classModel = compilation.GetSemanticModel(classSyntax.SyntaxTree);
        var classSymbol = classModel.GetDeclaredSymbol(classSyntax);
        if (classSymbol == null)
        {
            violations.Add("snapshot-pruner-symbol");
            return violations;
        }

        var sweepMethods = classSymbol.GetMembers("SweepOrphanedFacts").OfType<IMethodSymbol>().ToList();
        if (sweepMethods.Count != 1)
        {
            violations.Add("missing-shared-sweep");
            return violations;
        }
        var sweepMethod = sweepMethods[0];
        var methods = classSymbol.GetMembers().OfType<IMethodSymbol>().ToList();
        foreach (var required in new[] { "PruneWorkspace", "DeleteIncompleteSnapshots", "DeleteSnapshotData", "DeleteSnapshotForRebuild", "PromoteSnapshot" })
        {
            if (!methods.Any(method => method.Name == required))
                violations.Add($"missing-method:{required}");
        }
        if (violations.Count > 0)
            return violations;
        IMethodSymbol SelectMethod(string name) => name == "DeleteSnapshotData"
            ? methods.First(method => method.Name == name && method.Parameters.Length == 1 && method.Parameters[0].Type.Name == "String")
            : methods.First(method => method.Name == name);

        var invocationSites = new List<(IMethodSymbol Owner, InvocationExpressionSyntax Invocation, SemanticModel Model)>();
        foreach (var invocation in classSyntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == "nameof")
                continue;
            var model = compilation.GetSemanticModel(invocation.SyntaxTree);
            var info = model.GetSymbolInfo(invocation);
            var symbol = info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
            if (symbol == null)
            {
                violations.Add($"unbound-invocation:{invocation}");
                continue;
            }
            if (!SymbolEqualityComparer.Default.Equals(symbol.OriginalDefinition, sweepMethod.OriginalDefinition))
                continue;
            var ownerDeclaration = invocation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
            var owner = ownerDeclaration == null ? null : model.GetDeclaredSymbol(ownerDeclaration) as IMethodSymbol;
            if (owner == null)
            {
                violations.Add("sweep-without-owner");
                continue;
            }
            if (invocation.Ancestors().TakeWhile(ancestor => ancestor != ownerDeclaration)
                .Any(ancestor => ancestor is ForEachStatementSyntax or ForEachVariableStatementSyntax
                    or ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or IfStatementSyntax or ConditionalExpressionSyntax))
                violations.Add("sweep-in-control-flow");
            invocationSites.Add((owner, invocation, model));
        }

        var owners = invocationSites.Select(site => site.Owner.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();
        if (!owners.SequenceEqual(ExpectedSweepOwners, StringComparer.Ordinal))
            violations.Add("sweep-owner-set");
        foreach (var group in invocationSites.GroupBy(site => site.Owner.Name, StringComparer.Ordinal))
        {
            if (group.Count() != 1)
                violations.Add($"sweep-count:{group.Key}");
        }

        var transactionOwners = new[] { "PruneWorkspace", "DeleteIncompleteSnapshots", "DeleteSnapshotData" };
        foreach (var methodName in transactionOwners)
        {
            var method = SelectMethod(methodName);
            var declaration = method.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).OfType<MethodDeclarationSyntax>().FirstOrDefault();
            if (declaration == null)
            {
                violations.Add($"missing-declaration:{methodName}");
                continue;
            }
            var model = compilation.GetSemanticModel(declaration.SyntaxTree);
            var names = declaration.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol
                    ?? model.GetSymbolInfo(invocation).CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault())
                .Where(static symbol => symbol != null)
                .Select(symbol => symbol!.Name)
                .ToList();
            if (names.Count(name => name == "BeginTransaction") != 1)
                violations.Add($"tx-owner:begin:{methodName}");
            if (!names.Contains("Commit"))
                violations.Add($"tx-owner:commit:{methodName}");
            if (names.Count(name => name == "Rollback") != 1)
                violations.Add($"tx-owner:rollback:{methodName}");
        }

        var rebuildMethod = SelectMethod("DeleteSnapshotForRebuild");
        var rebuildDeclaration = rebuildMethod.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (rebuildDeclaration == null)
        {
            violations.Add("missing-declaration:DeleteSnapshotForRebuild");
        }
        else
        {
            var model = compilation.GetSemanticModel(rebuildDeclaration.SyntaxTree);
            var names = rebuildDeclaration.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol
                    ?? model.GetSymbolInfo(invocation).CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault())
                .Where(static symbol => symbol != null)
                .Select(symbol => symbol!.Name)
                .ToList();
            if (names.Any(static name => name is "BeginTransaction" or "Commit" or "Rollback"))
                violations.Add("rebuild-tx");
            if (!rebuildDeclaration.ParameterList.Parameters.Any(parameter =>
                    model.GetDeclaredSymbol(parameter) is IParameterSymbol parameterSymbol
                    && parameterSymbol.Type.Name == "SqliteTransaction"))
                violations.Add("rebuild-transaction-parameter");
        }

        var promoteDeclaration = SelectMethod("PromoteSnapshot").DeclaringSyntaxReferences
            .Select(reference => reference.GetSyntax()).OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (promoteDeclaration == null)
        {
            violations.Add("missing-declaration:PromoteSnapshot");
        }
        else
        {
            var model = compilation.GetSemanticModel(promoteDeclaration.SyntaxTree);
            var symbols = promoteDeclaration.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol
                    ?? model.GetSymbolInfo(invocation).CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault())
                .Where(static symbol => symbol != null)
                .Select(static symbol => symbol!)
                .ToList();
            if (symbols.Any(symbol => SymbolEqualityComparer.Default.Equals(symbol.OriginalDefinition, sweepMethod.OriginalDefinition)))
                violations.Add("promote-direct-sweep");
            if (symbols.Count(symbol => symbol.Name == "DeleteSnapshotForRebuild") != 1)
                violations.Add("promote-rebuild-count");
        }

        return violations;
    }

    private const string SpecimenWithSweepInLoop = """
        using Microsoft.Data.Sqlite;
        using System.Collections.Generic;
        namespace Lurp.Storage;
        internal sealed class SnapshotPruner(SqliteConnection connection)
        {
            private static void SweepOrphanedFacts(SqliteCommand cmd) { }
            private void PruneWorkspace(string id, int keep)
            {
                using var tx = connection.BeginTransaction();
                var ids = new List<string>();
                foreach (var sid in ids)
                {
                    using var cmd = connection.CreateCommand();
                    SweepOrphanedFacts(cmd);
                }
                tx.Commit();
                tx.Rollback();
            }
            private void DeleteIncompleteSnapshots()
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotData(string id)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotForRebuild(string id, SqliteTransaction tx)
            {
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
            }
            internal void PromoteSnapshot(string staging, string target, SqliteTransaction tx)
            {
                DeleteSnapshotForRebuild(target, tx);
            }
        }
        """;

    private const string SpecimenWithBrokenTransactions = """
        using Microsoft.Data.Sqlite;
        namespace Lurp.Storage;
        internal sealed class SnapshotPruner(SqliteConnection connection)
        {
            private static void SweepOrphanedFacts(SqliteCommand cmd) { }
            private void PruneWorkspace(string id, int keep)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
            }
            private void DeleteIncompleteSnapshots()
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotData(string id)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotForRebuild(string id, SqliteTransaction tx)
            {
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
            }
            internal void PromoteSnapshot(string staging, string target, SqliteTransaction tx)
            {
                DeleteSnapshotForRebuild(target, tx);
            }
        }
        """;

    private const string SpecimenWithRebuildTransaction = """
        using Microsoft.Data.Sqlite;
        namespace Lurp.Storage;
        internal sealed class SnapshotPruner(SqliteConnection connection)
        {
            private static void SweepOrphanedFacts(SqliteCommand cmd) { }
            private void PruneWorkspace(string id, int keep)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            private void DeleteIncompleteSnapshots()
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotData(string id)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotForRebuild(string id, SqliteTransaction tx)
            {
                using var own = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                own.Commit();
            }
            internal void PromoteSnapshot(string staging, string target, SqliteTransaction tx)
            {
                DeleteSnapshotForRebuild(target, tx);
            }
        }
        """;

    private const string SpecimenWithPromoteSweep = """
        using Microsoft.Data.Sqlite;
        namespace Lurp.Storage;
        internal sealed class SnapshotPruner(SqliteConnection connection)
        {
            private static void SweepOrphanedFacts(SqliteCommand cmd) { }
            private void PruneWorkspace(string id, int keep)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            private void DeleteIncompleteSnapshots()
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotData(string id)
            {
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
                tx.Commit();
                tx.Rollback();
            }
            internal void DeleteSnapshotForRebuild(string id, SqliteTransaction tx)
            {
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
            }
            internal void PromoteSnapshot(string staging, string target, SqliteTransaction tx)
            {
                DeleteSnapshotForRebuild(target, tx);
                using var cmd = connection.CreateCommand();
                SweepOrphanedFacts(cmd);
            }
        }
        """;
}
