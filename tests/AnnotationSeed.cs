using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

internal static class AnnotationSeed
{
    internal static void InsertAnnotation(SqliteConnection connection, SqliteTransaction? transaction, long id, string snapshotId, string symbolId, string kind, string value, string? path)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO annotations (annotation_id, snapshot_id, symbol_id, kind, value, document_path)
            VALUES (@id, @snapshot, @symbol, @kind, @value, @path);
            """;
        insert.Parameters.AddWithValue("@id", id);
        insert.Parameters.AddWithValue("@snapshot", snapshotId);
        insert.Parameters.AddWithValue("@symbol", symbolId);
        insert.Parameters.AddWithValue("@kind", kind);
        insert.Parameters.AddWithValue("@value", value);
        insert.Parameters.AddWithValue("@path", (object?)path ?? DBNull.Value);
        insert.ExecuteNonQuery();
    }

    internal static void InsertAnnotations(string dbPath, string snapshotId, int firstId, IReadOnlyList<(string SymbolId, string Kind, string Value, string? Path)> rows)
    {
        using var connection = TestDatabase.Open(dbPath);
        using var transaction = connection.BeginTransaction();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            InsertAnnotation(connection, transaction, firstId + index, snapshotId, row.SymbolId, row.Kind, row.Value, row.Path);
        }
        transaction.Commit();
    }
}
