using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class SnapshotAssertionsTests : IntegrationTestBase
{
    [Theory]
    [InlineData("graph_node")]
    [InlineData("project_column")]
    [InlineData("project_framework")]
    [InlineData("project_reference")]
    [InlineData("union_link")]
    [InlineData("annotation_path")]
    [InlineData("edge_site")]
    [InlineData("edge_site_catch_filter")]
    [InlineData("edge_site_registration")]
    [InlineData("edge_site_type_arguments")]
    [InlineData("edge_site_receiver_constraints")]
    [InlineData("document_version")]
    public async Task CompareSnapshotsAreEquivalent_FailsOnEachStoredDifference(string differenceKind)
    {
        var (snapshotId, copyPath) = await CreateAndCopyFixtureAsync();

        using (var connection = new SqliteConnection($"Data Source={copyPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            switch (differenceKind)
            {
                case "graph_node":
                    command.CommandText =
                        "INSERT INTO snapshot_graph_nodes (snapshot_id, node_id) VALUES (@snapshotId, 'T:Extra|Extra');";
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                case "project_column":
                    command.CommandText =
                        "UPDATE projects SET compilation_options_fingerprint = 'changed' WHERE snapshot_id = @snapshotId AND name = 'App';";
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                case "project_framework":
                    command.CommandText =
                        "UPDATE projects SET target_framework = 'wrong' WHERE snapshot_id = @snapshotId AND name = 'App';";
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                case "project_reference":
                    command.CommandText = """
                        DELETE FROM project_references
                        WHERE referenced_project_name = 'Lib'
                          AND project_id IN (SELECT project_id FROM projects WHERE snapshot_id = @snapshotId AND name = 'App');
                        """;
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                case "annotation_path":
                    command.CommandText =
                        "UPDATE annotations SET document_path = 'src/App/Other.cs' WHERE snapshot_id = @snapshotId;";
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                case "union_link":
                    command.CommandText = """
                        DELETE FROM snapshot_declarations
                        WHERE rowid = (SELECT MIN(rowid) FROM snapshot_declarations WHERE snapshot_id = @snapshotId);
                        """;
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                case "edge_site":
                    command.CommandText = R1CompareTests.ChangeEdgeSiteSql;
                    break;
                case "edge_site_catch_filter":
                    command.CommandText = "UPDATE edge_sites SET catch_filter_json = '[0,1,0,2]' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
                    break;
                case "edge_site_registration":
                    command.CommandText = "UPDATE edge_sites SET registration_json = '[{\"form\":\"factory_unknown\"}]' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
                    break;
                case "edge_site_type_arguments":
                    command.CommandText = "UPDATE edge_sites SET type_arguments_json = '[[\"TA\"]]' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
                    break;
                case "edge_site_receiver_constraints":
                    command.CommandText = "UPDATE edge_sites SET receiver_type_constraints_json = '[[\"R\"]]' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
                    break;
                case "document_version":
                    command.CommandText = """
                        DELETE FROM snapshot_documents
                        WHERE rowid = (SELECT MIN(rowid) FROM snapshot_documents WHERE snapshot_id = @snapshotId);
                        """;
                    command.Parameters.AddWithValue("@snapshotId", snapshotId);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(differenceKind), differenceKind, null);
            }

            var affected = command.ExecuteNonQuery();
            Assert.True(affected > 0, $"Expected mutation '{differenceKind}' to affect at least one row.");
        }

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotId, copyPath, snapshotId));
    }

    [Fact]
    public async Task CompareSnapshotsAreEquivalent_HandlesNullPresentAndMatchingTwinForEachNewSiteColumn()
    {
        var (snapshotId, copyPath) = await CreateAndCopyFixtureAsync();
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copyPath, Pooling = false }.ToString());
        source.Open();
        copy.Open();
        using var sourceCommand = source.CreateCommand();
        using var copyCommand = copy.CreateCommand();
        foreach (var column in new[] { "catch_filter_json", "registration_json", "type_arguments_json", "receiver_type_constraints_json" })
        {
            sourceCommand.CommandText = "UPDATE edge_sites SET catch_filter_json = NULL, registration_json = NULL, type_arguments_json = NULL, receiver_type_constraints_json = NULL;";
            sourceCommand.ExecuteNonQuery();
            copyCommand.CommandText = "UPDATE edge_sites SET catch_filter_json = NULL, registration_json = NULL, type_arguments_json = NULL, receiver_type_constraints_json = NULL;";
            copyCommand.ExecuteNonQuery();
            sourceCommand.CommandText = $"UPDATE edge_sites SET {column} = 'twin' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
            Assert.Equal(1, sourceCommand.ExecuteNonQuery());
            copyCommand.CommandText = $"UPDATE edge_sites SET {column} = 'twin' WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
            Assert.Equal(1, copyCommand.ExecuteNonQuery());
            SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotId, copyPath, snapshotId);
            sourceCommand.CommandText = $"UPDATE edge_sites SET {column} = NULL WHERE rowid = (SELECT MIN(rowid) FROM edge_sites);";
            Assert.Equal(1, sourceCommand.ExecuteNonQuery());
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotId, copyPath, snapshotId));
        }
    }

    [Fact]
    public async Task CompareSnapshotsAreEquivalent_PassesOnAnUnchangedCopy()
    {
        var (snapshotId, copyPath) = await CreateAndCopyFixtureAsync();

        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotId, copyPath, snapshotId);
    }

    private async Task<(string SnapshotId, string CopyPath)> CreateAndCopyFixtureAsync()
    {
        CreateFixture(this);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolId = ResolveSymbolId(snapshotId, "global::App.Use.C");

        using (var store = OpenStore(DbPath))
        {
            try
            {
                store.SaveAnnotations(snapshotId,
                [
                    new AnnotationRecord(symbolId, "unmodeled_mediatr_pattern", "X", "src/App/App.cs")
                ]);
            }
            finally
            {
                store.Close();
            }
        }

        SqliteConnection.ClearAllPools();
        var copyPath = Path.Combine(TestDir, "copy.db");
        File.Copy(DbPath, copyPath, overwrite: true);
        return (snapshotId, copyPath);
    }

    internal static void CreateFixture(IntegrationTestBase test)
    {
        test.CreateProject("Lib", new Dictionary<string, string>
        {
            ["Lib.cs"] = """
                         namespace Lib;

                         public enum Color { Red }
                         """
        });
        test.CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = """
                         namespace App;

                         public class Use
                         {
                             public Lib.Color C() => Lib.Color.Red;
                         }
                         """
        }, projectReferences: ["Lib"]);
    }
}
