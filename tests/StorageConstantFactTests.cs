using Lurp.Storage;

namespace Lurp.Tests;

public sealed class StorageConstantFactTests : IntegrationTestBase
{
    [Theory]
    [InlineData(61, false)]
    [InlineData(61, true)]
    [InlineData(59, true)]
    public void MetadataLookupUsesSnapshotKey(int version, bool statistics)
    {
        Storage60PlanTests.CreateSeededDatabase(DbPath, version);
        if (statistics)
        {
            using var original = new SqliteIndexStore(DbPath);
            original.Open();
            original.RefreshPlannerStatistics();
        }
        if (version < 61)
            new MigrationRunner(DbPath).RunMigrations();

        using var store = new SqliteIndexStore(DbPath);
        store.Open();
        var connection = WriteObserver.GetStoreConnection(store);
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT count(*) FROM sqlite_master WHERE name='sqlite_stat1'";
        Assert.Equal(statistics ? 1L : 0L, check.ExecuteScalar());
        using var trace = new StatementTrace(connection);
        trace.Start();
        Assert.NotNull(store.GetSymbolInfo("sym-7", "s3"));
        var sql = Assert.Single(trace.Statements);
        Assert.DoesNotContain("document_versions", sql);
        var plan = QueryPlanFixture.Explain(connection, sql, new Dictionary<string, object>());
        Assert.Contains(plan, line => line.Contains("SEARCH ss ", StringComparison.Ordinal)
                                      && line.Contains("snapshot_id=?", StringComparison.Ordinal)
                                      && line.Contains("symbol_id=?", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.Contains("SCAN ", StringComparison.Ordinal));
    }
}
