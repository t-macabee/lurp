using Lurp.Shared;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace Lurp.Storage;

internal readonly record struct SnapshotBuildStamp(string SnapshotId, DateTime BuiltAtUtc, DateTime SelectedAtUtc);

internal sealed class SnapshotLifecycleStore(SqliteConnection connection)
{
    /// <summary>
    ///     Shared SQL predicate (D157.3, D159): a failed snapshot <c>f</c> is superseded when a
    ///     complete snapshot of the same workspace was selected at or after <c>f.selected_at_utc</c>.
    /// </summary>
    internal const string SupersededFailureExistsSql = """
        EXISTS (
            SELECT 1 FROM snapshots c
            WHERE c.workspace_id = f.workspace_id
              AND c.status = @completeStatus
              AND c.selected_at_utc >= f.selected_at_utc)
        """;

    private const string WorkspaceUpsertSql = """
            INSERT INTO workspaces (workspace_id, git_root, solution_path)
            VALUES (@workspaceId, @gitRoot, @solutionPath)
            ON CONFLICT(workspace_id) DO UPDATE SET
                git_root = excluded.git_root,
                solution_path = excluded.solution_path;
            """;

    private readonly SqliteConnection _connection = connection ?? throw new ArgumentNullException(nameof(connection));

    internal void SaveWorkspace(string id, string gitRoot, string solutionPath)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = WorkspaceUpsertSql;
        command.Parameters.AddWithValue("@workspaceId", id);
        command.Parameters.AddWithValue("@gitRoot", gitRoot);
        command.Parameters.AddWithValue("@solutionPath", solutionPath);
        command.ExecuteNonQuery();
    }

    internal void SaveSnapshot(SnapshotRow manifest, bool replaceExisting, SnapshotPruner pruner,
        IReadOnlyDictionary<string, string>? buildInputs)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            if (replaceExisting)
                pruner.DeleteSnapshotForRebuild(manifest.SnapshotId, transaction);

            UpsertWorkspace(manifest, transaction);
            InsertSnapshotHeader(manifest, transaction);
            InsertProjectGraph(manifest.SnapshotId, manifest.Projects, transaction);
            InsertDocumentsAndBindings(manifest.SnapshotId, manifest.Documents, transaction);
            if (buildInputs is not null)
                InsertBuildInputs(manifest.SnapshotId, buildInputs, transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private void UpsertWorkspace(SnapshotRow snapshot, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = WorkspaceUpsertSql;
        command.Parameters.AddWithValue("@workspaceId", snapshot.WorkspaceId);
        command.Parameters.AddWithValue("@gitRoot", snapshot.GitRoot);
        command.Parameters.AddWithValue("@solutionPath", snapshot.SolutionPath);
        command.ExecuteNonQuery();
    }

    private void InsertSnapshotHeader(SnapshotRow snapshot, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = """
            INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, selected_at_utc, sdk_version,
                compiler_version, database_schema_version, output_schema_version, extractor_version, tool_version,
                previous_snapshot_id, skipped_adapters, analyzers_skipped, status, build_strategy, configuration_hash,
                generated_trees_included)
            VALUES (@snapshotId, @workspaceId, @builtAtUtc, @builtAtUtc, @sdkVersion,
                @compilerVersion, @databaseSchemaVersion, @outputSchemaVersion, @extractorVersion, @toolVersion,
                @previousSnapshotId, @skippedAdapters, @analyzersSkipped, @status, @buildStrategy, @configurationHash,
                @generatedTreesIncluded);
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshot.SnapshotId);
        command.Parameters.AddWithValue("@workspaceId", snapshot.WorkspaceId);
        command.Parameters.AddWithValue("@builtAtUtc", snapshot.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@sdkVersion", snapshot.SdkVersion ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@compilerVersion", snapshot.CompilerVersion ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@databaseSchemaVersion", snapshot.DatabaseSchemaVersion);
        command.Parameters.AddWithValue("@outputSchemaVersion", snapshot.OutputSchemaVersion);
        command.Parameters.AddWithValue("@extractorVersion", (object?)snapshot.ExtractorVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("@toolVersion", (object?)snapshot.ToolVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("@previousSnapshotId", (object?)snapshot.PreviousSnapshotId ?? DBNull.Value);
        command.Parameters.AddWithValue("@skippedAdapters", string.Join(",", snapshot.SkippedAdapters));
        command.Parameters.AddWithValue("@analyzersSkipped", snapshot.AnalyzersSkipped ? 1 : 0);
        command.Parameters.AddWithValue("@generatedTreesIncluded", snapshot.GeneratedTreesIncluded ? 1 : 0);
        command.Parameters.AddWithValue("@status", SnapshotStatusValues.InProgress);
        command.Parameters.AddWithValue("@buildStrategy", snapshot.BuildStrategy);
        command.Parameters.AddWithValue("@configurationHash", (object?)snapshot.ConfigurationHash ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private void InsertProjectGraph(string snapshotId, List<ProjectRow> projects, SqliteTransaction transaction)
    {
        if (projects.Count == 0)
            return;

        using var projectCommand = _connection.CreateCommand();
        projectCommand.Transaction = transaction;
        projectCommand.CommandText = """
            INSERT INTO projects (snapshot_id, name, assembly_name, target_framework, metadata_reference_identities, compilation_options_fingerprint, document_paths_json, internals_visible_to, project_path, excluded_documents_fingerprint)
            VALUES (@snapshotId, @name, @assemblyName, @targetFramework, @metadataReferenceIdentities, @compilationOptionsFingerprint, @documentPathsJson, @internalsVisibleTo, @projectPath, @excludedFingerprint);
            SELECT last_insert_rowid();
            """;

        using var refCommand = _connection.CreateCommand();
        refCommand.Transaction = transaction;
        refCommand.CommandText = """
            INSERT INTO project_references (project_id, referenced_project_name)
            VALUES (@projectId, @referencedProjectName);
            """;

        foreach (var project in projects)
        {
            projectCommand.Parameters.Clear();
            projectCommand.Parameters.AddWithValue("@snapshotId", snapshotId);
            projectCommand.Parameters.AddWithValue("@name", project.Name);
            projectCommand.Parameters.AddWithValue("@assemblyName", (object?)project.AssemblyName ?? DBNull.Value);
            projectCommand.Parameters.AddWithValue("@targetFramework", (object?)project.TargetFramework ?? DBNull.Value);
            projectCommand.Parameters.AddWithValue("@metadataReferenceIdentities", (object?)project.MetadataReferenceIdentitiesJson ?? DBNull.Value);
            projectCommand.Parameters.AddWithValue("@compilationOptionsFingerprint", (object?)project.CompilationOptionsFingerprint ?? DBNull.Value);
            projectCommand.Parameters.AddWithValue("@documentPathsJson", project.DocumentPaths == null ? DBNull.Value : (object)JsonSerializer.Serialize(project.DocumentPaths));
            projectCommand.Parameters.AddWithValue("@internalsVisibleTo", (object?)project.InternalsVisibleToJson ?? DBNull.Value);
            projectCommand.Parameters.AddWithValue("@projectPath", (object?)project.ProjectPath ?? DBNull.Value);
            projectCommand.Parameters.AddWithValue("@excludedFingerprint", (object?)project.ExcludedDocumentsFingerprint ?? DBNull.Value);
            var projectId = projectCommand.ExecuteScalar();

            if (project.References.Count > 0 && projectId != null)
                foreach (var reference in project.References)
                {
                    refCommand.Parameters.Clear();
                    refCommand.Parameters.AddWithValue("@projectId", (long)projectId);
                    refCommand.Parameters.AddWithValue("@referencedProjectName", reference);
                    refCommand.ExecuteNonQuery();
                }
        }
    }

    private void InsertDocumentsAndBindings(string snapshotId, IReadOnlyList<DocumentVersion> documents, SqliteTransaction transaction)
    {
        using var docCommand = _connection.CreateCommand();
        docCommand.Transaction = transaction;
        docCommand.CommandText = """
            INSERT INTO documents (document_id, relative_path)
            VALUES (@documentId, @relativePath)
            ON CONFLICT(document_id) DO NOTHING;
            """;

        using var versionCommand = _connection.CreateCommand();
        versionCommand.Transaction = transaction;
        versionCommand.CommandText = """
            INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding,
                byte_count, line_starts, is_generated, origin)
            VALUES (@documentVersionId, @documentId, @contentHash, @content, @encoding,
                @byteCount, @lineStarts, @isGenerated, @origin)
            ON CONFLICT(document_version_id) DO UPDATE SET is_generated = excluded.is_generated
                WHERE document_versions.origin = excluded.origin;
            """;

        using var bindingCommand = _connection.CreateCommand();
        bindingCommand.Transaction = transaction;
        bindingCommand.CommandText = """
            INSERT INTO snapshot_documents (snapshot_id, document_version_id)
            VALUES (@snapshotId, @documentVersionId);
            """;

        foreach (var doc in documents)
        {
            var documentVersionId = doc.DocumentId + ":" + doc.ContentHash;

            docCommand.Parameters.Clear();
            docCommand.Parameters.AddWithValue("@documentId", doc.DocumentId);
            docCommand.Parameters.AddWithValue("@relativePath", doc.FilePath);
            docCommand.ExecuteNonQuery();

            versionCommand.Parameters.Clear();
            versionCommand.Parameters.AddWithValue("@documentVersionId", documentVersionId);
            versionCommand.Parameters.AddWithValue("@documentId", doc.DocumentId);
            versionCommand.Parameters.AddWithValue("@contentHash", doc.ContentHash);
            versionCommand.Parameters.AddWithValue("@content", (object?)doc.Content ?? DBNull.Value);
            versionCommand.Parameters.AddWithValue("@encoding", string.IsNullOrEmpty(doc.Encoding) ? DBNull.Value : doc.Encoding);
            versionCommand.Parameters.AddWithValue("@byteCount", doc.ByteCount > 0 ? doc.ByteCount : DBNull.Value);
            versionCommand.Parameters.AddWithValue("@lineStarts", string.IsNullOrEmpty(doc.LineStarts) ? DBNull.Value : doc.LineStarts);
            versionCommand.Parameters.AddWithValue("@isGenerated", doc.IsGenerated ? 1 : 0);
            versionCommand.Parameters.AddWithValue("@origin", doc.Origin);
            if (versionCommand.ExecuteNonQuery() == 0)
                throw new InvalidOperationException(
                    $"Document version '{documentVersionId}' already exists with a different origin.");

            bindingCommand.Parameters.Clear();
            bindingCommand.Parameters.AddWithValue("@snapshotId", snapshotId);
            bindingCommand.Parameters.AddWithValue("@documentVersionId", documentVersionId);
            bindingCommand.ExecuteNonQuery();
        }
    }

    internal void MarkSnapshotComplete(string snapshotId, SqliteTransaction? transaction = null)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE snapshots SET status = @status WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@status", SnapshotStatusValues.Complete);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.ExecuteNonQuery();
    }

    internal void SaveExcludedSymbols(string snapshotId, IReadOnlyDictionary<string, HashSet<string>> excludedByProject)
    {
        if (excludedByProject.Values.All(static symbols => symbols.Count == 0))
            return;

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO snapshot_excluded_symbols (snapshot_id, project_name, symbol_id) VALUES (@snapshot, @project, @symbol)";
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        var projectParameter = command.Parameters.Add("@project", SqliteType.Text);
        var symbolParameter = command.Parameters.Add("@symbol", SqliteType.Text);
        foreach (var (project, symbols) in excludedByProject)
        {
            projectParameter.Value = project;
            foreach (var symbol in symbols)
            {
                symbolParameter.Value = symbol;
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    internal Dictionary<string, HashSet<string>> LoadExcludedSymbolsByProject(string snapshotId)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT project_name, symbol_id FROM snapshot_excluded_symbols WHERE snapshot_id = @snapshot";
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            if (!result.TryGetValue(name, out var symbols))
                result[name] = symbols = new HashSet<string>(StringComparer.Ordinal);
            symbols.Add(reader.GetString(1));
        }
        return result;
    }

    internal Dictionary<string, string> LoadBuildInputs(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT normalized_path, sha256 FROM snapshot_build_inputs WHERE snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var inputs = new Dictionary<string, string>(PathNormalizer.PathComparer);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            inputs.Add(reader.GetString(0), reader.GetString(1));
        return inputs;
    }

    private void InsertBuildInputs(string snapshotId, IReadOnlyDictionary<string, string> buildInputs,
        SqliteTransaction transaction)
    {
        if (buildInputs.Count == 0)
            return;

        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO snapshot_build_inputs (snapshot_id, normalized_path, sha256)
            VALUES (@snapshotId, @path, @sha256);
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var pathParameter = command.Parameters.Add("@path", SqliteType.Text);
        var hashParameter = command.Parameters.Add("@sha256", SqliteType.Text);
        foreach (var (path, hash) in buildInputs)
        {
            pathParameter.Value = path;
            hashParameter.Value = hash;
            command.ExecuteNonQuery();
        }
    }

    internal void MarkSnapshotSelected(string snapshotId, DateTime selectedAtUtc,
        IReadOnlyDictionary<string, string>? buildInputs = null)
    {
        using var transaction = buildInputs is null ? null : _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE snapshots
            SET selected_at_utc = @selectedAtUtc
            WHERE snapshot_id = @snapshotId
              AND status = @completeStatus;
            """;
        command.Parameters.AddWithValue("@selectedAtUtc", selectedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@completeStatus", SnapshotStatusValues.Complete);
        if (command.ExecuteNonQuery() == 0 || transaction is null)
            return;

        command.CommandText = "DELETE FROM snapshot_build_inputs WHERE snapshot_id = @snapshotId;";
        command.Parameters.RemoveAt("@selectedAtUtc");
        command.Parameters.RemoveAt("@completeStatus");
        command.ExecuteNonQuery();
        InsertBuildInputs(snapshotId, buildInputs!, transaction);
        transaction.Commit();
    }

    internal bool TryMarkSnapshotFailed(string snapshotId, string reasonCode, string? message)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE snapshots
            SET status = @status, failure_reason_code = @reasonCode, failure_message = @message
            WHERE snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@status", SnapshotStatusValues.Failed);
        command.Parameters.AddWithValue("@reasonCode", reasonCode);
        command.Parameters.AddWithValue("@message", (object?)message ?? DBNull.Value);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    ///     Returns the newest failed snapshot, and only when no complete snapshot of the
    ///     same workspace was selected at or after it. A failure that the workspace has since
    ///     replaced with a complete snapshot is history, not a current failure.
    /// </summary>
    internal SnapshotFailureRow? GetLatestSnapshotFailure(string? workspaceId = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = string.IsNullOrEmpty(workspaceId)
            ? $"""
SELECT f.snapshot_id, f.failure_reason_code, f.failure_message, f.built_at_utc
                FROM snapshots f
                WHERE f.status = @status
                  AND NOT {SupersededFailureExistsSql}
                ORDER BY f.selected_at_utc DESC LIMIT 1;
"""
            : $"""
SELECT f.snapshot_id, f.failure_reason_code, f.failure_message, f.built_at_utc
                FROM snapshots f
                WHERE f.status = @status AND f.workspace_id = @workspaceId
                  AND NOT {SupersededFailureExistsSql}
                ORDER BY f.selected_at_utc DESC LIMIT 1;
""";
        command.Parameters.AddWithValue("@status", SnapshotStatusValues.Failed);
        command.Parameters.AddWithValue("@completeStatus", SnapshotStatusValues.Complete);
        if (!string.IsNullOrEmpty(workspaceId))
            command.Parameters.AddWithValue("@workspaceId", workspaceId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new SnapshotFailureRow(
            reader.GetString(0),
            reader.IsDBNull(1) ? "unknown" : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    internal SnapshotRow? LoadLatestSnapshot(string? workspaceId = null, string? excludedSnapshotId = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = string.IsNullOrEmpty(workspaceId)
            ? """
                SELECT s.snapshot_id, s.workspace_id, w.git_root, w.solution_path,
                       s.sdk_version, s.compiler_version, s.built_at_utc,
                       s.database_schema_version, s.output_schema_version,
                       s.extractor_version, s.tool_version, s.previous_snapshot_id,
                       s.skipped_adapters, s.build_strategy, s.selected_at_utc, s.analyzers_skipped,
                       s.configuration_hash, s.generated_trees_included
                FROM snapshots s
                JOIN workspaces w ON w.workspace_id = s.workspace_id
                WHERE s.status = @status
                  AND (@excludedSnapshotId IS NULL OR s.snapshot_id <> @excludedSnapshotId)
                ORDER BY s.selected_at_utc DESC
                LIMIT 1;
                """
            : """
                SELECT s.snapshot_id, s.workspace_id, w.git_root, w.solution_path,
                       s.sdk_version, s.compiler_version, s.built_at_utc,
                       s.database_schema_version, s.output_schema_version,
                       s.extractor_version, s.tool_version, s.previous_snapshot_id,
                       s.skipped_adapters, s.build_strategy, s.selected_at_utc, s.analyzers_skipped,
                       s.configuration_hash, s.generated_trees_included
                FROM snapshots s
                JOIN workspaces w ON w.workspace_id = s.workspace_id
                WHERE s.workspace_id = @workspaceId
                  AND s.status = @status
                  AND (@excludedSnapshotId IS NULL OR s.snapshot_id <> @excludedSnapshotId)
                ORDER BY s.selected_at_utc DESC
                LIMIT 1;
                """;
        command.Parameters.AddWithValue("@status", SnapshotStatusValues.Complete);
        command.Parameters.AddWithValue("@excludedSnapshotId", (object?)excludedSnapshotId ?? DBNull.Value);
        if (!string.IsNullOrEmpty(workspaceId))
            command.Parameters.AddWithValue("@workspaceId", workspaceId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var row = ReadSnapshotRow(reader);
        var documents = ReadDocumentVersions(row.SnapshotId);
        var projects = LoadProjects(row.SnapshotId);

        return new SnapshotRow
        {
            SnapshotId = row.SnapshotId,
            WorkspaceId = row.WorkspaceId,
            GitRoot = row.GitRoot,
            SolutionPath = row.SolutionPath,
            SdkVersion = row.SdkVersion,
            CompilerVersion = row.CompilerVersion,
            CreatedAtUtc = row.CreatedAtUtc,
            SelectedAtUtc = row.SelectedAtUtc,
            Documents = documents,
            DatabaseSchemaVersion = row.DatabaseSchemaVersion,
            OutputSchemaVersion = row.OutputSchemaVersion,
            ExtractorVersion = row.ExtractorVersion,
            ToolVersion = row.ToolVersion,
            PreviousSnapshotId = row.PreviousSnapshotId,
            Projects = projects,
            UnloadedProjects = ReadUnloadedProjects(row.SnapshotId),
            SkippedAdapters = row.SkippedAdapters,
            AnalyzersSkipped = row.AnalyzersSkipped,
            GeneratedTreesIncluded = row.GeneratedTreesIncluded,
            BuildStrategy = row.BuildStrategy,
            ConfigurationHash = row.ConfigurationHash
        };
    }

    internal SnapshotRow? LoadSnapshot(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT s.snapshot_id, s.workspace_id, w.git_root, w.solution_path,
                   s.sdk_version, s.compiler_version, s.built_at_utc,
                   s.database_schema_version, s.output_schema_version,
                   s.extractor_version, s.tool_version, s.previous_snapshot_id,
                   s.skipped_adapters, s.build_strategy, s.selected_at_utc, s.analyzers_skipped,
                   s.configuration_hash, s.generated_trees_included
            FROM snapshots s
            JOIN workspaces w ON w.workspace_id = s.workspace_id
            WHERE s.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var row = ReadSnapshotRow(reader);
        var documents = ReadDocumentVersions(row.SnapshotId);
        var projects = LoadProjects(row.SnapshotId);

        return new SnapshotRow
        {
            SnapshotId = row.SnapshotId,
            WorkspaceId = row.WorkspaceId,
            GitRoot = row.GitRoot,
            SolutionPath = row.SolutionPath,
            SdkVersion = row.SdkVersion,
            CompilerVersion = row.CompilerVersion,
            CreatedAtUtc = row.CreatedAtUtc,
            SelectedAtUtc = row.SelectedAtUtc,
            Documents = documents,
            DatabaseSchemaVersion = row.DatabaseSchemaVersion,
            OutputSchemaVersion = row.OutputSchemaVersion,
            ExtractorVersion = row.ExtractorVersion,
            ToolVersion = row.ToolVersion,
            PreviousSnapshotId = row.PreviousSnapshotId,
            Projects = projects,
            UnloadedProjects = ReadUnloadedProjects(row.SnapshotId),
            SkippedAdapters = row.SkippedAdapters,
            AnalyzersSkipped = row.AnalyzersSkipped,
            GeneratedTreesIncluded = row.GeneratedTreesIncluded,
            BuildStrategy = row.BuildStrategy,
            ConfigurationHash = row.ConfigurationHash
        };
    }

    /// <summary>
    ///     Loads the completeness-relevant fields of a snapshot (extractor
    ///     version, skipped adapters, project target frameworks) without the
    ///     expensive per-document read that <see cref="LoadLatestSnapshot" />
    ///     pays for. <see cref="SnapshotRow.Documents" /> is left empty.
    /// </summary>
    internal SnapshotRow? LoadSnapshotMetadata(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT s.snapshot_id, s.workspace_id, w.git_root, w.solution_path,
                   s.sdk_version, s.compiler_version, s.built_at_utc,
                   s.database_schema_version, s.output_schema_version,
                   s.extractor_version, s.tool_version, s.previous_snapshot_id,
                   s.skipped_adapters, s.build_strategy, s.selected_at_utc, s.analyzers_skipped,
                   s.configuration_hash, s.generated_trees_included
            FROM snapshots s
            JOIN workspaces w ON w.workspace_id = s.workspace_id
            WHERE s.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var row = ReadSnapshotRow(reader);
        var projects = LoadProjects(snapshotId);

        return new SnapshotRow
        {
            SnapshotId = row.SnapshotId,
            WorkspaceId = row.WorkspaceId,
            GitRoot = row.GitRoot,
            SolutionPath = row.SolutionPath,
            SdkVersion = row.SdkVersion,
            CompilerVersion = row.CompilerVersion,
            CreatedAtUtc = row.CreatedAtUtc,
            SelectedAtUtc = row.SelectedAtUtc,
            DatabaseSchemaVersion = row.DatabaseSchemaVersion,
            OutputSchemaVersion = row.OutputSchemaVersion,
            ExtractorVersion = row.ExtractorVersion,
            ToolVersion = row.ToolVersion,
            PreviousSnapshotId = row.PreviousSnapshotId,
            Projects = projects,
            SkippedAdapters = row.SkippedAdapters,
            AnalyzersSkipped = row.AnalyzersSkipped,
            GeneratedTreesIncluded = row.GeneratedTreesIncluded,
            BuildStrategy = row.BuildStrategy,
            ConfigurationHash = row.ConfigurationHash
        };
    }

    internal SnapshotBuildStamp? GetSnapshotBuildStamp(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT snapshot_id, built_at_utc, selected_at_utc
            FROM snapshots
            WHERE snapshot_id = @snapshotId AND status = @completeStatus AND built_at_utc IS NOT NULL;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@completeStatus", SnapshotStatusValues.Complete);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var builtAtUtc = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var selectedAtUtc = reader.IsDBNull(2)
            ? builtAtUtc
            : DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new SnapshotBuildStamp(reader.GetString(0), builtAtUtc, selectedAtUtc);
    }

    internal string? GetSnapshotGitRoot(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT w.git_root
            FROM snapshots s
            JOIN workspaces w ON w.workspace_id = s.workspace_id
            WHERE s.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return command.ExecuteScalar() as string;
    }

    private static SnapshotRow ReadSnapshotRow(SqliteDataReader reader)
    {
        var snapshotId = reader.GetString(0);
        var workspaceIdStr = reader.GetString(1);
        var gitRoot = reader.GetString(2);
        var solutionPath = reader.GetString(3);
        var sdkVersion = reader.IsDBNull(4) ? null : reader.GetString(4);
        var compilerVersion = reader.IsDBNull(5) ? null : reader.GetString(5);
        var builtAtUtc = DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        var databaseSchemaVersion = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);
        var outputSchemaVersion = reader.IsDBNull(8) ? 0 : reader.GetInt32(8);
        var extractorVersion = reader.IsDBNull(9) ? null : reader.GetString(9);
        var toolVersion = reader.IsDBNull(10) ? null : reader.GetString(10);
        var previousSnapshotId = reader.IsDBNull(11) ? null : reader.GetString(11);
        var skippedAdaptersRaw = reader.IsDBNull(12) ? "" : reader.GetString(12);
        var skippedAdapters = string.IsNullOrEmpty(skippedAdaptersRaw)
            ? new List<string>()
            : skippedAdaptersRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        var buildStrategy = reader.IsDBNull(13) ? SnapshotBuildStrategies.Incremental : reader.GetString(13);
        var selectedAtUtc = reader.IsDBNull(14)
            ? builtAtUtc
            : DateTime.Parse(reader.GetString(14), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var analyzersSkipped = !reader.IsDBNull(15) && reader.GetInt32(15) != 0;
        var configurationHash = reader.IsDBNull(16) ? null : reader.GetString(16);

        return new SnapshotRow
        {
            SnapshotId = snapshotId,
            WorkspaceId = workspaceIdStr,
            GitRoot = gitRoot,
            SolutionPath = solutionPath,
            SdkVersion = sdkVersion ?? "",
            CompilerVersion = compilerVersion ?? "",
            CreatedAtUtc = builtAtUtc,
            SelectedAtUtc = selectedAtUtc,
            DatabaseSchemaVersion = databaseSchemaVersion,
            OutputSchemaVersion = outputSchemaVersion,
            ExtractorVersion = extractorVersion ?? "",
            ToolVersion = toolVersion ?? "",
            PreviousSnapshotId = previousSnapshotId,
            SkippedAdapters = skippedAdapters,
            AnalyzersSkipped = analyzersSkipped,
            GeneratedTreesIncluded = reader.GetBoolean(17),
            BuildStrategy = buildStrategy,
            ConfigurationHash = configurationHash
        };
    }

    private List<DocumentVersion> ReadDocumentVersions(string snapshotId)
    {
        var documents = new List<DocumentVersion>();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.document_id, d.relative_path, dv.content_hash, dv.encoding,
                   dv.is_generated, dv.origin
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents d ON d.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            documents.Add(new DocumentVersion
            {
                DocumentId = reader.GetString(0),
                FilePath = reader.GetString(1),
                ContentHash = reader.GetString(2),
                Encoding = reader.IsDBNull(3) ? "" : reader.GetString(3),
                IsGenerated = reader.GetInt32(4) != 0,
                Origin = reader.GetString(5)
            });
        }

        return documents;
    }

    private List<string> ReadUnloadedProjects(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        // A loaded project with no source documents can also have a project-scoped
        // unreadable row. Its projects row distinguishes it from an unloaded path.
        command.CommandText = """
            SELECT b.project_name
            FROM binding_incompleteness b
            WHERE b.snapshot_id = @snapshotId
              AND b.document_path = ''
              AND b.reason = @reason
              AND NOT EXISTS (
                  SELECT 1 FROM projects p
                  WHERE p.snapshot_id = b.snapshot_id AND p.name = b.project_name
              )
            ORDER BY b.project_name;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@reason", BindingIncompletenessReason.ProjectUnreadable);

        var paths = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    private List<ProjectRow> LoadProjects(string snapshotId)
    {
        var projects = new List<ProjectRow>();
        var referencesByProjectId = new Dictionary<long, List<string>>();

        using var refCommand = _connection.CreateCommand();
        refCommand.CommandText = """
            SELECT pr.project_id, pr.referenced_project_name
            FROM project_references pr
            JOIN projects p ON p.project_id = pr.project_id
            WHERE p.snapshot_id = @snapshotId
            ORDER BY pr.project_id, pr.rowid;
            """;
        refCommand.Parameters.AddWithValue("@snapshotId", snapshotId);
        using (var refReader = refCommand.ExecuteReader())
        {
            while (refReader.Read())
            {
                var projectId = refReader.GetInt64(0);
                var referencedName = refReader.GetString(1);
                if (!referencesByProjectId.TryGetValue(projectId, out var refs))
                {
                    refs = [];
                    referencesByProjectId[projectId] = refs;
                }

                refs.Add(referencedName);
            }
        }

        using var projectCommand = _connection.CreateCommand();
        projectCommand.CommandText = """
            SELECT project_id, name, target_framework, metadata_reference_identities, compilation_options_fingerprint, document_paths_json, assembly_name, internals_visible_to, project_path, excluded_documents_fingerprint
            FROM projects
            WHERE snapshot_id = @snapshotId
            ORDER BY project_id;
            """;
        projectCommand.Parameters.AddWithValue("@snapshotId", snapshotId);
        using (var projectReader = projectCommand.ExecuteReader())
        {
            while (projectReader.Read())
            {
                var projectId = projectReader.GetInt64(0);
                projects.Add(new ProjectRow
                {
                    Name = projectReader.GetString(1),
                    TargetFramework = projectReader.IsDBNull(2) ? "" : projectReader.GetString(2),
                    References = referencesByProjectId.TryGetValue(projectId, out var refs) ? refs : [],
                    MetadataReferenceIdentitiesJson = projectReader.IsDBNull(3) ? null : projectReader.GetString(3),
                    CompilationOptionsFingerprint = projectReader.IsDBNull(4) ? null : projectReader.GetString(4),
                    DocumentPaths = projectReader.IsDBNull(5) ? null : JsonSerializer.Deserialize<List<string>>(projectReader.GetString(5)),
                    AssemblyName = projectReader.IsDBNull(6) ? null : projectReader.GetString(6),
                    InternalsVisibleToJson = projectReader.IsDBNull(7) ? null : projectReader.GetString(7),
                    ProjectPath = projectReader.IsDBNull(8) ? null : projectReader.GetString(8),
                    ExcludedDocumentsFingerprint = projectReader.IsDBNull(9) ? null : projectReader.GetString(9)
                });
            }
        }

        return projects;
    }

    internal string? GetLatestSnapshotId(string? workspaceId = null)
    {
        using var command = _connection.CreateCommand();
        if (!string.IsNullOrEmpty(workspaceId))
        {
            command.CommandText = "SELECT snapshot_id FROM snapshots WHERE workspace_id = @workspaceId AND status = @status ORDER BY selected_at_utc DESC LIMIT 1;";
            command.Parameters.AddWithValue("@workspaceId", workspaceId);
        }
        else
        {
            command.CommandText = "SELECT snapshot_id FROM snapshots WHERE status = @status ORDER BY selected_at_utc DESC LIMIT 1;";
        }

        command.Parameters.AddWithValue("@status", SnapshotStatusValues.Complete);

        return command.ExecuteScalar() as string;
    }

    internal string? GetSnapshotStatus(string snapshotId, string workspaceId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT status
            FROM snapshots
            WHERE snapshot_id = @snapshotId
              AND workspace_id = @workspaceId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@workspaceId", workspaceId);
        return command.ExecuteScalar() as string;
    }

    internal (string Status, string BuildStrategy)? GetExistingSnapshotState(string snapshotId, string workspaceId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT status, build_strategy
            FROM snapshots
            WHERE snapshot_id = @snapshotId
              AND workspace_id = @workspaceId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@workspaceId", workspaceId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return (reader.GetString(0), reader.GetString(1));
    }

    internal List<string> GetSnapshotIds(string workspaceId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT snapshot_id
            FROM snapshots
            WHERE workspace_id = @workspaceId
              AND status = @status
            ORDER BY selected_at_utc;
            """;
        command.Parameters.AddWithValue("@workspaceId", workspaceId);
        command.Parameters.AddWithValue("@status", SnapshotStatusValues.Complete);

        var results = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) results.Add(reader.GetString(0));
        return results;
    }

    internal int CountProjectsInSnapshot(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM projects WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
