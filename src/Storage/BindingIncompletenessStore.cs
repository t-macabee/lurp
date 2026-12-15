using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

public interface IBindingIncompletenessStore
{
    List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName = null);
}

internal sealed class BindingIncompletenessStore(SqliteConnection connection) : IBindingIncompletenessStore
{
    private readonly SqliteConnection _connection = connection ?? throw new ArgumentNullException(nameof(connection));

    /// <summary>Writes the records in one transaction: one commit for the batch, not one per row.</summary>
    public void SaveBindingIncompleteness(string snapshotId, IEnumerable<BindingIncompletenessRecord> records)
    {
        using var transaction = _connection.BeginTransaction();
        SaveBindingIncompleteness(snapshotId, records, transaction);
        transaction.Commit();
    }

    /// <summary>Joins the caller's transaction. The caller commits or rolls back.</summary>
    internal void SaveBindingIncompleteness(
        string snapshotId, IEnumerable<BindingIncompletenessRecord> records, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO binding_incompleteness
                (snapshot_id, project_name, document_path, reason, occurrence_count, extractor_version)
            VALUES (@snapshotId, @projectName, @documentPath, @reason, @count, @extractorVersion)
            ON CONFLICT(snapshot_id, project_name, document_path, reason)
            DO UPDATE SET occurrence_count = excluded.occurrence_count,
                          extractor_version = excluded.extractor_version;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var projectName = command.Parameters.Add("@projectName", SqliteType.Text);
        var documentPath = command.Parameters.Add("@documentPath", SqliteType.Text);
        var reason = command.Parameters.Add("@reason", SqliteType.Text);
        var count = command.Parameters.Add("@count", SqliteType.Integer);
        var extractorVersion = command.Parameters.Add("@extractorVersion", SqliteType.Text);

        foreach (var record in records)
        {
            projectName.Value = record.ProjectName;
            documentPath.Value = record.DocumentPath ?? "";
            reason.Value = record.Reason;
            count.Value = record.Count;
            extractorVersion.Value = record.ExtractorVersion;
            command.ExecuteNonQuery();
        }
    }

    public List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = projectName == null
            ? """
SELECT project_name, NULLIF(document_path, ''), reason, occurrence_count, extractor_version
                FROM binding_incompleteness WHERE snapshot_id = @snapshotId
                ORDER BY project_name, document_path, reason;
"""
            : """
SELECT project_name, NULLIF(document_path, ''), reason, occurrence_count, extractor_version
                FROM binding_incompleteness WHERE snapshot_id = @snapshotId AND project_name = @projectName
                ORDER BY document_path, reason;
""";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        if (projectName != null)
            command.Parameters.AddWithValue("@projectName", projectName);

        var result = new List<BindingIncompletenessRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new BindingIncompletenessRecord(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetString(4)));
        return result;
    }

    internal static string CopyBindingIncompletenessExcludingDocumentsSql() => """
        INSERT INTO binding_incompleteness
            (snapshot_id, project_name, document_path, reason, occurrence_count, extractor_version)
        SELECT @toSnapshotId, project_name, document_path, reason, occurrence_count, extractor_version
        FROM binding_incompleteness
        WHERE snapshot_id = @fromSnapshotId
          AND document_path NOT IN (SELECT value FROM json_each(@scopeDocumentPaths));
        """;

    internal void CopyBindingIncompletenessExcludingDocuments(SqliteTransaction transaction,
        string fromSnapshotId, string toSnapshotId, IReadOnlyCollection<string> scopeDocumentPaths)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CopyBindingIncompletenessExcludingDocumentsSql();
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        SqlIdList.Bind(command, "@scopeDocumentPaths", scopeDocumentPaths);
        command.ExecuteNonQuery();
    }
}
