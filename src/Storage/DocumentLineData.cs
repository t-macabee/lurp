using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal static class DocumentLineData
{
    internal static Dictionary<string, (int[]? LineStarts, byte[]? Content)> Load(SqliteConnection connection, IReadOnlyCollection<string> documentVersionIds)
    {
        var documents = new Dictionary<string, (int[]? LineStarts, byte[]? Content)>(StringComparer.Ordinal);
        if (documentVersionIds.Count == 0)
            return documents;

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT document_version_id, line_starts, content
            FROM document_versions
            WHERE document_version_id IN (SELECT value FROM json_each(@documentVersionIds));
            """;
        SqlIdList.Bind(command, "@documentVersionIds", documentVersionIds);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var documentVersionId = reader.GetString(0);
            documents[documentVersionId] = (
                SourceLineMap.ParseLineStarts(reader.IsDBNull(1) ? null : reader.GetString(1), documentVersionId),
                reader.IsDBNull(2) ? null : (byte[])reader[2]);
        }

        return documents;
    }
}
