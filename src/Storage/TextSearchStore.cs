// Purpose: literal/exact-text search over source content.
// Owns: byte-exact substring search with line/column reporting and keyset pagination.
// Must not contain: Roslyn dependency.

using System.Text;
using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal sealed class TextSearchStore
{
    private readonly SqliteConnection _connection;

    public TextSearchStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _connection.CreateFunction<byte[]?, byte[]?, long, long>(
            "lurp_count_occurrences", CountOccurrences, isDeterministic: true);
        _connection.CreateCollation("lurp_ordinal", string.CompareOrdinal);
    }

    private const string ContentSql = """
        SELECT dv.content, dv.line_starts
        FROM document_versions dv
        WHERE dv.document_version_id = @versionId;
        """;

    private static string GeneratedFilter(bool includeGenerated) => includeGenerated
        ? ""
        : GeneratedDocumentFilter.ExcludeGeneratedDocuments("dv.document_version_id");

    private static string ContainsPredicate(bool ignoreCase) => ignoreCase
        ? $" AND {TextCaseMatching.SqlFunctionName}(CAST(dv.content AS TEXT), @query)"
        : " AND instr(CAST(dv.content AS TEXT), @query) > 0";

    /// <summary>
    ///     The candidate-key query of <see cref="SearchTextPage" />: narrow path and
    ///     version keys in ordinal path order, without content. Case-sensitive uses
    ///     instr; case-insensitive uses the registered OrdinalIgnoreCase SQLite
    ///     function (D184.4). One owner: the plan tests pin this text.
    /// </summary>
    internal static string CandidateKeysSql(bool includeGenerated, bool ignoreCase, bool hasCursor)
    {
        var cursor = hasCursor
            ? " AND d.relative_path COLLATE lurp_ordinal >= @cursorPath"
            : "";
        return $"""
            SELECT d.relative_path, dv.document_version_id
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents d ON d.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId AND dv.content IS NOT NULL{GeneratedFilter(includeGenerated)}{ContainsPredicate(ignoreCase)}{cursor}
            ORDER BY d.relative_path COLLATE lurp_ordinal, dv.document_version_id COLLATE lurp_ordinal;
            """;
    }

    internal static string CountMatchesSql(bool includeGenerated, bool ignoreCase) => $"""
        SELECT COALESCE(SUM(lurp_count_occurrences(CAST(dv.content AS BLOB), CAST(@query AS BLOB), @ignoreCase)), 0)
        FROM snapshot_documents sd
        JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
        JOIN documents d ON d.document_id = dv.document_id
        WHERE sd.snapshot_id = @snapshotId AND dv.content IS NOT NULL{GeneratedFilter(includeGenerated)}{ContainsPredicate(ignoreCase)};
        """;

    public TextSearchPage SearchTextPage(string query, string snapshotId, int limit, bool includeGenerated, bool ignoreCase, TextSearchCursor? cursor)
    {
        if (string.IsNullOrEmpty(query) || limit <= 0)
            return new TextSearchPage([], null, 0);

        var fingerprint = TextSearchCursor.ComputeFingerprint(query, includeGenerated, ignoreCase);
        cursor?.Validate(snapshotId, fingerprint);

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var totalCount = CountMatches(snapshotId, query, includeGenerated, ignoreCase);
        var consumedBefore = cursor is null
            ? 0
            : cursor.Consumed ?? CountMatchesBeforeCursor(snapshotId, query, includeGenerated, ignoreCase, cursor, comparison);
        var keys = ReadCandidateKeys(snapshotId, query, includeGenerated, ignoreCase, cursor);

        var results = new List<TextSearchResult>();
        var hasMore = false;
        foreach (var (path, documentVersionId) in keys)
        {
            var (bytes, lineStartsJson) = ReadContent(documentVersionId);
            if (bytes is null)
                continue;

            var content = Encoding.UTF8.GetString(bytes);
            var onCursorFile = cursor != null && string.Equals(path, cursor.LastDocumentPath, StringComparison.Ordinal);
            int[]? lineStarts = null;
            var bytePos = 0;
            var charPos = 0;
            var accounted = false;
            var enumerator = new OccurrenceEnumerator(content.AsSpan(), query.AsSpan(), comparison);
            while (enumerator.MoveNext())
            {
                var offset = enumerator.Current;
                if (onCursorFile && offset <= cursor!.LastOffset)
                    continue;

                if (results.Count >= limit)
                {
                    hasMore = true;
                    break;
                }

                if (lineStarts is null)
                {
                    lineStarts = SourceLineMap.ParseLineStarts(lineStartsJson, documentVersionId)
                        ?? throw new InvalidOperationException($"Missing line_starts for document version '{documentVersionId}'.");
                }

                if (!accounted)
                {
                    bytePos = Encoding.UTF8.GetByteCount(content.AsSpan(0, offset));
                    accounted = true;
                }
                else
                {
                    bytePos += Encoding.UTF8.GetByteCount(content.AsSpan(charPos, offset - charPos));
                }
                var startByteOffset = bytePos;
                charPos = offset;

                var endOffset = offset + query.Length;
                bytePos += Encoding.UTF8.GetByteCount(content.AsSpan(charPos, endOffset - charPos));
                charPos = endOffset;
                var endByteOffset = bytePos;

                var startLineIndex = SourceLineMap.FindLineIndex(lineStarts, startByteOffset);
                var startLine = LineNumbers.ToOneBased(startLineIndex);
                var startColumn = SourceLineMap.Utf8Column(bytes, lineStarts[startLineIndex], startByteOffset);

                var endLineIndex = SourceLineMap.FindLineIndex(lineStarts, endByteOffset);
                var endLine = LineNumbers.ToOneBased(endLineIndex);
                var endColumn = SourceLineMap.Utf8Column(bytes, lineStarts[endLineIndex], endByteOffset);

                var lineText = SourceLineMap.ExtractLineText(bytes, lineStarts, startLineIndex, documentVersionId);
                results.Add(new TextSearchResult(path, startLine, startColumn, endLine, endColumn, lineText, offset));
            }
            if (hasMore)
                break;
        }

        string? nextCursor = null;
        if (hasMore)
        {
            var last = results[^1];
            nextCursor = (new TextSearchCursor(snapshotId, fingerprint, last.DocumentPath, last.StartOffset) { Consumed = consumedBefore + results.Count }).Encode();
        }

        return new TextSearchPage(results, nextCursor, totalCount, consumedBefore);
    }

    private int CountMatchesBeforeCursor(string snapshotId, string query, bool includeGenerated, bool ignoreCase,
        TextSearchCursor cursor, StringComparison comparison)
    {
        var count = 0;
        foreach (var (path, documentVersionId) in ReadCandidateKeys(snapshotId, query, includeGenerated, ignoreCase, null))
        {
            var pathComparison = string.CompareOrdinal(path, cursor.LastDocumentPath);
            if (pathComparison > 0)
                break;
            var (bytes, _) = ReadContent(documentVersionId);
            if (bytes is null)
                continue;
            var content = Encoding.UTF8.GetString(bytes);
            var enumerator = new OccurrenceEnumerator(content.AsSpan(), query.AsSpan(), comparison);
            while (enumerator.MoveNext())
            {
                if (pathComparison == 0 && enumerator.Current > cursor.LastOffset)
                    return count;
                count++;
            }
        }
        return count;
    }

    private int CountMatches(string snapshotId, string query, bool includeGenerated, bool ignoreCase)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = CountMatchesSql(includeGenerated, ignoreCase);
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        cmd.Parameters.AddWithValue("@query", query);
        cmd.Parameters.AddWithValue("@ignoreCase", ignoreCase ? 1L : 0L);
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private IEnumerable<(string Path, string DocumentVersionId)> ReadCandidateKeys(
        string snapshotId, string query, bool includeGenerated, bool ignoreCase, TextSearchCursor? cursor)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = CandidateKeysSql(includeGenerated, ignoreCase, cursor != null);
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        cmd.Parameters.AddWithValue("@query", query);
        if (cursor != null)
            cmd.Parameters.AddWithValue("@cursorPath", cursor.LastDocumentPath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1));
    }

    private (byte[]? Bytes, string? LineStartsJson) ReadContent(string documentVersionId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = ContentSql;
        cmd.Parameters.AddWithValue("@versionId", documentVersionId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return (null, null);
        var bytes = reader.IsDBNull(0) ? null : (byte[])reader[0];
        var lineStartsJson = reader.IsDBNull(1) ? null : reader.GetString(1);
        return (bytes, lineStartsJson);
    }

    private static long CountOccurrences(byte[]? contentBytes, byte[]? queryBytes, long ignoreCase)
    {
        if (contentBytes is null || queryBytes is null || queryBytes.Length == 0)
            return 0;

        var content = Encoding.UTF8.GetString(contentBytes);
        var query = Encoding.UTF8.GetString(queryBytes);
        if (query.Length == 0)
            return 0;

        var comparison = ignoreCase != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long count = 0;
        var enumerator = new OccurrenceEnumerator(content.AsSpan(), query.AsSpan(), comparison);
        while (enumerator.MoveNext())
            count++;
        return count;
    }

    private ref struct OccurrenceEnumerator
    {
        private readonly ReadOnlySpan<char> _content;
        private readonly ReadOnlySpan<char> _query;
        private readonly StringComparison _comparison;
        private int _index;

        public OccurrenceEnumerator(ReadOnlySpan<char> content, ReadOnlySpan<char> query, StringComparison comparison)
        {
            _content = content;
            _query = query;
            _comparison = comparison;
            _index = 0;
            Current = -1;
        }

        public int Current { get; private set; }

        public bool MoveNext()
        {
            if (_query.Length == 0 || _index > _content.Length - _query.Length)
                return false;

            var found = _content.Slice(_index).IndexOf(_query, _comparison);
            if (found < 0)
                return false;

            Current = _index + found;
            _index = Current + _query.Length;
            return true;
        }
    }
}
