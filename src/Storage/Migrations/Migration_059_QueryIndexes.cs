using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

/// <summary>
/// Adds the indexes that the production filters need:
/// <list type="bullet">
///   <item><c>declarations(document_version_id)</c>: Migration 044 dropped the last index that
///   led with this column, so the deletes and reads by document version scanned
///   <c>idx_declarations_unique</c>.</item>
///   <item><c>binding_incompleteness(snapshot_id, document_path)</c>: the incremental fact
///   retirement deletes by this pair for every project, and the primary key leads with
///   <c>project_name</c> after <c>snapshot_id</c>.</item>
///   <item><c>edges(snapshot_id, kind)</c> replaces <c>edges(snapshot_id)</c>: it serves every
///   lookup of the old index, and the reads by kind seek the kind instead of filtering every
///   edge of the snapshot. Within one key the index keeps rowid order, so a read by kind
///   ordered by <c>edge_id</c> needs no sort. A read of every edge of a snapshot ordered by
///   <c>edge_id</c> now sorts; one index less on every edge write and delete pays for it.</item>
///   <item><c>semantic_changes(to_snapshot_id, symbol_id)</c> replaces
///   <c>semantic_changes(to_snapshot_id)</c>: it serves every lookup of the old index and the
///   per-symbol read.</item>
/// </list>
/// </summary>
public sealed class Migration_059_QueryIndexes : IMigration
{
    public int Version => 59;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE INDEX idx_declarations_document_version ON declarations(document_version_id);
            CREATE INDEX idx_binding_incompleteness_snapshot_document ON binding_incompleteness(snapshot_id, document_path);
            DROP INDEX IF EXISTS idx_edges_snapshot_id;
            CREATE INDEX idx_edges_snapshot_kind ON edges(snapshot_id, kind);
            DROP INDEX IF EXISTS idx_semantic_changes_to_snapshot;
            CREATE INDEX idx_semantic_changes_to_snapshot_symbol ON semantic_changes(to_snapshot_id, symbol_id);
            """;
        command.ExecuteNonQuery();
    }
}
