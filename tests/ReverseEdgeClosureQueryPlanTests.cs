using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lurp.Tests;

/// <summary>
///     Pins the plans of the two batched reads of one reverse-closure wave. Both reads take a
///     <c>json_each</c> list of symbol IDs. Each must probe an index by that list and never scan
///     the snapshot's edges or declarations. The SQL texts are the stores' own, so a change to a
///     store query fails this test instead of pinning the old text.
/// </summary>
public sealed class ReverseEdgeClosureQueryPlanTests : IntegrationTestBase
{
    private static readonly Regex TableScan = new(@"^SCAN (edges|d|sdecl|dv|doc)\b", RegexOptions.CultureInvariant);

    [Fact]
    public async Task WaveReads_WithAndWithoutStatistics_ProbeBySymbolId()
    {
        CreateProject("QueryPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("QueryPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolIds = new[]
        {
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe.A"),
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe.B")
        };

        AssertPlansWithAndWithoutStatistics(connection => AssertWavePlans(connection, snapshotId, symbolIds));
    }

    private static void AssertWavePlans(SqliteConnection connection, string snapshotId, string[] symbolIds)
    {
        var parameters = new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@symbolIds"] = JsonSerializer.Serialize(symbolIds)
        };

        var edgePlan = QueryPlanFixture.Explain(connection, Lurp.Storage.EdgeOperationsStore.IncomingEdgeSourcesSql, parameters);
        Assert.Contains(edgePlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_target (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));
        Assert.DoesNotContain(edgePlan, TableScan.IsMatch);

        var declarationPlan = QueryPlanFixture.Explain(connection, Lurp.Storage.DeclarationReadStore.DeclarationDocumentPathsSql, parameters);
        // Driven by declarations, never by the snapshot's declaration links.
        Assert.NotEmpty(declarationPlan);
        Assert.Matches(@"^SEARCH d USING (COVERING )?INDEX idx_declarations_unique \(symbol_id=\?", declarationPlan[0]);
        Assert.DoesNotContain(declarationPlan, TableScan.IsMatch);
    }
}
