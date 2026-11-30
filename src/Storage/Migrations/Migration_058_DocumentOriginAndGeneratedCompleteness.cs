using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

public sealed class Migration_058_DocumentOriginAndGeneratedCompleteness : IMigration
{
    public int Version => 58;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE document_versions ADD COLUMN origin TEXT NOT NULL DEFAULT 'source'
                CHECK (origin = 'source' OR (origin = 'generator' AND is_generated = 1));
            ALTER TABLE snapshots ADD COLUMN generated_trees_included INTEGER NOT NULL DEFAULT 0
                CHECK (generated_trees_included IN (0, 1));
            """;
        command.ExecuteNonQuery();
    }
}
