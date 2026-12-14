using Lurp.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;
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
    private static readonly Regex TableScan = new(@"^SCAN (edges|e|d|sdecl|dv|doc|edge_sites|es)\b", RegexOptions.CultureInvariant);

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

    [Fact]
    public async Task IncomingEdgeSourceRead_UsesOneStatementForTheWholeWave()
    {
        CreateProject("QueryPlanProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("QueryPlanProbe")
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolIds = new[]
        {
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe.F0"),
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe.F1"),
            ResolveSymbolId(snapshotId, "global::QueryPlanProbe.Probe.F2")
        };

        using var connection = OpenDbConnection();
        using var trace = new StatementTrace(connection);
        trace.Start();
        var rows = new EdgeOperationsStore(connection).GetIncomingEdgeSources(snapshotId, symbolIds);
        trace.Dispose();

        Assert.True(rows.Count > 1, $"expected several incoming sources, found {rows.Count}");
        var statement = Assert.Single(trace.Statements);
        Assert.StartsWith("SELECT", statement.TrimStart(), StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertWavePlans(SqliteConnection connection, string snapshotId, string[] symbolIds)
    {
        var parameters = new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@symbolIds"] = JsonSerializer.Serialize(symbolIds)
        };

        var edgePlan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.IncomingEdgeSourcesSql, parameters);
        Assert.Equal(2, edgePlan.Count(detail =>
            detail.Contains("USING INDEX idx_edges_snapshot_target", StringComparison.Ordinal)));
        Assert.DoesNotContain(edgePlan, detail => detail.Contains("USE TEMP B-TREE FOR DISTINCT", StringComparison.Ordinal));
        Assert.Contains(edgePlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_target (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));
        Assert.Contains(edgePlan, detail =>
            detail.StartsWith("SEARCH es USING", StringComparison.Ordinal) &&
            detail.Contains("edge_id=?", StringComparison.Ordinal));
        Assert.DoesNotContain(edgePlan, TableScan.IsMatch);

        var declarationPlan = QueryPlanFixture.Explain(connection, DeclarationReadStore.DeclarationDocumentPathsSql, parameters);
        // Driven by declarations, never by the snapshot's declaration links.
        Assert.NotEmpty(declarationPlan);
        Assert.Matches(@"^SEARCH d USING (COVERING )?INDEX idx_declarations_unique \(symbol_id=\?", declarationPlan[0]);
        Assert.DoesNotContain(declarationPlan, TableScan.IsMatch);
    }

    private sealed class StatementTrace : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly List<string> _statements = [];
        private readonly strdelegate_trace _callback;

        public StatementTrace(SqliteConnection connection)
        {
            _connection = connection;
            _callback = (_, statement) => _statements.Add(statement);
        }

        public List<string> Statements => _statements;

        public void Start() => raw.sqlite3_trace(_connection.Handle, _callback, new object());

        public void Dispose() => raw.sqlite3_trace(_connection.Handle, (strdelegate_trace)null!, new object());
    }
}
