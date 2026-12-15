using Lurp.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Lurp.Tests;

internal sealed class WriteEvent
{
    public int Sequence { get; init; }
    public int StatementIndex { get; init; }
    public string Sql { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Table { get; init; } = string.Empty;
    public string Operation { get; init; } = string.Empty;
    public string OldJson { get; init; } = string.Empty;
    public string NewJson { get; init; } = string.Empty;
    public string Snapshot { get; init; } = string.Empty;
    public int TransactionId { get; init; }
    public string? OldKey { get; internal set; }
    public string? NewKey { get; internal set; }
    public string? ParentEdgeKey { get; init; }
    public bool IsFts { get; init; }
    public bool IsFtsContent { get; init; }
    public bool IsMaintenance { get; init; }
    public long? FtsRowId { get; init; }
}

internal sealed class ObservedStatement
{
    public int Index { get; init; }
    public string Sql { get; init; } = string.Empty;
    public int TransactionId { get; init; }
    public string Kind { get; init; } = "other";
}

internal sealed class ObservedTransaction
{
    public int Id { get; init; }
    public int BeginStatement { get; init; }
    public int? EndStatement { get; set; }
    public bool Committed { get; set; }
    public bool RolledBack { get; set; }
}

internal sealed class ObserverMarker
{
    public string Name { get; init; } = string.Empty;
    public int StatementCount { get; init; }
    public int EventCount { get; init; }
}

internal sealed class WriteObserver : IDisposable
{
    private const int SqliteInsert = 18;
    private const int SqliteDelete = 9;
    private const int SqliteUpdate = 23;
    public const char KeySeparator = '\u001f';

    private static readonly string[] ObservedTables =
    [
        "snapshot_declarations", "snapshot_symbols", "symbol_target_frameworks", "edges", "edge_sites",
        "snapshot_graph_nodes", "diagnostics", "annotations", "binding_incompleteness", "source_fts", "symbol_fts"
    ];

    private static readonly Dictionary<string, string[]> KeyColumns = new(StringComparer.Ordinal)
    {
        ["snapshots"] = ["snapshot_id"],
        ["workspaces"] = ["workspace_id"],
        ["projects"] = ["project_id"],
        ["project_references"] = ["project_id", "referenced_project_name"],
        ["documents"] = ["document_id"],
        ["document_versions"] = ["document_version_id"],
        ["snapshot_documents"] = ["snapshot_id", "document_version_id"],
        ["symbols"] = ["symbol_id"],
        ["declarations"] = ["declaration_id"],
        ["snapshot_declarations"] = ["snapshot_id", "declaration_id"],
        ["snapshot_symbols"] = ["snapshot_id", "symbol_id"],
        ["symbol_target_frameworks"] = ["snapshot_id", "symbol_id", "tfm"],
        ["edges"] = ["snapshot_id", "source_symbol_id", "target_symbol_id", "kind"],
        ["edge_sites"] = ["edge_id", "provenance", "document_path", "start_line", "start_column", "end_line", "end_column"],
        ["snapshot_graph_nodes"] = ["snapshot_id", "node_id"],
        ["diagnostics"] = ["snapshot_id", "project_name", "document_path", "severity", "id", "message", "start_line", "start_column", "end_line", "end_column"],
        ["annotations"] = ["snapshot_id", "symbol_id", "kind", "value", "document_path"],
        ["binding_incompleteness"] = ["snapshot_id", "project_name", "document_path", "reason"],
        ["snapshot_excluded_symbols"] = ["snapshot_id", "project_name", "symbol_id"],
        ["snapshot_timings"] = ["snapshot_id", "step_name"],
        ["snapshot_metrics"] = ["snapshot_id", "metric_name"],
        ["semantic_changes"] = ["change_id"],
        ["extractors"] = ["name"],
        ["snapshot_pins"] = ["workspace_id"],
        ["snapshot_build_inputs"] = ["snapshot_id", "normalized_path"],
        ["workspace_annotations"] = ["annotation_id"],
        ["graph_nodes"] = ["node_id"],
        ["schema_metadata"] = ["version"]
    };

    private readonly SqliteConnection _connection;
    private readonly List<string> _triggerNames = [];
    private readonly Dictionary<string, List<string>> _tableColumns = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _edgeKeysByRowId = new();
    private readonly Dictionary<long, string> _ftsKeys = new();
    private readonly List<WriteEvent> _events = [];
    private readonly List<ObservedStatement> _statements = [];
    private readonly List<ObservedTransaction> _transactions = [];
    private readonly List<ObserverMarker> _markers = [];
    private readonly strdelegate_trace _traceCallback;
    private readonly strdelegate_update _updateCallback;
    private int _currentStatementIndex = -1;
    private string _currentSql = string.Empty;
    private int _currentTransactionId;
    private int _nextTransactionId;
    private int _nextSequence;
    private bool _active;
    private bool _disposed;

    public SqliteConnection Connection => _connection;
    public IReadOnlyList<WriteEvent> Events => _events;
    public IReadOnlyList<ObservedStatement> Statements => _statements;
    public IReadOnlyList<ObservedTransaction> Transactions => _transactions;
    public IReadOnlyList<ObserverMarker> Markers => _markers;
    public Dictionary<string, long> BeforeCounts { get; private set; } = new(StringComparer.Ordinal);
    public Dictionary<long, string> BeforeFtsKeys { get; } = new();

    private WriteObserver(SqliteIndexStore store)
    {
        _connection = GetStoreConnection(store);
        _traceCallback = OnTrace;
        _updateCallback = OnUpdate;
    }

    public static WriteObserver Attach(SqliteIndexStore store)
    {
        var observer = new WriteObserver(store);
        observer.Install();
        return observer;
    }

    public static SqliteConnection GetStoreConnection(SqliteIndexStore store)
    {
        var field = typeof(SqliteIndexStore).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("SqliteIndexStore connection field not found.");
        return field.GetValue(store) as SqliteConnection
            ?? throw new InvalidOperationException("SqliteIndexStore is not open.");
    }

    private void Install()
    {
        _connection.CreateFunction<string, string, string, string, string, int>("__lurp_observe", Observe);
        _connection.CreateFunction<long, string, int>("__lurp_edge_map", MapEdge);

        var tables = new List<string>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = """
                SELECT name FROM sqlite_master
                WHERE type = 'table'
                  AND name NOT LIKE 'sqlite_%'
                  AND name NOT LIKE '%_fts%'
                  AND name <> 'source_fts'
                  AND name <> 'symbol_fts'
                ORDER BY name;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        foreach (var table in tables)
        {
            var columns = ReadColumns(table);
            _tableColumns[table] = columns;
            if (columns.Count == 0)
                continue;
            var insertNew = KeyJson("new", table, columns);
            var updateOld = KeyJson("old", table, columns);
            var updateNew = KeyJson("new", table, columns);
            var deleteOld = KeyJson("old", table, columns);
            var insertSnapshot = SnapshotExpression("new", columns);
            var updateSnapshot = SnapshotExpression("new", columns);
            var deleteSnapshot = SnapshotExpression("old", columns);
            CreateTrigger($"{table}_ai", $"""
                CREATE TEMP TRIGGER "__lurp_obs_{table}_ai" AFTER INSERT ON "{table}"
                BEGIN
                    SELECT __lurp_observe('{table}', 'INSERT', '', {insertNew}, {insertSnapshot});
                END;
                """);
            CreateTrigger($"{table}_au", $"""
                CREATE TEMP TRIGGER "__lurp_obs_{table}_au" AFTER UPDATE ON "{table}"
                BEGIN
                    SELECT __lurp_observe('{table}', 'UPDATE', {updateOld}, {updateNew}, {updateSnapshot});
                END;
                """);
            CreateTrigger($"{table}_ad", $"""
                CREATE TEMP TRIGGER "__lurp_obs_{table}_ad" AFTER DELETE ON "{table}"
                BEGIN
                    SELECT __lurp_observe('{table}', 'DELETE', {deleteOld}, '', {deleteSnapshot});
                END;
                """);
            if (table == "edges")
            {
                CreateTrigger("edges_bd", """
                    CREATE TEMP TRIGGER "__lurp_obs_edges_bd" BEFORE DELETE ON "edges"
                    BEGIN
                        SELECT __lurp_edge_map(old.edge_id, json_object(
                            'snapshot_id', old.snapshot_id,
                            'source_symbol_id', old.source_symbol_id,
                            'target_symbol_id', old.target_symbol_id,
                            'kind', old.kind));
                    END;
                    """);
            }
        }

        BeforeCounts = ReadCounts(_connection);
        ReadFtsInventory();

        _active = true;
        raw.sqlite3_trace(_connection.Handle, _traceCallback, new object());
        raw.sqlite3_update_hook(_connection.Handle, _updateCallback, new object());
    }

    private List<string> ReadColumns(string table)
    {
        var columns = new List<string>();
        using var command = _connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static string KeyJson(string alias, string table, IReadOnlyList<string> columns)
    {
        var keys = KeyColumns.TryGetValue(table, out var known)
            ? known.Where(columns.Contains).ToArray()
            : columns.Where(column => !column.Contains("content", StringComparison.Ordinal)).ToArray();
        if (table == "edges" && columns.Contains("edge_id"))
            keys = [.. keys, "edge_id"];
        if (keys.Length == 0)
            keys = [.. columns.Take(1)];
        var parts = keys.Select(column =>
            $"'{EscapeSql(column)}', CASE WHEN typeof({alias}.\"{column}\") = 'blob' THEN hex({alias}.\"{column}\") ELSE {alias}.\"{column}\" END");
        return $"json_object({string.Join(", ", parts)})";
    }

    private static string SnapshotExpression(string alias, IReadOnlyList<string> columns)
    {
        if (columns.Contains("snapshot_id"))
            return $"COALESCE({alias}.\"snapshot_id\", '')";
        if (columns.Contains("workspace_id"))
            return $"COALESCE({alias}.\"workspace_id\", '')";
        return "''";
    }

    private static string EscapeSql(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private void CreateTrigger(string name, string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        _triggerNames.Add("__lurp_obs_" + name);
    }

    private int Observe(string table, string operation, string oldJson, string newJson, string snapshot)
    {
        if (!_active)
            return 0;
        var sequence = _nextSequence++;
        var oldKey = string.IsNullOrEmpty(oldJson) ? null : ComputeKey(table, oldJson);
        var newKey = string.IsNullOrEmpty(newJson) ? null : ComputeKey(table, newJson);
        string? parentEdgeKey = null;
        if (table == "edge_sites")
        {
            var rowJson = operation == "DELETE" ? oldJson : newJson;
            parentEdgeKey = ResolveEdgeKey(rowJson);
        }
        var evt = new WriteEvent
        {
            Sequence = sequence,
            StatementIndex = _currentStatementIndex,
            Sql = _currentSql,
            Source = SourceOf(_currentSql, table),
            Table = table,
            Operation = operation,
            OldJson = oldJson,
            NewJson = newJson,
            Snapshot = snapshot,
            TransactionId = _currentTransactionId,
            OldKey = oldKey,
            NewKey = newKey,
            ParentEdgeKey = parentEdgeKey,
            IsFts = false,
            IsFtsContent = false,
            IsMaintenance = false
        };
        if (table == "edges")
        {
            var rowJson = operation == "DELETE" ? oldJson : newJson;
            if (!string.IsNullOrEmpty(rowJson))
                RememberEdge(rowJson);
        }
        if (table == "edge_sites")
            evt = new WriteEvent
            {
                Sequence = evt.Sequence,
                StatementIndex = evt.StatementIndex,
                Sql = evt.Sql,
                Table = evt.Table,
                Operation = evt.Operation,
                OldJson = evt.OldJson,
                NewJson = evt.NewJson,
                Snapshot = evt.Snapshot,
                TransactionId = evt.TransactionId,
                Source = SourceOf(_currentSql, table),
                OldKey = BuildSiteKey(parentEdgeKey, operation == "DELETE" ? oldJson : string.Empty, oldKey),
                NewKey = BuildSiteKey(parentEdgeKey, operation == "DELETE" ? string.Empty : newJson, newKey),
                ParentEdgeKey = parentEdgeKey,
                IsFts = false,
                IsFtsContent = false,
                IsMaintenance = false
            };
        _events.Add(evt);
        return 0;
    }

    private int MapEdge(long edgeId, string keyJson)
    {
        if (_active && !string.IsNullOrEmpty(keyJson))
            _edgeKeysByRowId[edgeId] = EdgeKeyFromRow(Parse(keyJson));
        return 0;
    }

    private void RememberEdge(string rowJson)
    {
        var row = Parse(rowJson);
        if (row.TryGetProperty("edge_id", out var idElement) && idElement.TryGetInt64(out var edgeId))
            _edgeKeysByRowId[edgeId] = EdgeKeyFromRow(row);
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private string? ResolveEdgeKey(string? rowJson)
    {
        if (string.IsNullOrEmpty(rowJson))
            return null;
        var row = Parse(rowJson);
        if (row.TryGetProperty("edge_id", out var idElement) && idElement.TryGetInt64(out var edgeId)
            && _edgeKeysByRowId.TryGetValue(edgeId, out var key))
            return key;
        return null;
    }

    private string? ComputeKey(string table, string rowJson)
    {
        var row = Parse(rowJson);
        if (table == "source_fts" || table == "symbol_fts")
            return FtsKeyFromRow(table, row);
        if (table == "edge_sites")
        {
            var parent = ResolveEdgeKey(rowJson) ?? JoinKey("edge", row.TryGetProperty("edge_id", out var e) ? e.ToString() : "");
            return BuildSiteKey(parent, rowJson, null);
        }
        var keys = KeyColumns.TryGetValue(table, out var known)
            ? known
            : RowPropertyNames(row).ToArray();
        if (table == "edges")
            return EdgeKeyFromRow(row);
        var parts = new List<string>(keys.Length);
        foreach (var key in keys)
            parts.Add(row.TryGetProperty(key, out var value) ? ValueText(value) : string.Empty);
        return JoinKey(parts.ToArray());
    }

    private static IEnumerable<string> RowPropertyNames(JsonElement row)
    {
        foreach (var property in row.EnumerateObject())
            yield return property.Name;
    }

    private static string EdgeKeyFromRow(JsonElement row)
    {
        return JoinKey(Text(row, "snapshot_id"), Text(row, "source_symbol_id"), Text(row, "target_symbol_id"), Text(row, "kind"));
    }

    private static string FtsKeyFromRow(string table, JsonElement row)
    {
        return table == "source_fts"
            ? JoinKey(Text(row, "snapshot_id"), Text(row, "document_path"))
            : JoinKey(Text(row, "snapshot_id"), Text(row, "symbol_id"));
    }

    public static string JoinKey(params string[] parts) => string.Join(KeySeparator, parts);

    public static string[] SplitKey(string key) => key.Split(KeySeparator);

    private static string BuildSiteKey(string? parentEdgeKey, string rowJson, string? fallbackKey)
    {
        if (string.IsNullOrEmpty(rowJson))
            return fallbackKey ?? string.Empty;
        var row = Parse(rowJson);
        var parentParts = parentEdgeKey != null && parentEdgeKey.Length > 0
            ? SplitKey(parentEdgeKey)
            : ["edge", row.TryGetProperty("edge_id", out var id) ? ValueText(id) : string.Empty];
        var parts = new List<string>(parentParts.Length + 6);
        parts.AddRange(parentParts);
        parts.Add(Text(row, "provenance"));
        parts.Add(Text(row, "document_path"));
        parts.Add(Text(row, "start_line"));
        parts.Add(Text(row, "start_column"));
        parts.Add(Text(row, "end_line"));
        parts.Add(Text(row, "end_column"));
        return JoinKey(parts.ToArray());
    }

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? ValueText(value) : string.Empty;

    private static string ValueText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => string.Empty,
        JsonValueKind.String => value.GetString() ?? string.Empty,
        _ => value.GetRawText()
    };

    private void OnTrace(object userData, string sql)
    {
        if (!_active)
            return;
        var trimmed = sql.TrimStart();
        if (trimmed.StartsWith("--", StringComparison.Ordinal))
            return;
        var normalized = TrimSql(trimmed);
        if (normalized.Length == 0)
            return;
        var index = _statements.Count;
        var kind = KindOf(normalized);
        if (kind == "begin")
        {
            _nextTransactionId++;
            _currentTransactionId = _nextTransactionId;
            _transactions.Add(new ObservedTransaction
            {
                Id = _currentTransactionId,
                BeginStatement = index,
                Committed = false,
                RolledBack = false
            });
        }
        _statements.Add(new ObservedStatement
        {
            Index = index,
            Sql = normalized,
            TransactionId = _currentTransactionId,
            Kind = kind
        });
        _currentStatementIndex = index;
        _currentSql = normalized;
        if (kind is "commit" or "rollback")
        {
            var tx = _transactions.LastOrDefault(transaction => transaction.Id == _currentTransactionId);
            if (tx != null)
            {
                tx.EndStatement = index;
                tx.Committed = kind == "commit";
                tx.RolledBack = kind == "rollback";
            }
            _currentTransactionId = 0;
        }
    }

    private void OnUpdate(object userData, int operation, string database, string table, long rowId)
    {
        if (!_active)
            return;
        if (table != "source_fts_content" && table != "symbol_fts_content")
        {
            if (table.StartsWith("source_fts_", StringComparison.Ordinal) || table.StartsWith("symbol_fts_", StringComparison.Ordinal))
            {
                _events.Add(new WriteEvent
                {
                    Sequence = _nextSequence++,
                    StatementIndex = _currentStatementIndex,
                    Sql = _currentSql,
                    Source = "fts-index-maintenance",
                    Table = table,
                    Operation = OperationName(operation),
                    Snapshot = string.Empty,
                    TransactionId = _currentTransactionId,
                    IsFts = true,
                    IsFtsContent = false,
                    IsMaintenance = true,
                    FtsRowId = rowId
                });
            }
            return;
        }

        var contentTable = table;
        var key = QueryFtsKey(contentTable, rowId);
        if (key != null)
            _ftsKeys[rowId] = key;
        else if (operation != SqliteDelete)
            key = _ftsKeys.GetValueOrDefault(rowId);
        else
            key = _ftsKeys.GetValueOrDefault(rowId);
        _events.Add(new WriteEvent
        {
            Sequence = _nextSequence++,
            StatementIndex = _currentStatementIndex,
            Sql = _currentSql,
            Source = SourceOf(_currentSql, contentTable.StartsWith("source", StringComparison.Ordinal) ? "source_fts" : "symbol_fts"),
            Table = contentTable.StartsWith("source", StringComparison.Ordinal) ? "source_fts" : "symbol_fts",
            Operation = OperationName(operation),
            Snapshot = key != null ? SplitKey(key)[0] : string.Empty,
            TransactionId = _currentTransactionId,
            OldKey = operation is SqliteDelete or SqliteUpdate ? key : null,
            NewKey = operation is SqliteInsert or SqliteUpdate ? key : null,
            IsFts = true,
            IsFtsContent = true,
            IsMaintenance = false,
            FtsRowId = rowId
        });
    }

    private string? QueryFtsKey(string contentTable, long rowId)
    {
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = contentTable == "source_fts_content"
                ? "SELECT c0, c2 FROM source_fts_content WHERE id = @id;"
                : "SELECT c8, c9 FROM symbol_fts_content WHERE id = @id;";
            command.Parameters.AddWithValue("@id", rowId);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            var logical = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var snapshot = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            return JoinKey(snapshot, logical);
        }
        catch
        {
            return null;
        }
    }

    private static string SourceOf(string sql, string table)
    {
        var trimmed = sql.TrimStart();
        if (trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
            return "pragma";
        if (IsCopySql(trimmed))
            return "copy";
        if (table is "snapshots" or "workspaces" or "projects" or "project_references" or "snapshot_documents"
            or "documents" or "document_versions" or "snapshot_build_inputs")
            return "manifest";
        if (trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
            return "delete";
        if (IsWriteSql(trimmed))
            return "replacement";
        if (trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            return "read";
        return "other";
    }

    private static string OperationName(int operation) => operation switch
    {
        SqliteInsert => "INSERT",
        SqliteDelete => "DELETE",
        SqliteUpdate => "UPDATE",
        _ => "OP" + operation.ToString(CultureInfo.InvariantCulture)
    };

    private void ReadFtsInventory()
    {
        ReadFtsContentTable("source_fts_content", "SELECT id, c0, c2 FROM source_fts_content;");
        ReadFtsContentTable("symbol_fts_content", "SELECT id, c8, c9 FROM symbol_fts_content;");
    }

    private void ReadFtsContentTable(string contentTable, string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var logical = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var snapshot = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var key = JoinKey(snapshot, logical);
            _ftsKeys[id] = key;
            BeforeFtsKeys[id] = key;
        }
    }

    private static Dictionary<string, long> ReadCounts(SqliteConnection connection)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = list.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }
        foreach (var table in tables)
        {
            using var count = connection.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM \"{table}\";";
            try
            {
                counts[table] = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            catch
            {
                counts[table] = -1;
            }
        }
        return counts;
    }

    public Dictionary<string, long> ReadFinalCounts() => ReadCounts(_connection);

    public static Dictionary<string, long> ReadCountsWithSeparateReader(string dbPath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString);
        connection.Open();
        return ReadCounts(connection);
    }

    public void Mark(string name)
    {
        _markers.Add(new ObserverMarker
        {
            Name = name,
            StatementCount = _statements.Count,
            EventCount = _events.Count
        });
    }

    public void VerifySameConnection(SqliteIndexStore store)
    {
        var current = GetStoreConnection(store);
        if (!ReferenceEquals(current, _connection))
            throw new InvalidOperationException("The store no longer uses the observed connection.");
    }

    public IReadOnlyList<WriteEvent> EventsForSnapshot(string snapshotId)
    {
        return [.. _events.Where(evt => SnapshotOf(evt) == snapshotId)];
    }

    public static string? SnapshotOf(WriteEvent evt)
    {
        if (!string.IsNullOrEmpty(evt.Snapshot))
            return evt.Snapshot;
        var key = evt.Operation == "DELETE" ? evt.OldKey : evt.NewKey;
        if (string.IsNullOrEmpty(key))
            return null;
        return SplitKey(key)[0];
    }

    public static string PrimaryKey(WriteEvent evt) =>
        evt.Operation == "DELETE" ? evt.OldKey ?? evt.NewKey ?? string.Empty : evt.NewKey ?? evt.OldKey ?? string.Empty;

    public static bool IsWriteSql(string sql)
    {
        var trimmed = sql.TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCopySql(string sql)
    {
        var trimmed = sql.TrimStart();
        if (!trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
            return false;
        return trimmed.Contains(" SELECT ", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("\nSELECT ", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSingleRowWriteSql(string sql)
    {
        var trimmed = sql.TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            && trimmed.Contains("VALUES", StringComparison.OrdinalIgnoreCase)
            && !IsCopySql(trimmed);
    }

    private static string KindOf(string sql)
    {
        var trimmed = sql.TrimStart();
        if (trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
            return "begin";
        if (trimmed.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("END", StringComparison.OrdinalIgnoreCase))
            return "commit";
        if (trimmed.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase))
            return "rollback";
        if (trimmed.StartsWith("SAVEPOINT", StringComparison.OrdinalIgnoreCase))
            return "savepoint";
        if (trimmed.StartsWith("RELEASE", StringComparison.OrdinalIgnoreCase))
            return "release";
        if (trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
            return "read";
        if (trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
            return "pragma";
        if (IsWriteSql(trimmed))
            return "write";
        return "other";
    }

    private static string TrimSql(string sql)
    {
        var builder = new StringBuilder(sql.Length);
        foreach (var ch in sql)
        {
            if (ch is '\r' or '\n' or '\t')
                builder.Append(' ');
            else
                builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    public static IReadOnlyList<string> ObservedTableNames => ObservedTables;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _active = false;
        try
        {
            raw.sqlite3_trace(_connection.Handle, (strdelegate_trace)null!, new object());
            raw.sqlite3_update_hook(_connection.Handle, (strdelegate_update)null!, new object());
        }
        catch
        {
        }
        foreach (var trigger in _triggerNames)
        {
            try
            {
                using var command = _connection.CreateCommand();
                command.CommandText = $"DROP TRIGGER IF EXISTS temp.\"{trigger}\";";
                command.ExecuteNonQuery();
            }
            catch
            {
            }
        }
        _triggerNames.Clear();
    }
}
