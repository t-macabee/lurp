using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

public sealed class Migration_061_ExtractionFacts : IMigration
{
    public int Version => 61;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE edge_sites ADD COLUMN catch_filter_json TEXT;
            ALTER TABLE edge_sites ADD COLUMN registration_json TEXT;
            ALTER TABLE edge_sites ADD COLUMN type_arguments_json TEXT;
            ALTER TABLE edge_sites ADD COLUMN receiver_type_constraints_json TEXT;
            DROP INDEX idx_declarations_unique;
            CREATE UNIQUE INDEX idx_declarations_unique
            ON declarations(symbol_id, document_version_id,
                COALESCE(full_start, -1), COALESCE(full_end, -1),
                COALESCE(signature_start, -1), COALESCE(signature_end, -1),
                COALESCE(body_start, -1), COALESCE(body_end, -1),
                COALESCE(name_start, -1), COALESCE(name_end, -1));
            """;
        command.ExecuteNonQuery();
    }
}
