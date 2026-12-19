using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lurp.Storage;

internal sealed class DeclarationReadStore
{
    private static readonly byte[] DeclaredNamePlaceholder = "<DECLARED_NAME>"u8.ToArray();
    private const string AssemblySimpleNameCollation = "lurp_assembly_simple_name";
    private readonly SqliteConnection _connection;

    internal DeclarationReadStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _connection.CreateCollation(AssemblySimpleNameCollation, static (left, right) =>
            ProjectFacts.AssemblyNameComparer.Compare(
                left == null ? null : MetadataReferenceIdentity.SimpleName(left),
                right == null ? null : MetadataReferenceIdentity.SimpleName(right)));
    }

    internal static string SymbolDeclarationAggregateColumns() => $"""
                   (SELECT COUNT(*) FROM declarations d2
                      {SnapshotDeclarationLink.Join("d2", "sdecl2")}
                    WHERE d2.symbol_id = s.symbol_id) AS decl_count,
                   (SELECT MAX(d3.is_partial) FROM declarations d3
                      {SnapshotDeclarationLink.Join("d3", "sdecl3")}
                    WHERE d3.symbol_id = s.symbol_id) AS is_partial
        """;

    internal IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.symbol_id, s.doc_comment_id, s.assembly_identity, s.kind, ss.fqn, ss.metadata_json,
            {SymbolDeclarationAggregateColumns()}
            FROM symbols s
            JOIN snapshot_symbols ss ON ss.symbol_id = s.symbol_id
            WHERE s.symbol_id = @symbolId AND ss.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@symbolId", symbolId);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return ReadSymbolInfo(reader);
    }

    internal static string SymbolInfosSql => """
        SELECT s.symbol_id, s.doc_comment_id, s.assembly_identity, s.kind, ss.fqn, ss.metadata_json,
               COUNT(sdecl.declaration_id) AS decl_count,
               MAX(CASE WHEN sdecl.declaration_id IS NOT NULL THEN d.is_partial END) AS is_partial
        FROM json_each(@symbolIds) j
        JOIN snapshot_symbols ss ON ss.snapshot_id = @snapshotId AND ss.symbol_id = j.value
        JOIN symbols s ON s.symbol_id = ss.symbol_id
        LEFT JOIN declarations d ON d.symbol_id = ss.symbol_id
        LEFT JOIN snapshot_declarations sdecl ON sdecl.snapshot_id = ss.snapshot_id AND sdecl.declaration_id = d.declaration_id
        GROUP BY s.symbol_id, s.doc_comment_id, s.assembly_identity, s.kind, ss.fqn, ss.metadata_json;
        """;

    internal Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, IndexedSymbolInfo>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return result;

        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = SymbolInfosSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", ids);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = ReadSymbolInfo(reader);
            result[info.SymbolId.Value] = info;
        }

        return result;
    }

    internal static string AccessorsBySymbolSql => $"""
        SELECT json_extract(j.value, '$[0]'), e.target_symbol_id,
               json_extract(ss.metadata_json, '$.{SymbolMetadataKeys.AccessorKind}')
        FROM json_each(@requests) j
        CROSS JOIN edges e ON e.snapshot_id = @snapshotId
                          AND e.source_symbol_id = json_extract(j.value, '$[1]')
                          AND e.kind = 'Declares'
        JOIN snapshot_symbols ss ON ss.snapshot_id = e.snapshot_id AND ss.symbol_id = e.target_symbol_id
        WHERE json_extract(ss.metadata_json, '$.{SymbolMetadataKeys.AssociatedSymbol}') = json_extract(j.value, '$[2]')
        ORDER BY json_extract(j.value, '$[0]'), e.target_symbol_id;
        """;

    internal Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(
        string snapshotId, IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default)
    {
        var ids = associatedSymbolIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, List<(string SymbolId, string AccessorKind)>>(StringComparer.Ordinal);
        foreach (var id in ids)
            result[id] = [];
        var requests = new List<string[]>();
        foreach (var associatedId in ids)
        {
            var typeId = SymbolId.DeriveContainingTypeSymbolId(associatedId);
            if (typeId != null)
                requests.Add([associatedId, typeId, SymbolId.DocCommentIdOf(associatedId)]);
        }
        if (requests.Count == 0)
            return result;

        cancellationToken.ThrowIfCancellationRequested();
        // Scope the metadata lookup to the declaring type's members.
        using var command = _connection.CreateCommand();
        command.CommandText = AccessorsBySymbolSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@requests", JsonSerializer.Serialize(requests));

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.IsDBNull(2))
                continue;
            var associatedId = reader.GetString(0);
            if (!result.TryGetValue(associatedId, out var accessors))
                result[associatedId] = accessors = [];
            accessors.Add((reader.GetString(1), reader.GetString(2)));
        }

        return result;
    }

    internal static string DeclarationPartsSql(bool includeGenerated, string viewStart, string viewEnd, bool includeContent = false)
    {
        return $"""
        SELECT d.symbol_id, d.document_version_id, doc.relative_path, COALESCE(d.is_generated, 0),
               d.full_start, d.full_end, d.{viewStart}, d.{viewEnd},
               {(includeContent ? "dv.content, dv.line_starts" : "length(dv.content)")}
        FROM json_each(@symbolIds) j
        CROSS JOIN snapshot_symbols ss ON ss.snapshot_id = @snapshotId AND ss.symbol_id = j.value
        CROSS JOIN declarations d ON d.symbol_id = ss.symbol_id
        CROSS {SnapshotDeclarationLink.Join("d", "sdecl")}
        JOIN document_versions dv ON dv.document_version_id = d.document_version_id
        JOIN documents doc ON doc.document_id = dv.document_id
        {(includeGenerated ? "" : "WHERE COALESCE(d.is_generated, 0) = 0")}
        ORDER BY j.key, doc.relative_path, d.full_start, d.full_end;
        """;
    }

    internal static (string Start, string End) ViewColumns(ViewKind viewKind)
    {
        switch (viewKind)
        {
            case ViewKind.Declaration:
                return ("full_start", "full_end");
            case ViewKind.Signature:
                return ("signature_start", "signature_end");
            case ViewKind.Body:
                return ("body_start", "body_end");
            // default: ContainingType/Surrounding intentionally routed to GetContainingTypeSource/GetSurroundingLines — throw is intentional
            default:
                throw new ArgumentOutOfRangeException(nameof(viewKind), viewKind,
                    "Use GetContainingTypeSource or GetSurroundingLines for this view kind.");
        }
    }

    internal Dictionary<string, List<DeclarationPart>> GetDeclarationParts(
        string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated,
        ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, List<DeclarationPart>>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return result;

        cancellationToken.ThrowIfCancellationRequested();
        var (viewStart, viewEnd) = ViewColumns(view);
        using var command = _connection.CreateCommand();
        command.CommandText = DeclarationPartsSql(includeGenerated, viewStart, viewEnd, includeContent);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", ids);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var symbolId = reader.GetString(0);
            if (!result.TryGetValue(symbolId, out var parts))
                result[symbolId] = parts = [];
            var documentVersionId = reader.GetString(1);
            byte[]? content = null;
            int[]? lineStarts = null;
            int? documentBytes;
            if (includeContent)
            {
                content = reader.IsDBNull(8) ? null : (byte[])reader[8];
                lineStarts = SourceLineMap.ParseLineStarts(reader.IsDBNull(9) ? null : reader.GetString(9), documentVersionId);
                documentBytes = content?.Length;
            }
            else
            {
                documentBytes = reader.IsDBNull(8) ? null : reader.GetInt32(8);
            }

            parts.Add(new DeclarationPart(
                symbolId,
                documentVersionId,
                reader.GetString(2),
                reader.GetInt32(3) == 1,
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                documentBytes,
                content,
                lineStarts));
        }

        return result;
    }

    internal static string DeclarationDocumentsSql => $"""
        WITH requested AS (
            SELECT DISTINCT d.document_version_id
            FROM json_each(@documentVersionIds) j
            CROSS JOIN declarations d ON d.document_version_id = j.value
            CROSS JOIN snapshot_declarations sdecl ON sdecl.declaration_id = d.declaration_id
                AND sdecl.snapshot_id = @snapshotId
        )
        SELECT dv.document_version_id, dv.content, dv.line_starts
        FROM requested r
        JOIN document_versions dv ON dv.document_version_id = r.document_version_id
        ORDER BY dv.document_version_id;
        """;

    internal Dictionary<string, DeclarationDocument> GetDeclarationDocuments(
        string snapshotId, IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default)
    {
        var ids = documentVersionIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, DeclarationDocument>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return result;

        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = DeclarationDocumentsSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@documentVersionIds", ids);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var versionId = reader.GetString(0);
            var content = reader.IsDBNull(1) ? null : (byte[])reader[1];
            var lineStarts = SourceLineMap.ParseLineStarts(reader.IsDBNull(2) ? null : reader.GetString(2), versionId);
            result[versionId] = new DeclarationDocument(versionId, content, lineStarts);
        }

        return result;
    }

    internal string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false)
    {
        return ComposeSymbolSource(ReadSingleSymbolParts(symbolId, snapshotId, viewKind, includeGenerated)
            .Select(static part => (part.Content, part.ViewStart, part.ViewEnd, part.DocumentVersionId)));
    }

    private List<DeclarationPart> ReadSingleSymbolParts(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated)
    {
        var parts = GetDeclarationParts(snapshotId, [symbolId], includeGenerated, viewKind, includeContent: true);
        return parts.TryGetValue(symbolId, out var list) ? list : [];
    }

    internal static string? ComposeSymbolSource(
        IEnumerable<(byte[]? Content, int? Start, int? End, string DocumentVersionId)> spans)
    {
        var views = new List<string>();
        foreach (var (content, start, end, documentVersionId) in spans)
        {
            if (content is null || start is null || end is null)
                continue;
            var source = SourceLineMap.SliceUtf8(content, start.Value, end.Value, documentVersionId);
            if (!views.Contains(source, StringComparer.Ordinal))
                views.Add(source);
        }
        return views.Count == 0 ? null : string.Join("\n\n", views);
    }

    /// <summary>
    ///     The query of <see cref="GetGeneratedOnlySourceSymbolIds" />: the rows that
    ///     <see cref="GetDeclarationParts" /> reads for the full span of each listed symbol, with
    ///     <c>length(dv.content)</c> in place of the content blob. The CROSS JOINs fix the loop
    ///     order: id list, snapshot symbol, its declarations, then one link probe per
    ///     declaration. Otherwise SQLite can read every declaration link of the snapshot.
    /// </summary>
    internal static string GeneratedOnlySourceSql() => $"""
        SELECT ss.symbol_id, COALESCE(d.is_generated, 0) = 0, dv.document_version_id, dv.line_starts,
               d.full_start, d.full_end, length(dv.content)
        FROM json_each(@symbolIds) j
        CROSS JOIN snapshot_symbols ss ON ss.snapshot_id = @snapshotId AND ss.symbol_id = j.value
        CROSS JOIN declarations d ON d.symbol_id = ss.symbol_id
        CROSS {SnapshotDeclarationLink.Join("d", "sdecl")}
        JOIN document_versions dv ON dv.document_version_id = d.document_version_id
        JOIN documents doc ON doc.document_id = dv.document_id;
        """;

    /// <summary>
    ///     One query for the generated-only test of many symbols. A declaration is readable when
    ///     <see cref="GetSymbolSource" /> slices it: its content and both full-span endpoints are
    ///     present. A symbol is listed when it has a readable declaration and none of its readable
    ///     declarations passes the non-generated filter. Stored data that
    ///     <see cref="GetSymbolSource" /> rejects throws here too: unparsable <c>line_starts</c> on
    ///     any row, and a readable span outside its content.
    /// </summary>
    internal IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = GeneratedOnlySourceSql();
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);

        var readable = new HashSet<string>(StringComparer.Ordinal);
        var readableNonGenerated = new HashSet<string>(StringComparer.Ordinal);
        var checkedLineStarts = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var documentVersionId = reader.GetString(2);
            if (checkedLineStarts.Add(documentVersionId))
                SourceLineMap.ParseLineStarts(reader.IsDBNull(3) ? null : reader.GetString(3), documentVersionId);
            if (reader.IsDBNull(4) || reader.IsDBNull(5) || reader.IsDBNull(6))
                continue;

            SourceLineMap.ValidateSpan(reader.GetInt32(6), reader.GetInt32(4), reader.GetInt32(5), documentVersionId);
            var symbolId = reader.GetString(0);
            readable.Add(symbolId);
            if (reader.GetBoolean(1))
                readableNonGenerated.Add(symbolId);
        }

        readable.ExceptWith(readableNonGenerated);
        return readable;
    }

    /// <summary>
    ///     The query of <see cref="GetDeclarationSourceSpans" />: the declarations that
    ///     <see cref="GetDeclarationParts" /> reads for the full span of each listed symbol, cut
    ///     to those that <see cref="GetSymbolSource" /> slices (content and both endpoints present),
    ///     with no content blob. The CROSS JOINs fix the loop order as in
    ///     <see cref="GeneratedOnlySourceSql" />.
    /// </summary>
    internal static string DeclarationSourceSpansSql(bool includeGenerated) => $"""
        SELECT d.symbol_id, d.document_version_id, d.full_start, d.full_end
        FROM json_each(@symbolIds) j
        CROSS JOIN snapshot_symbols ss ON ss.snapshot_id = @snapshotId AND ss.symbol_id = j.value
        CROSS JOIN declarations d ON d.symbol_id = ss.symbol_id
        CROSS {SnapshotDeclarationLink.Join("d", "sdecl")}
        JOIN document_versions dv ON dv.document_version_id = d.document_version_id
        JOIN documents doc ON doc.document_id = dv.document_id
        WHERE d.full_start IS NOT NULL AND d.full_end IS NOT NULL AND dv.content IS NOT NULL
        {(includeGenerated ? "" : "AND COALESCE(d.is_generated, 0) = 0")};
        """;

    /// <summary>
    ///     For each listed symbol, the full spans of the declarations whose source
    ///     <see cref="GetSymbolSource" /> (declaration view, same <paramref name="includeGenerated" />)
    ///     joins into the symbol's source. A symbol with no such declaration has no entry. Reads
    ///     no document content.
    /// </summary>
    internal Dictionary<string, List<DeclarationSourceSpan>> GetDeclarationSourceSpans(string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = DeclarationSourceSpansSql(includeGenerated);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);

        var result = new Dictionary<string, List<DeclarationSourceSpan>>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var symbolId = reader.GetString(0);
            if (!result.TryGetValue(symbolId, out var spans))
                result[symbolId] = spans = [];
            spans.Add(new DeclarationSourceSpan(reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        return result;
    }

    internal string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT s.doc_comment_id, s.assembly_identity
            FROM symbols s
            JOIN snapshot_symbols ss ON ss.symbol_id = s.symbol_id
            WHERE s.symbol_id = @symbolId AND ss.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@symbolId", symbolId);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var docCommentId = reader.GetString(0);
        var assemblyIdentity = reader.GetString(1);

        var parentDocCommentId = DeriveParentTypeDocCommentId(docCommentId);
        if (parentDocCommentId == null)
            return null;

        var parentSymbolId = SymbolId.Compose(parentDocCommentId, assemblyIdentity);

        return GetSymbolSource(parentSymbolId, snapshotId, ViewKind.Declaration, includeGenerated);
    }

    internal string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated)
    {
        var views = new List<string>();
        foreach (var span in ReadSingleSymbolParts(symbolId, snapshotId, ViewKind.Declaration, includeGenerated))
        {
            if (span.Content == null || span.ViewStart == null || span.ViewEnd == null || span.LineStarts is not { Length: > 0 })
                continue;

            // These are 0-based indexes into line_starts (never consumer-facing
            // line numbers); names carry the Index suffix to keep the boundary
            // with the 1-based DeclarationLocation values self-documenting.
            var startLineIndex = SourceLineMap.FindLineIndex(span.LineStarts, span.ViewStart.Value);
            var endLineIndex = SourceLineMap.FindEndLineIndex(span.LineStarts, span.ViewStart.Value, span.ViewEnd.Value);
            var (byteStart, byteEnd, _, _) = SourceLineMap.ExpandLineWindow(
                span.LineStarts, startLineIndex, endLineIndex, contextLines, span.Content.Length);
            var source = SourceLineMap.SliceUtf8(span.Content, byteStart, byteEnd, span.DocumentVersionId);
            if (!views.Contains(source, StringComparer.Ordinal))
                views.Add(source);
        }

        return views.Count == 0 ? null : string.Join("\n\n", views);
    }

    /// <summary>
    ///     The document paths of the declarations that <see cref="GetDeclarationLocations" /> maps to a
    ///     location with <c>includeGenerated: false</c>, for many symbols in one query. The predicate is
    ///     the null test of <see cref="SourceLineMap.MapDeclaration" />, applied in SQL, so neither the
    ///     content blob nor the line starts leave the database. Positions are not computed, so the span
    ///     and line-start checks of the location reader do not run here. CROSS JOIN keeps
    ///     <c>declarations</c> outermost: without planner statistics, SQLite otherwise starts from
    ///     every declaration link of the snapshot.
    /// </summary>
    internal static string DeclarationDocumentPathsSql => $"""
        SELECT DISTINCT d.symbol_id, doc.relative_path
        FROM declarations d
        CROSS {SnapshotDeclarationLink.Join("d", "sdecl")}
        JOIN document_versions dv ON dv.document_version_id = d.document_version_id
        JOIN documents doc ON doc.document_id = dv.document_id
        WHERE d.symbol_id IN (SELECT value FROM json_each(@symbolIds))
          AND COALESCE(d.is_generated, 0) = 0
          AND d.full_start IS NOT NULL AND d.full_end IS NOT NULL
          AND dv.line_starts IS NOT NULL AND dv.line_starts <> ''
          AND dv.content IS NOT NULL;
        """;

    /// <returns>
    ///     Symbol ID to its declaration document paths. A symbol with no such declaration has no key.
    /// </returns>
    internal Dictionary<string, List<string>> GetDeclarationDocumentPaths(string snapshotId, IReadOnlyCollection<string> symbolIds)
    {
        var results = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (symbolIds.Count == 0)
            return results;

        using var command = _connection.CreateCommand();
        command.CommandText = DeclarationDocumentPathsSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var symbolId = reader.GetString(0);
            if (!results.TryGetValue(symbolId, out var paths))
                results[symbolId] = paths = [];
            paths.Add(reader.GetString(1));
        }

        return results;
    }

    internal List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT doc.relative_path, d.full_start, d.full_end, dv.line_starts, dv.content,
                   COALESCE(d.is_generated, 0), d.document_version_id
            FROM declarations d
            {SnapshotDeclarationLink.Join("d", "sdecl")}
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE d.symbol_id = @symbolId
            """;
        if (!includeGenerated)
            command.CommandText += " AND COALESCE(d.is_generated, 0) = 0";
        command.CommandText += " ORDER BY doc.relative_path, d.full_start, d.full_end;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@symbolId", symbolId);

        var results = new List<DeclarationLocation>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var documentVersionId = reader.GetString(6);
            var location = SourceLineMap.MapDeclaration(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                SourceLineMap.ParseLineStarts(reader.IsDBNull(3) ? null : reader.GetString(3), documentVersionId),
                reader.IsDBNull(4) ? null : (byte[])reader[4],
                reader.GetInt32(5) == 1,
                documentVersionId,
                symbolId);
            if (location != null)
                results.Add(location);
        }

        return results;
    }

    internal Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT d.symbol_id, d.document_version_id
            FROM declarations d
            {SnapshotDeclarationLink.Join("d", "sdecl")}
            ORDER BY d.symbol_id, d.document_version_id;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        return ReadDocumentVersionIdsBySymbol(command, cancellationToken);
    }

    // The scoped form of the full map above: the same rows restricted to the listed symbols.
    internal static string DocumentVersionIdsBySymbolsSql() => $"""
        SELECT d.symbol_id, d.document_version_id
        FROM json_each(@symbolIds) j
        CROSS JOIN declarations d ON d.symbol_id = j.value
        {SnapshotDeclarationLink.Join("d", "sdecl")}
        ORDER BY d.symbol_id, d.document_version_id;
        """;

    internal Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = DocumentVersionIdsBySymbolsSql();
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);

        return ReadDocumentVersionIdsBySymbol(command, cancellationToken);
    }

    private static Dictionary<string, List<string>> ReadDocumentVersionIdsBySymbol(SqliteCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var symbolId = reader.GetString(0);
            if (!result.TryGetValue(symbolId, out var documentVersionIds))
            {
                documentVersionIds = [];
                result[symbolId] = documentVersionIds;
            }

            var documentVersionId = reader.GetString(1);
            if (documentVersionIds.Count == 0 || documentVersionIds[^1] != documentVersionId)
                documentVersionIds.Add(documentVersionId);
        }

        return result;
    }

    internal Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT s.symbol_id, s.doc_comment_id, ss.fqn, ss.metadata_json, s.kind
            FROM snapshot_symbols ss
            JOIN symbols s ON s.symbol_id = ss.symbol_id
            WHERE ss.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        var result = new Dictionary<string, SymbolDiffInfo>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(reader.GetString(0), new SymbolDiffInfo(
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                Enum.TryParse<IndexedSymbolKind>(reader.GetString(4), true, out var kind) ? kind : IndexedSymbolKind.Unknown));
        }

        return result;
    }

    internal static IndexedSymbolInfo ReadSymbolInfo(SqliteDataReader reader)
    {
        var sid = new SymbolId(reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(4) ? null : reader.GetString(4));

        var kindStr = reader.GetString(3);
        if (!Enum.TryParse<IndexedSymbolKind>(kindStr, true, out var kind))
            kind = IndexedSymbolKind.Unknown;

        return new IndexedSymbolInfo(sid, kind, reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetInt32(6),
            !reader.IsDBNull(7) && reader.GetInt32(7) == 1);
    }

    internal IReadOnlyList<SymbolTransitionCandidate> LoadTransitionCandidates(
        string snapshotId,
        IReadOnlyCollection<string> symbolIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (symbolIds.Count == 0)
            return [];

        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.symbol_id, s.kind, s.assembly_identity, ss.fqn,
                   d.signature_start, d.signature_end,
                   d.name_start, d.name_end,
                   d.body_start, d.body_end,
                   doc.relative_path, dv.content
            FROM snapshot_symbols ss
            JOIN symbols s ON s.symbol_id = ss.symbol_id
            JOIN declarations d ON d.symbol_id = ss.symbol_id
            {SnapshotDeclarationLink.Join("d", "sdecl", "ss.snapshot_id")}
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE ss.snapshot_id = @snapshotId
              AND s.symbol_id IN (SELECT value FROM json_each(@symbolIds))
              AND (d.is_generated = 0 OR d.is_generated IS NULL)
            ORDER BY s.symbol_id, doc.relative_path, d.signature_start;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);

        var declarationsBySymbol = new Dictionary<string, List<DeclarationFingerprint>>(StringComparer.Ordinal);
        var symbolMeta = new Dictionary<string, (IndexedSymbolKind Kind, string AssemblyIdentity, string? Fqn)>(StringComparer.Ordinal);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var symbolId = reader.GetString(0);
            var kindStr = reader.GetString(1);
            var assemblyIdentity = reader.GetString(2);
            var fqn = reader.IsDBNull(3) ? null : reader.GetString(3);
            var sigStart = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4);
            var sigEnd = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5);
            var nameStart = reader.IsDBNull(6) ? (int?)null : reader.GetInt32(6);
            var nameEnd = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7);
            var bodyStart = reader.IsDBNull(8) ? (int?)null : reader.GetInt32(8);
            var bodyEnd = reader.IsDBNull(9) ? (int?)null : reader.GetInt32(9);
            var documentPath = reader.GetString(10);
            var content = reader.IsDBNull(11) ? null : (byte[])reader[11];

            if (!symbolMeta.ContainsKey(symbolId))
            {
                if (!Enum.TryParse<IndexedSymbolKind>(kindStr, true, out var kind))
                    kind = IndexedSymbolKind.Unknown;
                symbolMeta[symbolId] = (kind, assemblyIdentity, fqn);
            }

            if (content == null || sigStart == null || sigEnd == null ||
                nameStart == null || nameEnd == null ||
                !(sigStart <= nameStart && nameStart <= nameEnd && nameEnd <= sigEnd) ||
                sigEnd > content.Length)
                continue;

            var beforeLen = nameStart.Value - sigStart.Value;
            var afterLen = sigEnd.Value - nameEnd.Value;
            var normalizedSig = new byte[beforeLen + DeclaredNamePlaceholder.Length + afterLen];
            var pos = 0;
            Buffer.BlockCopy(content, sigStart.Value, normalizedSig, pos, beforeLen);
            pos += beforeLen;
            Buffer.BlockCopy(DeclaredNamePlaceholder, 0, normalizedSig, pos, DeclaredNamePlaceholder.Length);
            pos += DeclaredNamePlaceholder.Length;
            if (afterLen > 0) Buffer.BlockCopy(content, nameEnd.Value, normalizedSig, pos, afterLen);

            var normalizedSigHash = SHA256.HashData(normalizedSig);

            byte[]? bodyHash = null;
            if (bodyStart != null && bodyEnd != null && bodyEnd <= content.Length && bodyStart < bodyEnd)
            {
                var bodyLen = bodyEnd.Value - bodyStart.Value;
                bodyHash = SHA256.HashData(content.AsSpan(bodyStart.Value, bodyLen));
            }

            if (!declarationsBySymbol.TryGetValue(symbolId, out var list))
            {
                list = [];
                declarationsBySymbol[symbolId] = list;
            }

            list.Add(new DeclarationFingerprint(documentPath, normalizedSigHash, bodyHash));
        }

        var results = new List<SymbolTransitionCandidate>();
        foreach (var symbolId in symbolIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!symbolMeta.TryGetValue(symbolId, out var meta))
                continue;
            if (!declarationsBySymbol.TryGetValue(symbolId, out var decls) || decls.Count == 0)
                continue;

            decls.Sort((a, b) => string.Compare(a.DocumentPath, b.DocumentPath, StringComparison.Ordinal));
            results.Add(new SymbolTransitionCandidate(
                symbolId, meta.Kind, meta.AssemblyIdentity, meta.Fqn, decls));
        }

        return results;
    }

    internal DeclarationOutlinePage? GetDeclarationsOutline(string relativePath, string snapshotId, bool includeGenerated, int limit, OutlineCursor? cursor)
    {
        if (string.IsNullOrEmpty(relativePath) || string.IsNullOrEmpty(snapshotId) || limit <= 0)
            return null;

        var fingerprint = OutlineCursor.ComputeFingerprint(relativePath, includeGenerated);
        if (cursor != null)
        {
            cursor.Validate(snapshotId, fingerprint);
        }

        // Resolve document version and line_starts for this snapshot/document.
        string? docVersionId;
        int[]? lineStarts;
        using (var docCmd = _connection.CreateCommand())
        {
            docCmd.CommandText = """
                SELECT dv.document_version_id, dv.line_starts
                FROM snapshot_documents sd
                JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
                JOIN documents doc ON doc.document_id = dv.document_id
                WHERE sd.snapshot_id = @snapshotId AND doc.relative_path = @relativePath
                LIMIT 1;
                """;
            docCmd.Parameters.AddWithValue("@snapshotId", snapshotId);
            docCmd.Parameters.AddWithValue("@relativePath", relativePath);
            using var reader = docCmd.ExecuteReader();
            if (!reader.Read())
                return null;
            docVersionId = reader.GetString(0);
            lineStarts = SourceLineMap.ParseLineStarts(reader.IsDBNull(1) ? null : reader.GetString(1), docVersionId);
        }

        var owners = ProjectFacts.Load(_connection, snapshotId).GetDocumentOwners(relativePath);
        // Pick one representative for each declaration before counting or applying the cursor.
        var whereCursor = cursor != null
            ? "WHERE (full_start, symbol_id, full_end) > (@lastFullStart, @lastSymbolId, @lastFullEnd)"
            : string.Empty;
        var hasConsumedCount = cursor is not null && cursor.Consumed is null;
        var whereConsumed = hasConsumedCount
            ? "WHERE (full_start, symbol_id, full_end) <= (@lastFullStart, @lastSymbolId, @lastFullEnd)"
            : string.Empty;
        var consumedCte = hasConsumedCount
            ? $"consumed AS (SELECT COUNT(*) AS consumed_count FROM winners {whereConsumed}),"
            : string.Empty;
        var consumedSelect = hasConsumedCount ? "c.consumed_count" : "0";
        var consumedJoin = hasConsumedCount ? "CROSS JOIN consumed c" : string.Empty;
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"""
            WITH winners AS MATERIALIZED (
                SELECT symbol_id, kind, fqn, full_start, full_end, signature_start, name_start, is_partial, is_generated
                FROM (
                    SELECT d.symbol_id, s.kind, ss.fqn, d.full_start, d.full_end, d.signature_start, d.name_start,
                           COALESCE(d.is_partial, 0) AS is_partial, COALESCE(d.is_generated, 0) AS is_generated,
                           ROW_NUMBER() OVER (
                               PARTITION BY d.full_start, d.full_end, s.doc_comment_id
                               ORDER BY (
                                   s.assembly_identity COLLATE {AssemblySimpleNameCollation}
                                   IN (SELECT value FROM json_each(@owners))
                               ) DESC, d.symbol_id
                           ) AS copy_rank
                    FROM declarations d
                    {SnapshotDeclarationLink.Join("d", "sdecl")}
                    JOIN symbols s ON s.symbol_id = d.symbol_id
                    JOIN snapshot_symbols ss ON ss.symbol_id = s.symbol_id AND ss.snapshot_id = sdecl.snapshot_id
                    WHERE d.document_version_id = @docVersionId
                      AND d.full_start IS NOT NULL AND d.full_end IS NOT NULL
                      AND {SymbolMetadata.NotImplicitlyDeclaredSql("ss")}
                      {(includeGenerated ? string.Empty : "AND COALESCE(d.is_generated, 0) = 0")}
                )
                WHERE copy_rank = 1
            ),
            total AS (
                SELECT COUNT(*) AS total_count FROM winners
            ),
            {consumedCte}
            bounded AS (
                SELECT symbol_id, kind, fqn, full_start, full_end, signature_start, name_start, is_partial, is_generated
                FROM winners
                {whereCursor}
                ORDER BY full_start, symbol_id, full_end
                LIMIT @limitPlusOne
            )
            SELECT t.total_count, {consumedSelect}, b.symbol_id, b.kind, b.fqn, b.full_start, b.full_end,
                   b.signature_start, b.name_start, b.is_partial, b.is_generated
            FROM total t
            {consumedJoin}
            LEFT JOIN bounded b ON 1 = 1
            ORDER BY b.full_start, b.symbol_id, b.full_end;
            """;
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        cmd.Parameters.AddWithValue("@docVersionId", docVersionId);
        SqlIdList.Bind(cmd, "@owners", owners);
        cmd.Parameters.AddWithValue("@limitPlusOne", limit + 1);
        if (cursor != null)
        {
            cmd.Parameters.AddWithValue("@lastFullStart", cursor.LastFullStart);
            cmd.Parameters.AddWithValue("@lastSymbolId", cursor.LastSymbolId);
            cmd.Parameters.AddWithValue("@lastFullEnd", cursor.LastFullEnd);
        }

        var rows = new List<DeclarationOutlineEntry>();
        var lastFullEnd = 0;
        var totalCount = 0;
        var consumedCount = 0;
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                totalCount = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                consumedCount = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                if (reader.IsDBNull(2))
                    continue;
                var symbolId = reader.GetString(2);
                var kind = reader.GetString(3);
                var fqn = reader.IsDBNull(4) ? null : reader.GetString(4);
                var fullStart = reader.GetInt32(5);
                var fullEnd = reader.GetInt32(6);
                if (rows.Count < limit)
                    lastFullEnd = fullEnd;
                var sigStart = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7);
                var nameStart = reader.IsDBNull(8) ? (int?)null : reader.GetInt32(8);
                var isPartial = reader.GetInt32(9) == 1;
                var isGenerated = reader.GetInt32(10) == 1;

                int startLine, endLine;
                int? sigStartLine = null, nameStartLine = null;
                if (lineStarts is { Length: > 0 } && fullStart >= 0 && fullEnd >= fullStart)
                {
                    var sIdx = SourceLineMap.FindLineIndex(lineStarts, fullStart);
                    var eIdx = SourceLineMap.FindEndLineIndex(lineStarts, fullStart, fullEnd);
                    startLine = LineNumbers.ToOneBased(sIdx);
                    endLine = LineNumbers.ToOneBased(eIdx);
                    if (sigStart.HasValue)
                        sigStartLine = LineNumbers.ToOneBased(SourceLineMap.FindLineIndex(lineStarts, sigStart.Value));
                    if (nameStart.HasValue)
                        nameStartLine = LineNumbers.ToOneBased(SourceLineMap.FindLineIndex(lineStarts, nameStart.Value));
                }
                else
                {
                    // Degraded: no line_starts, cannot map — emit 0 and let caller know via is_generated etc.
                    // This path should not happen on a normal index (line_starts populated for all docs).
                    startLine = 0;
                    endLine = 0;
                }

                rows.Add(new DeclarationOutlineEntry(symbolId, kind, fqn, startLine, endLine, sigStartLine, nameStartLine, isPartial, isGenerated, fullStart, fullEnd));
            }
        }

        var consumedBefore = cursor is null ? 0 : cursor.Consumed ?? consumedCount;
        string? nextCursor = null;
        if (rows.Count > limit)
        {
            // Last row is the lookahead; drop it and encode the cursor from the last returned row.
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = (new OutlineCursor(snapshotId, fingerprint, last.FullStart, last.SymbolId, lastFullEnd) { Consumed = consumedBefore + rows.Count }).Encode();
        }

        return new DeclarationOutlinePage(rows, nextCursor, totalCount, consumedBefore);
    }

    private static string? DeriveParentTypeDocCommentId(string docCommentId)
    {
        return SymbolId.DeriveContainingTypeDocCommentId(docCommentId);
    }

}