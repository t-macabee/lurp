using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Lurp.Storage;

internal sealed class SnapshotSymbolStore(SqliteConnection connection)
{
    private readonly SqliteConnection _connection = connection ?? throw new ArgumentNullException(nameof(connection));

    internal void CopyLinkedSnapshotSymbols(SqliteTransaction transaction, string fromSnapshotId, string toSnapshotId)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
            SELECT @toSnapshotId, ss.symbol_id, ss.fqn, ss.bare_fqn, ss.metadata_json
            FROM snapshot_symbols ss
            WHERE ss.snapshot_id = @fromSnapshotId
              AND NOT EXISTS (
                  SELECT 1 FROM snapshot_symbols existing
                  WHERE existing.snapshot_id = @toSnapshotId AND existing.symbol_id = ss.symbol_id
              )
              AND EXISTS (
                  SELECT 1
                  FROM snapshot_declarations sdecl
                  JOIN declarations d ON d.declaration_id = sdecl.declaration_id
                  WHERE sdecl.snapshot_id = @toSnapshotId AND d.symbol_id = ss.symbol_id
              );
            """;
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        command.ExecuteNonQuery();
    }

    internal void CopySurvivingTargetFrameworks(SqliteTransaction transaction, string fromSnapshotId,
        string toSnapshotId, IReadOnlyCollection<string> changedOldSymbolIds)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO symbol_target_frameworks (snapshot_id, symbol_id, tfm)
            SELECT @toSnapshotId, tfm.symbol_id, tfm.tfm
            FROM symbol_target_frameworks tfm
            WHERE tfm.snapshot_id = @fromSnapshotId
              AND tfm.symbol_id NOT IN (SELECT value FROM json_each(@changedOldSymbolIds))
              AND EXISTS (
                  SELECT 1 FROM snapshot_symbols ss
                  WHERE ss.snapshot_id = @toSnapshotId AND ss.symbol_id = tfm.symbol_id
              );
            """;
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        SqlIdList.Bind(command, "@changedOldSymbolIds", changedOldSymbolIds);
        command.ExecuteNonQuery();
    }

    internal List<string> PruneUnlinkedSnapshotSymbols(SqliteTransaction transaction, string snapshotId,
        IReadOnlyCollection<string> candidateSymbolIds)
    {
        if (candidateSymbolIds.Count == 0)
            return [];

        var removedIds = new List<string>();
        using (var selectCmd = _connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText = $"""
                SELECT DISTINCT c.value
                FROM json_each(@candidateIds) c
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM declarations d
                    {SnapshotDeclarationLink.Join("d", "sdecl")}
                    WHERE d.symbol_id = c.value
                );
                """;
            selectCmd.Parameters.AddWithValue("@snapshotId", snapshotId);
            SqlIdList.Bind(selectCmd, "@candidateIds", candidateSymbolIds);

            using var reader = selectCmd.ExecuteReader();
            while (reader.Read())
                removedIds.Add(reader.GetString(0));
        }

        if (removedIds.Count == 0)
            return removedIds;

        using (var deleteCmd = _connection.CreateCommand())
        {
            deleteCmd.Transaction = transaction;
            deleteCmd.CommandText = """
                DELETE FROM snapshot_symbols
                WHERE snapshot_id = @snapshotId
                  AND symbol_id IN (SELECT value FROM json_each(@symbolIds));
                """;
            deleteCmd.Parameters.AddWithValue("@snapshotId", snapshotId);
            SqlIdList.Bind(deleteCmd, "@symbolIds", removedIds);
            deleteCmd.ExecuteNonQuery();

            DeleteTargetFrameworkRows(deleteCmd, snapshotId, removedIds);
        }

        return removedIds;
    }

    private static void DeleteTargetFrameworkRows(SqliteCommand command, string snapshotId, IReadOnlyCollection<string> idList)
    {
        command.Parameters.Clear();
        command.CommandText = """
            DELETE FROM symbol_target_frameworks
            WHERE snapshot_id = @snapshotId
              AND symbol_id IN (SELECT value FROM json_each(@symbolIds));
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", idList);
        command.ExecuteNonQuery();
    }

    internal List<string> GetSymbolIdsInSnapshot(string snapshotId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT symbol_id
            FROM snapshot_symbols
            WHERE snapshot_id = @snapshotId
            ORDER BY symbol_id;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        var results = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(reader.GetString(0));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    internal int CountSymbolsInSnapshot(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
