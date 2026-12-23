using Lurp.Shared;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Lurp.Storage;

internal sealed class DiagnosticStore
{
    private readonly SqliteConnection _connection;

    public DiagnosticStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _connection.CreateFunction<byte[]?, byte[]?, long, byte[]?>(
            "lurp_diag_norm_marked", DiagnosticNormMarked, isDeterministic: true);
        _connection.CreateFunction<byte[]?, bool>(
            "lurp_diag_external_generated", IsExternalGeneratedPath, isDeterministic: true);
    }

    public void SaveDiagnostics(string snapshotId, IEnumerable<DiagnosticRecord> diagnostics)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO diagnostics (snapshot_id, project_name, document_path, severity, id, message,start_line, start_column, end_line, end_column)
                VALUES (@snapshotId, @projectName, @documentPath, @severity, @id, @message,@startLine, @startColumn, @endLine, @endColumn);
                """;
            var snapshotIdParam = command.Parameters.Add("@snapshotId", SqliteType.Text);
            snapshotIdParam.Value = snapshotId;
            var projectNameParam = command.Parameters.Add("@projectName", SqliteType.Text);
            var documentPathParam = command.Parameters.Add("@documentPath", SqliteType.Text);
            var severityParam = command.Parameters.Add("@severity", SqliteType.Text);
            var idParam = command.Parameters.Add("@id", SqliteType.Text);
            var messageParam = command.Parameters.Add("@message", SqliteType.Text);
            var startLineParam = command.Parameters.Add("@startLine", SqliteType.Integer);
            var startColumnParam = command.Parameters.Add("@startColumn", SqliteType.Integer);
            var endLineParam = command.Parameters.Add("@endLine", SqliteType.Integer);
            var endColumnParam = command.Parameters.Add("@endColumn", SqliteType.Integer);
            command.Prepare();

            foreach (var diag in diagnostics)
            {
                projectNameParam.Value = diag.ProjectName;
                documentPathParam.Value = (object?)diag.DocumentPath ?? DBNull.Value;
                severityParam.Value = diag.Severity;
                idParam.Value = diag.Id;
                messageParam.Value = diag.Message;
                startLineParam.Value = (object?)diag.StartLine ?? DBNull.Value;
                startColumnParam.Value = (object?)diag.StartColumn ?? DBNull.Value;
                endLineParam.Value = (object?)diag.EndLine ?? DBNull.Value;
                endColumnParam.Value = (object?)diag.EndColumn ?? DBNull.Value;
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

    public List<DiagnosticRecord> GetDiagnostics(string snapshotId, string? projectName = null)
    {
        using var command = _connection.CreateCommand();
        if (projectName != null)
        {
            command.CommandText = """
                SELECT project_name, document_path, severity, id, message,
                       start_line, start_column, end_line, end_column
                FROM diagnostics
                WHERE snapshot_id = @snapshotId AND project_name = @projectName
                ORDER BY diagnostic_id;
                """;
            command.Parameters.AddWithValue("@projectName", projectName);
        }
        else
        {
            command.CommandText = """
                SELECT project_name, document_path, severity, id, message,
                       start_line, start_column, end_line, end_column
                FROM diagnostics
                WHERE snapshot_id = @snapshotId
                ORDER BY diagnostic_id;
                """;
        }

        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        var results = new List<DiagnosticRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            results.Add(new DiagnosticRecord
            {
                ProjectName = reader.GetString(0),
                DocumentPath = reader.IsDBNull(1) ? null : reader.GetString(1),
                Severity = reader.GetString(2),
                Id = reader.GetString(3),
                Message = reader.GetString(4),
                StartLine = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                StartColumn = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                EndLine = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                EndColumn = reader.IsDBNull(8) ? null : reader.GetInt32(8)
            });
        return results;
    }

    public int CountDiagnostics(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM diagnostics WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Paged, keyset-based read over diagnostics. Ordered by <c>diagnostic_id</c>.
    ///     Supports pushdown filtering by project, severity, and id in SQL.
    ///     Schema 58 and later store relative <c>DocumentId</c> values in
    ///     <c>document_path</c>. Older snapshots can contain rooted paths.
    ///     Both the count and page queries normalize rooted paths and apply the
    ///     document and generated filters in SQL before paging.
    /// </summary>
    public DiagnosticsPage GetDiagnosticsPage(
        string snapshotId,
        string? projectName,
        string? documentPath,
        string? severity,
        bool excludeHidden,
        bool includeGenerated,
        string? id,
        int limit,
        DiagnosticsCursor? cursor,
        string? gitRoot)
    {
        if (string.IsNullOrEmpty(snapshotId))
            throw new ArgumentException("snapshotId is required.", nameof(snapshotId));
        if (limit <= 0)
            throw new ArgumentException("--limit must be a positive integer.");

        if (severity != null)
        {
            if (string.Equals(severity, "all", StringComparison.OrdinalIgnoreCase))
            {
                // wildcard: include every severity including Hidden — handled in SQL below
            }
            else if (!DiagnosticSeverityFilters.Values.Contains(severity, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Unknown severity '{severity}'; must be one of: Hidden, Info, Warning, Error, or 'all' (case-insensitive).");
            }
        }

        var fingerprint = DiagnosticsCursor.ComputeFingerprint(projectName, documentPath, severity, excludeHidden, includeGenerated, id);
        if (cursor != null)
        {
            cursor.Validate(snapshotId, fingerprint);
        }

        var hasProject = projectName != null;
        var hasSeverityFilter = severity != null && !string.Equals(severity, "all", StringComparison.OrdinalIgnoreCase);
        var severityIsWildcard = severity != null && string.Equals(severity, "all", StringComparison.OrdinalIgnoreCase);
        var hasId = id != null;
        var hasDocument = documentPath != null;

        string? normalizedGitRoot = null;
        var gitRootInvalid = false;
        if (gitRoot != null)
        {
            try
            {
                normalizedGitRoot = PathNormalizer.NormalizeRoot(gitRoot);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                gitRootInvalid = true;
            }
        }

        int totalCount;
        using (var countCmd = _connection.CreateCommand())
        {
            countCmd.CommandText = DiagnosticsCountSql(hasProject, hasSeverityFilter, severityIsWildcard, excludeHidden, hasId, hasDocument, includeGenerated);
            BindDiagnosticParameters(countCmd, snapshotId, normalizedGitRoot, gitRootInvalid, projectName, hasSeverityFilter, severity, hasId, id, documentPath);
            totalCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (totalCount == 0)
        {
            if (projectName != null && !ProjectExists(snapshotId, projectName))
                throw new ArgumentException(ProjectMessages.NotFound(projectName, snapshotId));
            if (documentPath != null
                && !new SnapshotDocumentStore(_connection).DocumentExists(documentPath, snapshotId)
                && !HasDiagnosticsForDocument(snapshotId, documentPath, normalizedGitRoot, gitRootInvalid))
                throw new ArgumentException(DocumentMessages.NotFound(documentPath, snapshotId));
        }

        var consumedBefore = 0;
        if (cursor != null)
        {
            if (cursor.Consumed is { } consumed)
            {
                consumedBefore = consumed;
            }
            else
            {
                using var beforeCmd = _connection.CreateCommand();
                beforeCmd.CommandText = DiagnosticsCountBeforeCursorSql(hasProject, hasSeverityFilter, severityIsWildcard, excludeHidden, hasId, hasDocument, includeGenerated);
                BindDiagnosticParameters(beforeCmd, snapshotId, normalizedGitRoot, gitRootInvalid, projectName, hasSeverityFilter, severity, hasId, id, documentPath);
                beforeCmd.Parameters.AddWithValue("@cursorLast", cursor.LastDiagnosticId);
                consumedBefore = Convert.ToInt32(beforeCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = DiagnosticsPageSql(hasProject, hasSeverityFilter, severityIsWildcard, excludeHidden, hasId, hasDocument, includeGenerated, cursor != null);
        BindDiagnosticParameters(cmd, snapshotId, normalizedGitRoot, gitRootInvalid, projectName, hasSeverityFilter, severity, hasId, id, documentPath);
        if (cursor != null)
            cmd.Parameters.AddWithValue("@cursorLast", cursor.LastDiagnosticId);
        cmd.Parameters.AddWithValue("@pageLimit", (long)limit + 1);

        var rows = new List<(long Id, DiagnosticEntry Entry)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var diagId = reader.GetInt64(0);
                var raw = new DiagnosticRecord
                {
                    ProjectName = reader.GetString(1),
                    DocumentPath = reader.IsDBNull(2) ? null : reader.GetString(2),
                    Severity = reader.GetString(3),
                    Id = reader.GetString(4),
                    Message = reader.GetString(5),
                    StartLine = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    StartColumn = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    EndLine = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                    EndColumn = reader.IsDBNull(9) ? null : reader.GetInt32(9)
                };
                string? normalized = reader.IsDBNull(10) ? null : reader.GetString(10);
                bool? inSnapshot = reader.IsDBNull(11) ? null : reader.GetInt32(11) != 0;
                rows.Add((diagId, new DiagnosticEntry(raw, normalized, inSnapshot, diagId)));
            }
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = (new DiagnosticsCursor(snapshotId, fingerprint, last.Id) { Consumed = consumedBefore + rows.Count }).Encode();
        }

        var items = rows.Select(r => r.Entry).ToList();
        return new DiagnosticsPage(items, nextCursor, totalCount, consumedBefore);
    }

    private static void BindDiagnosticParameters(
        SqliteCommand command,
        string snapshotId,
        string? normalizedGitRoot,
        bool gitRootInvalid,
        string? projectName,
        bool hasSeverityFilter,
        string? severity,
        bool hasId,
        string? id,
        string? documentPath)
    {
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@gitRootNorm", (object?)normalizedGitRoot ?? DBNull.Value);
        command.Parameters.AddWithValue("@gitRootInvalid", gitRootInvalid ? 1L : 0L);
        if (projectName != null)
            command.Parameters.AddWithValue("@projectName", projectName);
        if (hasSeverityFilter)
            command.Parameters.AddWithValue("@severity", severity!);
        if (hasId)
            command.Parameters.AddWithValue("@id", id!);
        if (documentPath != null)
            command.Parameters.AddWithValue("@documentPath", System.Text.Encoding.UTF8.GetBytes(documentPath));
    }

    private bool ProjectExists(string snapshotId, string projectName)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM projects WHERE snapshot_id = @snapshotId AND name = @projectName);";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@projectName", projectName);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    private bool HasDiagnosticsForDocument(string snapshotId, string documentPath, string? normalizedGitRoot, bool gitRootInvalid)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = DiagnosticsCountSql(hasProject: false, hasSeverityFilter: false, severityIsWildcard: true,
            excludeHidden: false, hasId: false, hasDocument: true, includeGenerated: true);
        BindDiagnosticParameters(command, snapshotId, normalizedGitRoot, gitRootInvalid, projectName: null,
            hasSeverityFilter: false, severity: null, hasId: false, id: null, documentPath);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    private const string SnapshotDocumentExistsSql = """
        EXISTS (
            SELECT 1
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId
              AND doc.relative_path COLLATE BINARY = normalized_path
        )
        """;

    private const string SnapshotGeneratedExistsSql = """
        EXISTS (
            SELECT 1
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId
              AND doc.relative_path COLLATE BINARY = normalized_path
              AND dv.is_generated <> 0
        )
        """;

    private const string GeneratedCaseSql = $"""
        CASE
            WHEN normalized_path IS NULL OR normalized_path = '' THEN 0
            WHEN path_failed <> 0 THEN lurp_diag_external_generated(x'01' || CAST(normalized_path AS BLOB))
            WHEN {SnapshotDocumentExistsSql}
                THEN CASE WHEN {SnapshotGeneratedExistsSql} THEN 1 ELSE 0 END
            ELSE lurp_diag_external_generated(x'01' || CAST(normalized_path AS BLOB))
        END
        """;

    private const string InSnapshotCaseSql = $"""
        CASE
            WHEN document_path IS NULL THEN NULL
            WHEN path_failed <> 0 THEN 0
            WHEN {SnapshotDocumentExistsSql} THEN 1
            ELSE 0
        END
        """;

    internal static string DiagnosticsPageSql(
        bool hasProject,
        bool hasSeverityFilter,
        bool severityIsWildcard,
        bool excludeHidden,
        bool hasId,
        bool hasDocument,
        bool includeGenerated,
        bool hasCursor) => $"""
        SELECT diagnostic_id, project_name, document_path, severity, id, message,
               start_line, start_column, end_line, end_column,
               normalized_path,
               {InSnapshotCaseSql} AS in_snapshot
        FROM (
            {DiagnosticsInnerSql(hasProject, hasSeverityFilter, severityIsWildcard, excludeHidden, hasId)}
        )
        {DiagnosticsOuterWhereSql(hasDocument, includeGenerated, hasCursor)}
        ORDER BY diagnostic_id
        LIMIT @pageLimit;
        """;

    internal static string DiagnosticsCountSql(
        bool hasProject,
        bool hasSeverityFilter,
        bool severityIsWildcard,
        bool excludeHidden,
        bool hasId,
        bool hasDocument,
        bool includeGenerated) => $"""
        SELECT COUNT(*)
        FROM (
            {DiagnosticsInnerSql(hasProject, hasSeverityFilter, severityIsWildcard, excludeHidden, hasId)}
        )
        {DiagnosticsOuterWhereSql(hasDocument, includeGenerated, hasCursor: false)};
        """;

    private static string DiagnosticsInnerSql(
        bool hasProject,
        bool hasSeverityFilter,
        bool severityIsWildcard,
        bool excludeHidden,
        bool hasId)
    {
        var where = "WHERE d.snapshot_id = @snapshotId";
        if (hasProject)
            where += " AND d.project_name = @projectName";

        if (hasSeverityFilter)
            where += " AND d.severity = @severity COLLATE NOCASE";
        else if (!severityIsWildcard && excludeHidden)
            where += " AND d.severity <> 'Hidden' COLLATE NOCASE";

        if (hasId)
            where += " AND d.id = @id";

        return $"""
            SELECT diagnostic_id, project_name, document_path, severity, id, message,
                   start_line, start_column, end_line, end_column,
                   CAST(substr(norm_marked, 2) AS TEXT) AS normalized_path,
                   (substr(norm_marked, 1, 1) = x'03') AS path_failed
            FROM (
                SELECT d.diagnostic_id, d.project_name, d.document_path, d.severity, d.id, d.message,
                       d.start_line, d.start_column, d.end_line, d.end_column,
                       lurp_diag_norm_marked(x'01' || CAST(d.document_path AS BLOB), x'01' || CAST(@gitRootNorm AS BLOB), @gitRootInvalid) AS norm_marked
                FROM diagnostics d
                {where}
                ORDER BY d.diagnostic_id
                LIMIT -1
            )
            """;
    }

    internal static string DiagnosticsCountBeforeCursorSql(
        bool hasProject,
        bool hasSeverityFilter,
        bool severityIsWildcard,
        bool excludeHidden,
        bool hasId,
        bool hasDocument,
        bool includeGenerated) => $"""
        SELECT COUNT(*)
        FROM (
            {DiagnosticsInnerSql(hasProject, hasSeverityFilter, severityIsWildcard, excludeHidden, hasId)}
        )
        {DiagnosticsOuterWhereSql(hasDocument, includeGenerated, hasCursor: true, cursorInclusive: true)};
        """;

    private static string DiagnosticsOuterWhereSql(bool hasDocument, bool includeGenerated, bool hasCursor, bool cursorInclusive = false)
    {
        var parts = new List<string>();
        if (hasDocument)
            parts.Add("CAST(normalized_path AS BLOB) = @documentPath");
        if (!includeGenerated)
            parts.Add($"({GeneratedCaseSql}) = 0");
        if (hasCursor)
            parts.Add(cursorInclusive ? "diagnostic_id <= @cursorLast" : "diagnostic_id > @cursorLast");
        return parts.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", parts);
    }

    private static byte[]? DiagnosticNormMarked(byte[]? documentPathBytes, byte[]? gitRootNormBytes, long gitRootInvalid)
    {
        var documentPath = DecodePathBytes(documentPathBytes);
        if (documentPath is null)
            return null;

        string normalized;
        bool conversionFailed;
        if (gitRootInvalid != 0)
        {
            conversionFailed = Path.IsPathRooted(documentPath);
            normalized = documentPath;
        }
        else if (gitRootNormBytes is null || !Path.IsPathRooted(documentPath))
        {
            conversionFailed = false;
            normalized = documentPath;
        }
        else
        {
            var normalizedRoot = DecodePathBytes(gitRootNormBytes)!;
            try
            {
                normalized = PathNormalizer.ToGitRelativeFromNormalizedRoot(documentPath, normalizedRoot);
                conversionFailed = false;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                normalized = documentPath;
                conversionFailed = true;
            }
        }

        var normalizedBytes = System.Text.Encoding.UTF8.GetBytes(normalized);
        var marked = new byte[normalizedBytes.Length + 1];
        marked[0] = conversionFailed ? (byte)3 : (byte)1;
        normalizedBytes.CopyTo(marked, 1);
        return marked;
    }

    private static string? DecodePathBytes(byte[]? bytes) =>
        bytes is null ? null
        : bytes.Length == 0 ? string.Empty
        : System.Text.Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1);

    private static bool IsExternalGeneratedPath(byte[]? normalizedPathBytes)
    {
        var normalizedPath = DecodePathBytes(normalizedPathBytes);
        if (string.IsNullOrEmpty(normalizedPath))
            return false;

        var forward = PathNormalizer.ToForwardSlash(normalizedPath);
        return GeneratedFilePaths.IsGenerated(forward) || BuildOutputPaths.IsBuildOutputPath(forward);
    }

    internal static string CopyUnaffectedDiagnosticsSql() => """
        INSERT INTO diagnostics (snapshot_id, project_name, document_path, severity, id, message, start_line, start_column, end_line, end_column)
        SELECT @toSnapshotId, project_name, document_path, severity, id, message,
               start_line, start_column, end_line, end_column
        FROM diagnostics
        WHERE snapshot_id = @fromSnapshotId
          AND project_name NOT IN (SELECT value FROM json_each(@affectedProjectNames))
        ORDER BY diagnostic_id;
        """;

    internal void CopyUnaffectedDiagnostics(SqliteTransaction transaction, string fromSnapshotId, string toSnapshotId,
        IReadOnlyCollection<string> affectedProjectNames)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CopyUnaffectedDiagnosticsSql();
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        SqlIdList.Bind(command, "@affectedProjectNames", affectedProjectNames);
        command.ExecuteNonQuery();
    }
}