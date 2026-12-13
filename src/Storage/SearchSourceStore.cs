// Purpose: source half of the search store.
// Owns: FTS5 source-text search and snippet windowing.
// Must not contain: the other halves, or any Roslyn dependency.

using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal sealed class SearchSourceStore
{
    private readonly SqliteConnection _connection;

    public SearchSourceStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <summary>
    ///     The <c>matches</c> CTE body of <see cref="SearchSource" />, with or without the
    ///     generated-document filter. One owner: the plan tests pin this text.
    /// </summary>
    internal static string FtsMatchSql(bool includeGenerated)
    {
        var filter = includeGenerated
            ? ""
            : GeneratedDocumentFilter.ExcludeGeneratedDocuments("source_fts.document_version_id");
        return $"""
                SELECT source_fts.rowid,
                       source_fts.rank,
                       ROW_NUMBER() OVER (
                           PARTITION BY source_fts.document_path
                           ORDER BY source_fts.rank, source_fts.rowid
                       ) AS path_rank
                FROM source_fts
                WHERE source_fts MATCH @query
                  AND source_fts.snapshot_id = @snapshotId{filter}
            """;
    }

    internal static string FtsHighlightSql(bool includeGenerated)
    {
        return "WITH matches AS (\n" + FtsMatchSql(includeGenerated) + """
            )
            SELECT source_fts.document_path,
                   highlight(source_fts, 1, char(2), char(3)),
                   source_fts.content
            FROM source_fts
            JOIN (
                SELECT rowid, rank
                FROM matches
                WHERE path_rank = 1
                ORDER BY rank, rowid
                LIMIT @limit
            ) winners ON winners.rowid = source_fts.rowid
            WHERE source_fts MATCH @query
            ORDER BY winners.rank, winners.rowid;
            """;
    }

    /// <summary>
    ///     The fragment fallback query of <see cref="SearchSource" />. One owner: the plan tests
    ///     pin this text.
    /// </summary>
    internal static string FallbackSql(bool includeGenerated)
    {
        var filter = includeGenerated
            ? ""
            : GeneratedDocumentFilter.ExcludeGeneratedDocuments("dv.document_version_id");
        return $"""
            SELECT d.relative_path, dv.document_version_id
            FROM document_versions dv
            JOIN documents d ON d.document_id = dv.document_id
            JOIN snapshot_documents sd ON sd.document_version_id = dv.document_version_id
            WHERE sd.snapshot_id = @snapshotId
              AND dv.content IS NOT NULL
              AND length(CAST(dv.content AS BLOB)) >= @minContentBytes
              AND d.relative_path NOT IN (SELECT value FROM json_each(@excludedPaths)){filter}
            ORDER BY d.relative_path, dv.document_version_id
            """;
    }

    private const string FallbackContentSql = """
        SELECT CAST(dv.content AS TEXT)
        FROM document_versions dv
        WHERE dv.document_version_id = @versionId;
        """;

    /// <summary>Searches the snapshot's source text; see <see cref="SqliteIndexStore.SearchSource" />.</summary>
    public List<SourceSearchResult> SearchSource(string query, string snapshotId, int limit = 20, bool includeGenerated = false, int snippetTokens = 64)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
            return [];

        snippetTokens = Math.Max(1, snippetTokens);
        var contentFtsQuery = SearchUtils.ToColumnFtsPhrase("content", query);

        var results = new List<SourceSearchResult>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = FtsHighlightSql(includeGenerated);
            command.Parameters.AddWithValue("@query", contentFtsQuery);
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            command.Parameters.AddWithValue("@limit", limit);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var docPath = reader.GetString(0);
                var highlighted = reader.GetString(1);
                var content = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var snippet = SnippetWindowBuilder.BuildFromHighlighted(content, highlighted, snippetTokens);
                results.Add(new SourceSearchResult(docPath, snippet));
            }
        }

        if (results.Count < limit && SearchUtils.IsPlainIdentifierQuery(query))
        {
            var keys = ReadFallbackKeys(snapshotId, includeGenerated, results.Select(static r => r.DocumentPath), query.Length);
            var returnedPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (docPath, documentVersionId) in keys)
            {
                if (results.Count >= limit)
                    break;
                if (returnedPaths.Contains(docPath))
                    continue;

                var content = ReadFallbackContent(documentVersionId);
                if (content is null)
                    continue;

                var matchIndex = content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (matchIndex < 0)
                    continue;

                var snippet = SnippetWindowBuilder.BuildWindow(content, matchIndex, query.Length, snippetTokens);
                results.Add(new SourceSearchResult(docPath, snippet));
                returnedPaths.Add(docPath);
            }
        }

        return results;
    }

    private List<(string DocumentPath, string DocumentVersionId)> ReadFallbackKeys(
        string snapshotId, bool includeGenerated, IEnumerable<string> excludedPaths, int minContentBytes)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = FallbackSql(includeGenerated);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@minContentBytes", minContentBytes);
        SqlIdList.Bind(command, "@excludedPaths", excludedPaths);

        var keys = new List<(string DocumentPath, string DocumentVersionId)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            keys.Add((reader.GetString(0), reader.GetString(1)));
        return keys;
    }

    private string? ReadFallbackContent(string documentVersionId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = FallbackContentSql;
        command.Parameters.AddWithValue("@versionId", documentVersionId);
        using var reader = command.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) ? reader.GetString(0) : null;
    }
}