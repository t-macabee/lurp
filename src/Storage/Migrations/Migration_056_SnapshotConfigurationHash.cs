using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

public sealed class Migration_056_SnapshotConfigurationHash : IMigration
{
    public int Version => 56;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE snapshots ADD COLUMN configuration_hash TEXT;
            ALTER TABLE projects ADD COLUMN analyzer_reference_identities TEXT;
            ALTER TABLE projects ADD COLUMN analyzer_config_hashes TEXT;
            """;
        command.ExecuteNonQuery();
    }
}
