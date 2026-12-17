using System.Globalization;
using System.Text.RegularExpressions;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class OutlineEvaluationTests : IDisposable
{
    private const string SnapshotId = "s1";
    private const string RelativePath = "src/outline.cs";
    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var path in _paths)
            TestDatabase.Delete(path);
    }

    private string NewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lurp-outline-eval-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        return path;
    }

    private static void CreateSeededDatabase(string path, int version, int declarationCount)
    {
        Storage60PlanTests.CreateSeededDatabase(path, version);
        using var connection = TestDatabase.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO documents (document_id, relative_path) VALUES ('outline-doc', 'src/outline.cs');
            INSERT INTO document_versions
                (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
            VALUES ('outline-v', 'outline-doc', 'hash-outline', CAST('outline body' AS BLOB), 'utf-8', 12, '[0]', 0, 'source');
            INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES ('s1', 'outline-v');
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < @count)
            INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
            SELECT 'outline-sym-' || printf('%04d', x), 'T:C' || x, 'asm', 'Type' FROM n;
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < @count)
            INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
            SELECT 's1', 'outline-sym-' || printf('%04d', x), 'global::C' || x, 'global::C' || x, NULL FROM n;
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < @count)
            INSERT INTO declarations
                (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end, name_start, name_end, is_partial, is_generated)
            SELECT 'outline-sym-' || printf('%04d', x), 'outline-v', x * 2, x * 2 + 1, x * 2, x * 2 + 1, x * 2, x * 2 + 1, 0, 0 FROM n;
            INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
            SELECT 's1', declaration_id FROM declarations d
            JOIN symbols s ON s.symbol_id = d.symbol_id
            WHERE d.document_version_id = 'outline-v';
            """;
        command.Parameters.AddWithValue("@count", declarationCount);
        command.ExecuteNonQuery();
        SqliteConnection.ClearAllPools();
    }

    private static void ApplyProductStatistics(string path)
    {
        using var store = new SqliteIndexStore(path);
        store.Open();
        store.RefreshPlannerStatistics();
        store.Close();
    }

    private static List<string> CaptureOutlineStatements(
        SqliteIndexStore store, string relativePath, bool includeGenerated, int limit, OutlineCursor? cursor,
        out DeclarationOutlinePage page)
    {
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        page = store.GetDeclarationsOutline(relativePath, SnapshotId, includeGenerated, limit, cursor)!;
        Assert.NotNull(page);
        return [.. trace.Statements];
    }

    [Fact]
    public void RankingRunsOnce_WithSingleMaterializedProducer()
    {
        var path = NewPath();
        CreateSeededDatabase(path, 61, 4);
        using var store = new SqliteIndexStore(path);
        store.Open();
        var statements = CaptureOutlineStatements(store, RelativePath, false, 2, null, out var page);
        Assert.Equal(4, page.TotalCount);
        Assert.Equal(2, page.Items.Count);

        var ranking = statements.Where(sql => sql.Contains("ROW_NUMBER()", StringComparison.Ordinal)).ToList();
        var single = Assert.Single(ranking);
        Assert.True(Regex.Count(single, @"ROW_NUMBER\s*\(\s*\)\s*OVER", RegexOptions.IgnoreCase) == 1, single);
        Assert.True(Regex.Count(single, @"\bAS\s+MATERIALIZED\b", RegexOptions.IgnoreCase) == 1, single);
        var match = Regex.Match(single, @"\bWITH\s+([A-Za-z_][A-Za-z0-9_]*)\s+AS\s+MATERIALIZED\b", RegexOptions.IgnoreCase);
        Assert.True(match.Success, single);
        var cte = match.Groups[1].Value;
        Assert.Equal(2, Regex.Count(single, $@"\bFROM\s+{Regex.Escape(cte)}\b", RegexOptions.IgnoreCase));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1025)]
    public void StatementCount_IsOneDocumentOneOwnerLookupAndOneRanking(int declarationCount)
    {
        var path = NewPath();
        CreateSeededDatabase(path, 61, declarationCount);
        using var store = new SqliteIndexStore(path);
        store.Open();
        var statements = CaptureOutlineStatements(store, RelativePath, false, 25, null, out var page);
        Assert.Equal(declarationCount, page.TotalCount);
        Assert.Equal(Math.Min(declarationCount, 25), page.Items.Count);
        if (declarationCount > 25)
            Assert.NotNull(page.NextCursor);

        Assert.Equal(3, statements.Count);
        Assert.Equal(1, statements.Count(sql => sql.Contains("FROM snapshot_documents", StringComparison.Ordinal)));
        Assert.Equal(1, statements.Count(sql => sql.Contains("FROM projects WHERE snapshot_id", StringComparison.Ordinal)));
        Assert.Equal(1, statements.Count(sql => sql.Contains("ROW_NUMBER()", StringComparison.Ordinal)));
    }

    [Fact]
    public void ThreeStatisticsStates_OneWinnerMaterializationAndOneRankingProducer()
    {
        var freshNoStats = NewPath();
        CreateSeededDatabase(freshNoStats, 61, 64);
        var freshStats = NewPath();
        CreateSeededDatabase(freshStats, 61, 64);
        ApplyProductStatistics(freshStats);
        var upgraded = NewPath();
        CreateSeededDatabase(upgraded, 59, 64);
        ApplyProductStatistics(upgraded);
        new MigrationRunner(upgraded).RunMigrations();
        Assert.Equal(61, new MigrationRunner(upgraded).GetCurrentSchemaVersion());

        var states = new[]
        {
            ("noStats", freshNoStats),
            ("stats", freshStats),
            ("upgraded", upgraded)
        };
        foreach (var (state, path) in states)
        {
            using var store = new SqliteIndexStore(path);
            store.Open();
            var statements = CaptureOutlineStatements(store, RelativePath, false, 10, null, out var page);
            Assert.Equal(64, page.TotalCount);
            var ranking = Assert.Single(statements, sql => sql.Contains("ROW_NUMBER()", StringComparison.Ordinal));
            Assert.True(Regex.Count(ranking, @"ROW_NUMBER\s*\(\s*\)\s*OVER", RegexOptions.IgnoreCase) == 1, state + ": " + ranking);
            Assert.True(Regex.Count(ranking, @"\bAS\s+MATERIALIZED\b", RegexOptions.IgnoreCase) == 1, state + ": " + ranking);
            var match = Regex.Match(ranking, @"\bWITH\s+([A-Za-z_][A-Za-z0-9_]*)\s+AS\s+MATERIALIZED\b", RegexOptions.IgnoreCase);
            Assert.True(match.Success, state + ": " + ranking);
            var cte = match.Groups[1].Value;
            Assert.Equal(2, Regex.Count(ranking, $@"\bFROM\s+{Regex.Escape(cte)}\b", RegexOptions.IgnoreCase));

            var plan = QueryPlanFixture.Explain(WriteObserver.GetStoreConnection(store), ranking,
                new Dictionary<string, object>());
            Assert.Equal(1, plan.Count(detail => detail.Contains($"MATERIALIZE {cte}", StringComparison.Ordinal)));
            Assert.Contains(plan, detail => detail.StartsWith("SCAN ", StringComparison.Ordinal));
        }
    }
}
