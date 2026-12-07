using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

/// <summary>
///     Pins the plan of <see cref="Lurp.Storage.DeclarationReadStore.GeneratedOnlySourceSql" />,
///     with and without planner statistics: the id list drives the query, and the snapshot
///     declaration links are probed by declaration, never read for the whole snapshot.
/// </summary>
public sealed class GeneratedOnlySourceQueryPlanTests : IntegrationTestBase
{
    [Fact]
    public async Task Plan_WithAndWithoutStatistics_DrivesFromTheSymbolIds()
    {
        CreateProject("QueryPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("QueryPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolIds = new[]
        {
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe"),
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe.A")
        };

        AssertPlansWithAndWithoutStatistics(connection => AssertPlan(connection, snapshotId, symbolIds));
    }

    private static void AssertPlan(SqliteConnection connection, string snapshotId, string[] symbolIds)
    {
        var plan = QueryPlanFixture.Explain(connection, Lurp.Storage.DeclarationReadStore.GeneratedOnlySourceSql(),
            new Dictionary<string, object>
            {
                ["@snapshotId"] = snapshotId,
                ["@symbolIds"] = JsonSerializer.Serialize(symbolIds)
            });

        Assert.StartsWith("SCAN j ", plan[0], StringComparison.Ordinal);
        Assert.Contains(plan, static detail => detail.StartsWith("SEARCH d ", StringComparison.Ordinal) && detail.Contains("symbol_id=?", StringComparison.Ordinal));
        Assert.Contains(plan, static detail => detail.StartsWith("SEARCH sdecl ", StringComparison.Ordinal) && detail.Contains("declaration_id=?", StringComparison.Ordinal));
    }
}
