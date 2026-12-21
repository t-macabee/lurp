using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

public sealed class Migration_062_FailureSitesAndBoundaryIdentity : IMigration
{
    public int Version => 62;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE binding_incompleteness ADD COLUMN detail TEXT NULL;
            ALTER TABLE edge_sites ADD COLUMN in_attribute_argument INTEGER NULL;
            ALTER TABLE edge_sites ADD COLUMN target_assembly_identities_json TEXT NULL;
            """;
        command.ExecuteNonQuery();
    }
}
