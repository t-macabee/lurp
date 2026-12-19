using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Lurp.Storage;

internal sealed class AnnotationStore
{
    private readonly SqliteConnection _connection;

    public AnnotationStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public void SaveAnnotations(string snapshotId, IEnumerable<AnnotationRecord> annotations)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
                VALUES (@snapshotId, @symbolId, @kind, @value, @documentPath);
                """;
            var snapshotIdParam = command.Parameters.Add("@snapshotId", SqliteType.Text);
            snapshotIdParam.Value = snapshotId;
            var symbolIdParam = command.Parameters.Add("@symbolId", SqliteType.Text);
            var kindParam = command.Parameters.Add("@kind", SqliteType.Text);
            var valueParam = command.Parameters.Add("@value", SqliteType.Text);
            var documentPathParam = command.Parameters.Add("@documentPath", SqliteType.Text);
            command.Prepare();

            foreach (var ann in annotations)
            {
                symbolIdParam.Value = ann.SymbolId;
                kindParam.Value = ann.Kind;
                valueParam.Value = ann.Value;
                documentPathParam.Value = (object?)ann.DocumentPath ?? DBNull.Value;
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

    public long SaveUserAnnotation(string snapshotId, string symbolId, string kind, string value)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO workspace_annotations (workspace_id, symbol_id, kind, value)
            SELECT workspace_id, @symbolId, @kind, @value FROM snapshots WHERE snapshot_id = @snapshotId;
            SELECT 2 * annotation_id - 1 FROM workspace_annotations
            WHERE workspace_id = (SELECT workspace_id FROM snapshots WHERE snapshot_id = @snapshotId)
              AND symbol_id = @symbolId AND kind = @kind AND value = @value;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@symbolId", symbolId);
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@value", value);
        var id = command.ExecuteScalar();
        if (id is null || id is DBNull)
            throw new ArgumentException($"snapshot '{snapshotId}' not found.", nameof(snapshotId));
        return Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    private static string BuildAnnotationRowsSql(bool includeRawCursorBounds)
    {
        var extractorCursor = includeRawCursorBounds
            ? " AND annotation_id > @lastExtractorAnnotationId"
            : string.Empty;
        var workspaceCursor = includeRawCursorBounds
            ? " AND u.annotation_id > @lastWorkspaceAnnotationId"
            : string.Empty;
        return $"""
            SELECT 2 * annotation_id AS annotation_id, symbol_id, kind, value, document_path, snapshot_id
            FROM annotations WHERE snapshot_id = @snapshotId{extractorCursor}
            UNION ALL
            SELECT 2 * u.annotation_id - 1, u.symbol_id, u.kind, u.value, NULL, s.snapshot_id
            FROM workspace_annotations u
            JOIN snapshots s ON s.workspace_id = u.workspace_id
            JOIN snapshot_symbols ss ON ss.snapshot_id = s.snapshot_id AND ss.symbol_id = u.symbol_id
            WHERE s.snapshot_id = @snapshotId{workspaceCursor}
            """;
    }

    public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null)
    {
        using var command = _connection.CreateCommand();
        var where = BuildAnnotationsFilterWhereClause(command, snapshotId, symbolId, null, null, null);
        command.CommandText = $"SELECT annotation_id, symbol_id, kind, value, document_path FROM ({BuildAnnotationRowsSql(false)}) {where} ORDER BY annotation_id;";
        return ReadAnnotations(command);
    }

    public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds)
    {
        if (symbolIds.Count == 0)
            return [];
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT annotation_id, symbol_id, kind, value, document_path FROM ({BuildAnnotationRowsSql(false)}) WHERE snapshot_id = @snapshotId AND symbol_id IN (SELECT value FROM json_each(@symbolIds)) ORDER BY annotation_id;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);
        return ReadAnnotations(command);
    }

    private static List<AnnotationRecord> ReadAnnotations(SqliteCommand command)
    {
        var results = new List<AnnotationRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            results.Add(new AnnotationRecord(reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(0)));
        return results;
    }

    /// <summary>Retract a workspace note or one snapshot's extractor annotation.</summary>
    public bool TryRetractAnnotation(string snapshotId, long annotationId)
    {
        if (string.IsNullOrEmpty(snapshotId))
            throw new ArgumentException("snapshotId is required.", nameof(snapshotId));
        if (annotationId <= 0)
            throw new ArgumentException("annotationId must be a positive integer.");

        using var command = _connection.CreateCommand();
        command.CommandText = annotationId % 2 == 0
            ? "DELETE FROM annotations WHERE snapshot_id = @snapshotId AND annotation_id = @id;"
            : """
              DELETE FROM workspace_annotations
              WHERE annotation_id = @id
                AND workspace_id = (SELECT workspace_id FROM snapshots WHERE snapshot_id = @snapshotId)
                AND EXISTS (SELECT 1 FROM snapshot_symbols WHERE snapshot_id = @snapshotId
                            AND symbol_id = workspace_annotations.symbol_id);
              """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@id", annotationId / 2 + annotationId % 2);
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>
    ///     Paged, keyset-based read over annotations. Ordered by <c>annotation_id</c>.
    ///     Supports filtering by symbol, document path, and kind. Uses keyset pagination
    ///     (like SearchCursor/OutlineCursor) because the sequence comes from a SQL
    ///     ORDER BY whose sort key can be pushed into the next query.
    /// </summary>
    public AnnotationPage GetAnnotationsPage(
        string snapshotId,
        string? symbolId,
        string? documentPath,
        string? kind,
        int limit,
        AnnotationCursor? cursor)
    {
        if (string.IsNullOrEmpty(snapshotId))
            throw new ArgumentException("snapshotId is required.", nameof(snapshotId));
        if (limit <= 0)
            throw new ArgumentException("--limit must be a positive integer.");

        var fingerprint = AnnotationCursor.ComputeFingerprint(symbolId, documentPath, kind);
        if (cursor != null)
        {
            cursor.Validate(snapshotId, fingerprint);
        }

        // Total count (without cursor/limit) for the header.
        int totalCount;
        using (var countCmd = _connection.CreateCommand())
        {
            var where = BuildAnnotationsFilterWhereClause(countCmd, snapshotId, symbolId, documentPath, kind, cursor: null);
            countCmd.CommandText = $"SELECT COUNT(*) FROM ({BuildAnnotationRowsSql(false)}) {where};";
            totalCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var consumedBefore = cursor is null ? 0 : cursor.Consumed ?? CountAnnotationsBefore(snapshotId, symbolId, documentPath, kind, cursor.LastAnnotationId);
        var includeRawCursorBounds = cursor != null && cursor.LastAnnotationId >= 0;
        using var cmd = _connection.CreateCommand();
        var whereClause = BuildAnnotationsFilterWhereClause(cmd, snapshotId, symbolId, documentPath, kind, cursor);

        cmd.CommandText = $"""
            SELECT annotation_id, symbol_id, kind, value, document_path
            FROM ({BuildAnnotationRowsSql(includeRawCursorBounds)})
            {whereClause}
            ORDER BY annotation_id
            LIMIT @limitPlusOne;
            """;
        cmd.Parameters.AddWithValue("@limitPlusOne", limit + 1);
        if (includeRawCursorBounds)
        {
            var last = cursor!.LastAnnotationId;
            cmd.Parameters.AddWithValue("@lastExtractorAnnotationId", last / 2);
            cmd.Parameters.AddWithValue("@lastWorkspaceAnnotationId", last / 2 + last % 2);
        }

        var rows = new List<(long Id, AnnotationRecord Rec)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var rec = new AnnotationRecord(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    id);
                rows.Add((id, rec));
            }
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = (new AnnotationCursor(snapshotId, fingerprint, last.Id) { Consumed = consumedBefore + rows.Count }).Encode();
        }

        var items = rows.Select(r => r.Rec).ToList();
        return new AnnotationPage(items, nextCursor, totalCount, consumedBefore);
    }

    private int CountAnnotationsBefore(string snapshotId, string? symbolId, string? documentPath, string? kind, long lastAnnotationId)
    {
        using var command = _connection.CreateCommand();
        var where = BuildAnnotationsFilterWhereClause(command, snapshotId, symbolId, documentPath, kind, cursor: null);
        command.CommandText = $"SELECT COUNT(*) FROM ({BuildAnnotationRowsSql(false)}) {where} AND annotation_id <= @lastAnnotationId;";
        command.Parameters.AddWithValue("@lastAnnotationId", lastAnnotationId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string BuildAnnotationsFilterWhereClause(
        SqliteCommand command,
        string snapshotId,
        string? symbolId,
        string? documentPath,
        string? kind,
        AnnotationCursor? cursor)
    {
        var where = "WHERE snapshot_id = @snapshotId";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        if (symbolId != null)
        {
            where += " AND symbol_id = @symbolId";
            command.Parameters.AddWithValue("@symbolId", symbolId);
        }

        if (documentPath != null)
        {
            where += $"""
                  AND (
                      document_path = @documentPath
                      OR symbol_id IN (
                          SELECT d.symbol_id
                          FROM declarations d
                          {SnapshotDeclarationLink.Join("d", "sdecl")}
                          JOIN document_versions dv ON dv.document_version_id = d.document_version_id
                          JOIN documents doc ON doc.document_id = dv.document_id
                          WHERE doc.relative_path = @documentPath
                      )
                  )
                """;
            command.Parameters.AddWithValue("@documentPath", documentPath);
        }

        if (kind != null)
        {
            where += " AND kind = @kind";
            command.Parameters.AddWithValue("@kind", kind);
        }

        if (cursor != null)
        {
            where += " AND annotation_id > @lastAnnotationId";
            command.Parameters.AddWithValue("@lastAnnotationId", cursor.LastAnnotationId);
        }

        return where;
    }

    internal static string CopySurvivingAnnotationsSql() => """
        INSERT INTO annotations (snapshot_id, symbol_id, kind, value, document_path)
        SELECT @toSnapshotId, a.symbol_id, a.kind, a.value, a.document_path
        FROM annotations a
        WHERE a.snapshot_id = @fromSnapshotId
          AND (a.document_path IS NULL
               OR a.document_path NOT IN (SELECT value FROM json_each(@scopeDocumentPaths)))
          AND EXISTS (
              SELECT 1 FROM snapshot_symbols ss
              WHERE ss.snapshot_id = @toSnapshotId AND ss.symbol_id = a.symbol_id
          )
        ORDER BY a.annotation_id;
        """;

    internal void CopySurvivingAnnotations(SqliteTransaction transaction, string fromSnapshotId, string toSnapshotId,
        IReadOnlyCollection<string> scopeDocumentPaths)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CopySurvivingAnnotationsSql();
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        SqlIdList.Bind(command, "@scopeDocumentPaths", scopeDocumentPaths);
        command.ExecuteNonQuery();
    }

    internal void PruneOrphanAnnotations(string snapshotId, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM annotations
            WHERE snapshot_id = @snapshotId
              AND NOT EXISTS (
                  SELECT 1 FROM snapshot_symbols
                  WHERE snapshot_id = @snapshotId AND symbol_id = annotations.symbol_id
              );
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.ExecuteNonQuery();
    }

}
