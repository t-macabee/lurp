using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

/// <summary>
///     Pins the plans of the symbol-search phases: a tier 1-2 read and a non-identifier read
///     must reach <c>symbol_fts</c> only through its MATCH index or a rowid lookup, never a
///     full virtual-table scan, and a tier 3-4 read must be driven from the indexed
///     <c>snapshot_symbols</c> rows of the requested snapshot. The SQL texts are the store's own
///     <see cref="SearchSymbolStore.Tier12Sql" />, <see cref="SearchSymbolStore.NonIdentifierSql" />
///     and <see cref="SearchSymbolStore.Tier34Sql" />, so a change to a store query fails this
///     test instead of pinning the old text.
/// </summary>
public sealed class SymbolSearchQueryPlanTests : IntegrationTestBase
{
    [Fact]
    public async Task Tier12AndNonIdentifierSearches_AvoidAFullSymbolFtsScan()
    {
        CreateProject("SymbolPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("SymbolPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var connection = OpenDbConnection();
        _ = new SearchSymbolStore(connection);
        TextCaseMatching.Register(connection);
        SeedOtherSnapshotRows(connection);

        var parameters = new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@term"] = "Probe",
            ["@nameQuery"] = "name_tokens : (\"Probe\" OR \"Probe\"*)",
            ["@containerQuery"] = "container_tokens : \"Probe\"* OR fqn : \"Probe\"",
            ["@exactQuery"] = "simple_name : \"Probe\"",
            ["@limitPlusOne"] = 21L,
            ["@kind"] = "Type",
            ["@tier"] = 3L,
            ["@isTest"] = 0L,
            ["@kindRank"] = 0L,
            ["@lastRank"] = 0L,
            ["@lastFqn"] = "global::SymbolPlanProbe.Probe.F1",
            ["@lastSymbolId"] = "probe-symbol",
            ["@testAssemblies"] = "[]"
        };

        var tier12 = QueryPlanFixture.Explain(connection,
            SearchSymbolStore.Tier12Sql(includeGenerated: false, hasKind: false, hasCursor: false),
            parameters);
        AssertNoFullFtsScan(tier12);
        Assert.Contains(tier12, detail => detail.Contains("VIRTUAL TABLE INDEX 0:M", StringComparison.Ordinal));

        var nonIdentifier = QueryPlanFixture.Explain(connection,
            SearchSymbolStore.NonIdentifierSql(includeGenerated: false, hasKind: false, hasCursor: false),
            parameters);
        AssertNoFullFtsScan(nonIdentifier);
        Assert.Contains(nonIdentifier, detail => detail.Contains("VIRTUAL TABLE INDEX 0:M", StringComparison.Ordinal));

        var tier34 = QueryPlanFixture.Explain(connection,
            SearchSymbolStore.Tier34Sql(includeGenerated: false, hasKind: false, hasCursor: false),
            parameters);
        AssertNoFullFtsScan(tier34);
        Assert.True(
            tier34.Any(detail => detail.Contains("SEARCH ss USING INDEX", StringComparison.Ordinal)),
            string.Join("\n", tier34));
        Assert.DoesNotContain(tier34, detail => detail.Contains("SCAN f USING VIRTUAL TABLE", StringComparison.Ordinal));

        var tier34Cursor = QueryPlanFixture.Explain(connection,
            SearchSymbolStore.Tier34Sql(includeGenerated: false, hasKind: true, hasCursor: true),
            parameters);
        AssertNoFullFtsScan(tier34Cursor);
        Assert.True(
            tier34Cursor.Any(detail => detail.Contains("SEARCH ss USING INDEX", StringComparison.Ordinal)),
            string.Join("\n", tier34Cursor));
        Assert.DoesNotContain(tier34Cursor, detail => detail.Contains("SCAN f USING VIRTUAL TABLE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExternalTypeSearch_ReadsGraphNodesByPrimaryKey()
    {
        CreateProject("SymbolPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("SymbolPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var connection = OpenDbConnection();
        var plan = QueryPlanFixture.Explain(connection, SearchSymbolStore.ExternalTypeSql,
            new Dictionary<string, object> { ["@snapshotId"] = snapshotId });

        Assert.Contains(plan, detail => detail.Contains("SEARCH n USING", StringComparison.Ordinal) &&
            detail.Contains("sqlite_autoindex_snapshot_graph_nodes_1 (snapshot_id=? AND node_id>? AND node_id<?)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, detail => detail.StartsWith("SCAN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tier34_Search_DoesNotEvaluateSubstringsForSpareHeadOrOtherSnapshots()
    {
        CreateProject("SymbolPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("SymbolPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var connection = OpenDbConnection();
        var store = new SearchSymbolStore(connection);
        var evaluated = new List<string?>();
        connection.CreateFunction<string?, string?, bool>(
            TextCaseMatching.SqlFunctionName,
            (text, query) =>
            {
                evaluated.Add(text);
                return TextCaseMatching.ContainsIgnoreCase(text, query);
            },
            isDeterministic: true);

        InsertOtherSnapshotSymbol(connection);

        var spareHead = store.SearchSymbolsPage("F1", snapshotId, 5, includeGenerated: false, kind: null, cursor: null);
        Assert.Equal(5, spareHead.Items.Count);
        Assert.NotNull(spareHead.NextCursor);
        Assert.Empty(evaluated);

        evaluated.Clear();
        var tail = store.SearchSymbolsPage("19", snapshotId, 5, includeGenerated: false, kind: null, cursor: null);
        Assert.NotEmpty(evaluated);
        Assert.DoesNotContain(evaluated, text => text is not null && text.Contains("ZzF19OtherOnlyTail", StringComparison.Ordinal));
        Assert.DoesNotContain(tail.Items, item => item.FullyQualifiedName.Contains("Other", StringComparison.Ordinal));
        Assert.Equal(
            [
                "global::SymbolPlanProbe.Probe.F119",
                "global::SymbolPlanProbe.Probe.F19",
                "global::SymbolPlanProbe.Probe.F190",
                "global::SymbolPlanProbe.Probe.F191",
                "global::SymbolPlanProbe.Probe.F192"
            ],
            tail.Items.Select(item => item.FullyQualifiedName).ToArray());
    }

    private static void InsertOtherSnapshotSymbol(SqliteConnection connection)
    {
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys=OFF;";
            pragma.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
            VALUES ('other:f19tail', 'T:Other.ZzF19OtherOnlyTail', 'OtherSnap, Version=1.0.0.0', 'Type');
            INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, metadata_json)
            VALUES ('other-snap', 'other:f19tail', 'global::Other.ZzF19OtherOnlyTail', NULL);
            INSERT INTO symbol_fts (simple_name, name_tokens, container_tokens, fqn, doc_comment_id, kind,
                                    kind_rank, is_test, symbol_id, snapshot_id)
            VALUES ('ZzF19OtherOnlyTail', 'Zz F19 Other Only Tail', 'Other',
                    'global::Other.ZzF19OtherOnlyTail', 'T:Other.ZzF19OtherOnlyTail', 'Type',
                    0, 0, 'other:f19tail', 'other-snap');
            """;
        command.ExecuteNonQuery();
    }

    private static void SeedOtherSnapshotRows(SqliteConnection connection)
    {
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys=OFF;";
            pragma.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 2000)
            INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
            SELECT 'other:' || n, 'T:Other.S' || n, 'OtherSnap, Version=1.0.0.0', 'Type' FROM seq;
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 2000)
            INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, metadata_json)
            SELECT 'other-snap', 'other:' || n, 'global::Other.S' || n, NULL FROM seq;
            ANALYZE snapshot_symbols;
            """;
        command.ExecuteNonQuery();
    }

    private static void AssertNoFullFtsScan(List<string> plan) =>
        Assert.DoesNotContain(plan,
            detail => detail.TrimEnd().EndsWith("VIRTUAL TABLE INDEX 0:", StringComparison.Ordinal));
}
