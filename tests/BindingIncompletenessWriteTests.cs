using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

/// <summary>
///     The binding-incompleteness save writes its batch in one transaction. Before schema 59 it
///     ran with no transaction, so each row was its own commit and a failed row left the rows
///     before it in the snapshot.
/// </summary>
public sealed class BindingIncompletenessWriteTests : IntegrationTestBase
{
    [Fact]
    public async Task SaveBindingIncompleteness_RowThatFails_LeavesNoRowOfTheBatch()
    {
        CreateProject("BindingWriteProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = "namespace BindingWriteProbe; internal class Probe { }"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using (var store = OpenStore(DbPath))
        {
            // occurrence_count has CHECK (occurrence_count > 0), so the second row fails.
            var records = new[]
            {
                new BindingIncompletenessRecord("AtomicProbe", "A.cs", "compiler_error", 1, "v-test"),
                new BindingIncompletenessRecord("AtomicProbe", "B.cs", "compiler_error", 0, "v-test")
            };
            Assert.Throws<SqliteException>(() => store.SaveBindingIncompleteness(snapshotId, records));
        }

        using var verify = OpenStore(DbPath);
        Assert.Empty(verify.GetBindingIncompleteness(snapshotId, "AtomicProbe"));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task SaveBindingIncompleteness_CallerTransaction_CallerDecidesTheOutcome(bool commit, int expectedRows)
    {
        CreateProject("BindingJoinProbe", new Dictionary<string, string>
        {
            ["Probe.cs"] = "namespace BindingJoinProbe; internal class Probe { }"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using (var connection = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            connection.Open();
            using var transaction = connection.BeginTransaction();
            new BindingIncompletenessStore(connection).SaveBindingIncompleteness(
                snapshotId,
                [new BindingIncompletenessRecord("JoinProbe", "A.cs", "compiler_error", 1, "v-test")],
                transaction);

            if (commit)
                transaction.Commit();
            else
                transaction.Rollback();
        }

        using var verify = OpenStore(DbPath);
        Assert.Equal(expectedRows, verify.GetBindingIncompleteness(snapshotId, "JoinProbe").Count);
    }
}
