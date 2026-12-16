using Microsoft.Data.Sqlite;

namespace Lurp.Storage.Migrations;

public sealed class Migration_060_StorageIndexes : IMigration
{
    public int Version => 60;

    public void Up(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TABLE symbol_target_frameworks;
            DROP INDEX idx_snapshot_timings_step_name;
            DROP INDEX idx_snapshot_graph_nodes_node_id;
            DROP INDEX idx_diagnostics_project;
            DROP INDEX idx_annotations_symbol_id;
            DROP INDEX idx_annotations_extractor_fact;
            DROP INDEX idx_edges_snapshot_target;

            CREATE INDEX idx_snapshot_symbols_symbol ON snapshot_symbols(symbol_id);
            CREATE INDEX idx_snapshot_documents_version ON snapshot_documents(document_version_id);
            CREATE INDEX idx_projects_snapshot ON projects(snapshot_id);
            CREATE INDEX idx_project_references_project ON project_references(project_id);
            CREATE INDEX idx_diagnostics_snapshot_project ON diagnostics(snapshot_id, project_name);
            CREATE UNIQUE INDEX idx_annotations_extractor_fact ON annotations(snapshot_id, symbol_id, kind, value, document_path);
            CREATE INDEX idx_edges_target_kind_source ON edges(snapshot_id, target_symbol_id, kind, source_symbol_id, provenance);
            """;
        command.ExecuteNonQuery();
    }
}
