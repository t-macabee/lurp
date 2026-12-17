using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class R1CompareTests : IntegrationTestBase
{
    internal const string ChangeEdgeSiteSql =
        "UPDATE edge_sites SET start_column = start_column + 1 WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";

    [Fact]
    public async Task R1Compare_FailsOnAnEdgeSiteDifference()
    {
        var result = await CompareIndexesAsync(changeSite: true);
        Assert.True(result.ExitCode == 1, $"Expected exit 1, got {result.ExitCode}.\n{result.Stdout}\n{result.Stderr}");
        Assert.Contains("edge_sites", result.Stderr);
    }

    [Fact]
    public async Task R1Compare_PassesOnEqualIndexes()
    {
        var result = await CompareIndexesAsync(changeSite: false);
        Assert.True(result.ExitCode == 0, $"{result.Stdout}\n{result.Stderr}");
    }


    [Fact]
    public async Task R1Compare_FailsOnEachNewEdgeSiteColumn_AndPassesOnMatchingTwin()
    {
        SnapshotAssertionsTests.CreateFixture(this);
        var fullPath = Path.Combine(TestDir, "full.db");
        await RunFullIndexAsync(DbPath);
        await RunFullIndexAsync(fullPath);
        Checkpoint(DbPath);
        Checkpoint(fullPath);
        var tool = ParityTestPaths.BuiltTool("scripts/r1-compare", "r1-compare");
        foreach (var column in new[] { "catch_filter_json", "registration_json", "type_arguments_json", "receiver_type_constraints_json" })
        {
            var copyPath = Path.Combine(TestDir, $"copy-{column}.db");
            var twinPath = Path.Combine(TestDir, $"twin-{column}.db");
            File.Copy(fullPath, copyPath, overwrite: true);
            File.Copy(fullPath, twinPath, overwrite: true);
            foreach (var target in new[] { copyPath, twinPath })
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = $"UPDATE edge_sites SET {column} = 'mismatch' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            var failed = TestProcess.Run("dotnet", [tool, fullPath, copyPath], TimeSpan.FromMinutes(1));
            Assert.True(failed.ExitCode == 1, $"{column}: expected exit 1, got {failed.ExitCode}.\n{failed.Stdout}\n{failed.Stderr}");
            Assert.Contains("edge_sites", failed.Stderr);
            var passed = TestProcess.Run("dotnet", [tool, copyPath, twinPath], TimeSpan.FromMinutes(1));
            Assert.True(passed.ExitCode == 0, $"{column}: {passed.Stdout}\n{passed.Stderr}");
        }
    }

    private static void Checkpoint(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> CompareIndexesAsync(bool changeSite)
    {
        SnapshotAssertionsTests.CreateFixture(this);
        var fullPath = Path.Combine(TestDir, "full.db");
        await RunFullIndexAsync(DbPath);
        await RunFullIndexAsync(fullPath);
        if (changeSite)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = ChangeEdgeSiteSql;
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var tool = ParityTestPaths.BuiltTool("scripts/r1-compare", "r1-compare");
        return TestProcess.Run("dotnet", [tool, DbPath, fullPath], TimeSpan.FromMinutes(1));
    }
}
