using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

public sealed class Migration_057_WorkspaceAnnotations : IMigration
{
    public int Version => 57;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE workspace_annotations (
                annotation_id INTEGER PRIMARY KEY AUTOINCREMENT,
                workspace_id TEXT NOT NULL REFERENCES workspaces(workspace_id),
                symbol_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                value TEXT NOT NULL,
                UNIQUE (workspace_id, symbol_id, kind, value)
            );
            INSERT OR IGNORE INTO workspace_annotations (workspace_id, symbol_id, kind, value)
            SELECT s.workspace_id, a.symbol_id, a.kind, a.value
            FROM annotations a JOIN snapshots s ON s.snapshot_id = a.snapshot_id
            WHERE a.document_path IS NULL ORDER BY a.annotation_id;
            DELETE FROM annotations WHERE document_path IS NULL;
            """;
        command.ExecuteNonQuery();
    }
}
