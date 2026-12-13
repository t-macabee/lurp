using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Lurp.Storage;

public sealed class SemanticDiffStore : ISemanticDiffStore
{
    private const string SemanticChangesSelect = """
            SELECT change_id, from_snapshot_id, to_snapshot_id,
                   change_type, symbol_id, detail_json, created_at_utc
            FROM semantic_changes
            """ + "\n";

    private readonly SqliteConnection _connection;

    public SemanticDiffStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public void SaveSemanticChanges(string fromSnapshotId, string toSnapshotId, IEnumerable<SemanticChange> changes)
    {
        using var transaction = _connection.BeginTransaction();
        SaveSemanticChanges(fromSnapshotId, toSnapshotId, changes, transaction);
        transaction.Commit();
    }

    internal void SaveSemanticChanges(string fromSnapshotId, string toSnapshotId, IEnumerable<SemanticChange> changes, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO semantic_changes (change_id, from_snapshot_id, to_snapshot_id, change_type, symbol_id, detail_json, created_at_utc)
            VALUES (@changeId, @fromSnapshotId, @toSnapshotId, @changeType, @symbolId, @detailJson, @createdAtUtc)
            ON CONFLICT(change_id) DO UPDATE SET
                from_snapshot_id = excluded.from_snapshot_id,
                to_snapshot_id = excluded.to_snapshot_id,
                change_type = excluded.change_type,
                symbol_id = excluded.symbol_id,
                detail_json = excluded.detail_json,
                created_at_utc = excluded.created_at_utc;
            """;
        var changeIdParam = command.Parameters.Add("@changeId", SqliteType.Text);
        var fromSnapshotIdParam = command.Parameters.Add("@fromSnapshotId", SqliteType.Text);
        fromSnapshotIdParam.Value = fromSnapshotId;
        var toSnapshotIdParam = command.Parameters.Add("@toSnapshotId", SqliteType.Text);
        toSnapshotIdParam.Value = toSnapshotId;
        var changeTypeParam = command.Parameters.Add("@changeType", SqliteType.Text);
        var symbolIdParam = command.Parameters.Add("@symbolId", SqliteType.Text);
        var detailJsonParam = command.Parameters.Add("@detailJson", SqliteType.Text);
        var createdAtUtcParam = command.Parameters.Add("@createdAtUtc", SqliteType.Text);
        command.Prepare();

        foreach (var change in changes)
        {
            changeIdParam.Value = change.ChangeId;
            changeTypeParam.Value = change.ChangeType;
            symbolIdParam.Value = change.SymbolId;
            detailJsonParam.Value = (object?)change.DetailJson ?? DBNull.Value;
            createdAtUtcParam.Value = change.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            command.ExecuteNonQuery();
        }
    }

    public List<SemanticChange> GetSemanticChanges(string fromSnapshotId, string toSnapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = SemanticChangesSelect + """
            WHERE from_snapshot_id = @fromSnapshotId AND to_snapshot_id = @toSnapshotId
            ORDER BY created_at_utc, change_id;
            """;
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);

        return ReadChanges(command);
    }

    internal static string SemanticChangesForSymbolSql => SemanticChangesSelect + """
        WHERE to_snapshot_id = @toSnapshotId AND symbol_id = @symbolId
        ORDER BY created_at_utc, change_id;
        """;

    public List<SemanticChange> GetSemanticChangesForSymbol(string toSnapshotId, string symbolId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = SemanticChangesForSymbolSql;
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        command.Parameters.AddWithValue("@symbolId", symbolId);

        return ReadChanges(command);
    }

    private static List<SemanticChange> ReadChanges(SqliteCommand command)
    {
        var results = new List<SemanticChange>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            results.Add(new SemanticChange
            {
                ChangeId = reader.GetString(0),
                FromSnapshotId = reader.GetString(1),
                ToSnapshotId = reader.GetString(2),
                ChangeType = reader.GetString(3),
                SymbolId = reader.GetString(4),
                DetailJson = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedAtUtc = DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind)
            });
        return results;
    }
}