using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal sealed class ExtractorRegistryStore
{
    private readonly SqliteConnection _connection;

    public ExtractorRegistryStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public void UpsertExtractors(IEnumerable<(string Name, string Version, string Description)> extractors)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;

            foreach (var (name, version, description) in extractors)
            {
                command.CommandText = """
                    DELETE FROM extractors
                    WHERE name = @name AND version != @version;
                    """;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@name", name);
                command.Parameters.AddWithValue("@version", version);
                command.ExecuteNonQuery();

                command.CommandText = """
                    INSERT INTO extractors (name, version, description)
                    SELECT @name, @version, @description
                    WHERE NOT EXISTS (
                        SELECT 1 FROM extractors
                        WHERE name = @name AND version = @version
                    );
                    """;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@name", name);
                command.Parameters.AddWithValue("@version", version);
                command.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public bool HasStaleExtractorVersions(string snapshotId, IReadOnlyCollection<string> currentVersions)
    {
        if (currentVersions.Count == 0)
        {
            using var emptyCommand = _connection.CreateCommand();
            emptyCommand.CommandText = "SELECT EXISTS (SELECT 1 FROM edges WHERE snapshot_id = @sid);";
            emptyCommand.Parameters.AddWithValue("@sid", snapshotId);
            return (long)emptyCommand.ExecuteScalar()! == 1;
        }

        using var command = _connection.CreateCommand();
        command.Parameters.AddWithValue("@sid", snapshotId);
        var parameterNames = new List<string>(currentVersions.Count);
        var index = 0;
        foreach (var version in currentVersions)
        {
            var name = $"@v{index++}";
            parameterNames.Add(name);
            command.Parameters.AddWithValue(name, version);
        }

        command.CommandText = $"""
            SELECT EXISTS (
                SELECT 1 FROM edges
                WHERE snapshot_id = @sid
                AND extractor_version NOT IN ({string.Join(", ", parameterNames)}));
            """;
        return (long)command.ExecuteScalar()! == 1;
    }
}