using Lurp.Workspace;
using System.Globalization;

namespace Lurp.Tests;

/// <summary>
///     P05: a full index classifies orphan relations before it writes them, so it
///     writes no edge row that it deletes later. The test watches every delete on
///     <c>edges</c> with a trigger and requires the fixture to drop orphans, so an
///     empty log is not the result of a fixture without orphans.
/// </summary>
public sealed class FullIndexOrphanWriteTests : IntegrationTestBase
{
    private const string ProjectName = "OrphanWriteProbe";

    // Console.WriteLine is declared outside the solution (an external endpoint).
    // The lambda makes the compiler emit a display-class closure (a
    // compiler-synthesized endpoint).
    private const string ProbeSource = """
        namespace OrphanWriteProbe;

        public class Probe
        {
            public void Run()
            {
                System.Console.WriteLine("probe");
                System.Func<int, int> twice = x => x * 2;
                _ = twice(3);
            }
        }
        """;

    [Fact]
    public async Task FullIndex_DeletesNoEdgeRows()
    {
        CreateProject(ProjectName, new Dictionary<string, string> { ["Probe.cs"] = ProbeSource });

        using (OpenStore(DbPath))
        {
        }

        using (var connection = OpenDbConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE test_deleted_edges (edge_id INTEGER NOT NULL);
                CREATE TRIGGER test_log_edge_delete AFTER DELETE ON edges
                BEGIN
                    INSERT INTO test_deleted_edges (edge_id) VALUES (old.edge_id);
                END;
                """;
            command.ExecuteNonQuery();
        }

        var (_, output) = await RunIndexAsync("full");

        var dropLine = Assert.Single(output.Split('\n'),
            line => line.Contains("edges_dropped_outside_snapshot_scope:", StringComparison.Ordinal));
        var dropped = ParseDropTotal(dropLine);
        Assert.True(dropped > 0, $"the fixture must drop orphan relations; summary line: {dropLine.Trim()}");

        using var check = OpenDbConnection();
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM test_deleted_edges;";
        Assert.Equal(0L, Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    private static int ParseDropTotal(string line)
    {
        const string label = "edges_dropped_outside_snapshot_scope:";
        var start = line.IndexOf(label, StringComparison.Ordinal) + label.Length;
        var text = line[start..].TrimStart();
        var end = text.IndexOf(' ', StringComparison.Ordinal);
        return int.Parse(end < 0 ? text : text[..end], CultureInfo.InvariantCulture);
    }
}
