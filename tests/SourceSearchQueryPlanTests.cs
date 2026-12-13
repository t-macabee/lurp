using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

/// <summary>
///     Pins the plan of the generated-document filter that source search and grep append (B38).
///     The filter must use the covering index idx_document_versions_generated with and
///     without planner statistics, so the plan does not depend on the statistics. The SQL texts
///     are the stores' own <see cref="Lurp.Storage.SearchSourceStore.FtsMatchSql" />,
///     <see cref="Lurp.Storage.SearchSourceStore.FtsHighlightSql" />,
///     <see cref="Lurp.Storage.SearchSourceStore.FallbackSql" />,
///     <see cref="Lurp.Storage.TextSearchStore.CandidateKeysSql" /> and
///     <see cref="Lurp.Storage.TextSearchStore.CountMatchesSql" />, so a change to a store query
///     fails this test instead of pinning the old text.
/// </summary>
public sealed class SourceSearchQueryPlanTests : IntegrationTestBase
{
    // The matches CTE body of SearchSourceStore.SearchSource.
    private static readonly string FtsMatchQuerySql = Lurp.Storage.SearchSourceStore.FtsMatchSql(includeGenerated: false);

    // The full ranked highlight statement of SearchSourceStore.SearchSource.
    private static readonly string FtsHighlightQuerySql = Lurp.Storage.SearchSourceStore.FtsHighlightSql(includeGenerated: false);

    // The fallback key query of SearchSourceStore.SearchSource.
    private static readonly string FallbackQuerySql = Lurp.Storage.SearchSourceStore.FallbackSql(includeGenerated: false);

    // The candidate-key and count queries of TextSearchStore.SearchTextPage, case-sensitive.
    private static readonly string GrepCandidateKeysQuerySql = Lurp.Storage.TextSearchStore.CandidateKeysSql(includeGenerated: false, ignoreCase: false, hasCursor: false);
    private static readonly string GrepCandidateKeysCursorQuerySql = Lurp.Storage.TextSearchStore.CandidateKeysSql(includeGenerated: false, ignoreCase: false, hasCursor: true);
    private static readonly string GrepCountQuerySql = Lurp.Storage.TextSearchStore.CountMatchesSql(includeGenerated: false, ignoreCase: false);

    [Fact]
    public async Task Plans_WithAndWithoutStatistics_UseCoveringGeneratedFilterIndex()
    {
        CreateProject("SearchPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("SearchPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        AssertPlansWithAndWithoutStatistics(connection => AssertGeneratedFilterPlans(connection, snapshotId));
    }

    [Fact]
    public void FtsHighlightSql_OneHighlightOutsideWindowWithLimitedWinners()
    {
        var sql = Lurp.Storage.SearchSourceStore.FtsHighlightSql(includeGenerated: false);
        Assert.Equal(1, sql.Split("highlight(", StringSplitOptions.None).Length - 1);
        Assert.Contains("LIMIT @limit", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY winners.rank, winners.rowid", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY source_fts.rank, source_fts.rowid", sql, StringComparison.Ordinal);
    }

    private static void AssertGeneratedFilterPlans(SqliteConnection connection, string snapshotId)
    {
        Lurp.Storage.TextCaseMatching.Register(connection);
        _ = new Lurp.Storage.TextSearchStore(connection);
        const string covering = "COVERING INDEX idx_document_versions_generated (document_version_id=? AND is_generated=?)";

        var ftsPlan = QueryPlanFixture.Explain(connection, FtsMatchQuerySql, new Dictionary<string, object>
        {
            ["@query"] = "content : \"Probe\"",
            ["@snapshotId"] = snapshotId
        });
        Assert.Contains(ftsPlan, detail => detail.Contains(covering, StringComparison.Ordinal));

        var ftsHighlightPlan = QueryPlanFixture.Explain(connection, FtsHighlightQuerySql, new Dictionary<string, object>
        {
            ["@query"] = "content : \"Probe\"",
            ["@snapshotId"] = snapshotId,
            ["@limit"] = 20L
        });
        Assert.Contains(ftsHighlightPlan, detail => detail.Contains(covering, StringComparison.Ordinal));

        var fallbackPlan = QueryPlanFixture.Explain(connection, FallbackQuerySql, new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@excludedPaths"] = "[]",
            ["@minContentBytes"] = 5L
        });
        Assert.Contains(fallbackPlan, detail => detail.Contains(covering, StringComparison.Ordinal));

        var grepPlan = QueryPlanFixture.Explain(connection, GrepCandidateKeysQuerySql, new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@query"] = "Probe"
        });
        Assert.Contains(grepPlan, detail => detail.Contains(covering, StringComparison.Ordinal));

        var grepCursorPlan = QueryPlanFixture.Explain(connection, GrepCandidateKeysCursorQuerySql, new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@query"] = "Probe",
            ["@cursorPath"] = "src"
        });
        Assert.Contains(grepCursorPlan, detail => detail.Contains(covering, StringComparison.Ordinal));

        var grepCountPlan = QueryPlanFixture.Explain(connection, GrepCountQuerySql, new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@query"] = "Probe",
            ["@ignoreCase"] = 0L
        });
        Assert.Contains(grepCountPlan, detail => detail.Contains(covering, StringComparison.Ordinal));
    }
}
