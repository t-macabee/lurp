using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class FactGenerationTests : IntegrationTestBase
{
    private const string Source = """
        namespace Core;
        public class Widget
        {
            public int Value() => 1;
        }
        """;

    private static readonly HashSet<string> SkipDependencyInjection = ["Dependency Injection"];

    private string Workspace => WorkspaceId.Create(TestDir, Path.GetFullPath(SolutionPath)).Value;

    private async Task<string> RunIndexObservedAsync(HashSet<string> skipAdapters, string strategy = "full", bool force = false)
    {
        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, skipAdapters, strategy, false, sink, false, force, CancellationToken.None);
        return sink.Output.ToString();
    }

    private void DowngradeStamp(string snapshotId, bool alsoClearConfiguration = false)
    {
        using var connection = TestDatabase.Open(DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = alsoClearConfiguration
            ? "UPDATE snapshots SET database_schema_version = 60, configuration_hash = NULL WHERE snapshot_id = @id;"
            : "UPDATE snapshots SET database_schema_version = 60 WHERE snapshot_id = @id;";
        command.Parameters.AddWithValue("@id", snapshotId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static object? Scalar(string dbPath, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command.ExecuteScalar();
    }

    [Fact]
    public async Task OldFactGeneration_RebuildsOnceWithNoDiEdgesDisabledAdaptersAndMatchingAggregateThenSkips()
    {
        CreateProject("Core", new Dictionary<string, string> { ["Widget.cs"] = Source });
        RestoreSolution();
        var firstOutput = await RunIndexObservedAsync(SkipDependencyInjection);
        Assert.Contains("Index complete. Snapshot:", firstOutput, StringComparison.Ordinal);
        string snapshotId;
        int edgeCount;
        using (var store = OpenStore(DbPath))
        {
            snapshotId = store.GetSelectedLatestSnapshotId(Workspace)!;
            var metadata = store.LoadSnapshotMetadata(snapshotId)!;
            Assert.Equal(62, metadata.DatabaseSchemaVersion);
            Assert.Equal(VersionConstants.ExtractorVersion, metadata.ExtractorVersion);
            Assert.Contains("Dependency Injection", metadata.SkippedAdapters);
            var edges = store.GetEdges(snapshotId);
            edgeCount = edges.Count;
            Assert.DoesNotContain(edges, edge => edge.Kind == "Registers");
            Assert.False(store.HasStaleExtractorVersions(snapshotId, ExtractorRegistry.AllVersions));
        }

        DowngradeStamp(snapshotId);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(60, store.LoadSnapshotMetadata(snapshotId)!.DatabaseSchemaVersion);
            Assert.Equal(edgeCount, store.GetEdges(snapshotId).Count);
            var widgetId = Assert.Single(store.GetSymbolIdsInSnapshot(snapshotId), id => id.StartsWith("T:Core.Widget|", StringComparison.Ordinal));
            Assert.NotNull(store.GetSymbolSource(widgetId, snapshotId, ViewKind.Declaration));
            var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
            var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
            Assert.Null(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot, null, false, SkipDependencyInjection));
            using var loader = new WorkspaceLoader();
            var (solution, _) = await loader.LoadAsync(SolutionPath, gitRoot, CancellationToken.None);
            var workspaceInfo = new WorkspaceInfo(solution, gitRoot);
            var freshness = WorkspaceFreshness.CheckFreshness(workspaceInfo, store);
            Assert.False(freshness.IsFresh);
            Assert.Contains(freshness.Mismatches, m => m.Description.Contains("minimum extraction fact generation", StringComparison.Ordinal));
            var rebuild = WorkspaceFreshness.GetFullRebuildMismatches(workspaceInfo,
                SnapshotManifest.FromStorageManifest(store.LoadSnapshotMetadata(snapshotId)!), SkipDependencyInjection, false);
            Assert.Contains(rebuild, m => m.Description.Contains("minimum extraction fact generation", StringComparison.Ordinal));
            var sink = new CapturingOutputSink();
            Assert.Equal(ExistingSnapshotDisposition.Rebuild,
                ExistingSnapshotPolicy.ResolveDestination(store, snapshotId, workspaceId.Value, SnapshotBuildStrategies.Incremental, false, sink));
            Assert.Contains("minimum extraction fact generation", sink.Output.ToString(), StringComparison.Ordinal);
        }

        var rebuildOutput = await RunIndexObservedAsync(SkipDependencyInjection, "incremental");
        Assert.DoesNotContain("Workspace load skipped", rebuildOutput, StringComparison.Ordinal);
        Assert.Contains("Full rebuild required", rebuildOutput, StringComparison.Ordinal);
        Assert.Contains("was built before the minimum extraction fact generation; rebuilding", rebuildOutput, StringComparison.Ordinal);
        Assert.Equal(1, rebuildOutput.Split("Index complete. Snapshot:").Length - 1);
        using (var store = OpenStore(DbPath))
        {
            var metadata = store.LoadSnapshotMetadata(snapshotId)!;
            Assert.Equal(62, metadata.DatabaseSchemaVersion);
            Assert.Equal(edgeCount, store.GetEdges(snapshotId).Count);
            var widgetId = Assert.Single(store.GetSymbolIdsInSnapshot(snapshotId), id => id.StartsWith("T:Core.Widget|", StringComparison.Ordinal));
            Assert.NotNull(store.GetSymbolSource(widgetId, snapshotId, ViewKind.Declaration));
            var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
            var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
            var sink = new CapturingOutputSink();
            Assert.Equal(ExistingSnapshotDisposition.Reuse,
                ExistingSnapshotPolicy.ResolveDestination(store, snapshotId, workspaceId.Value, SnapshotBuildStrategies.Incremental, false, sink));
            Assert.NotNull(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot, null, false, SkipDependencyInjection));
        }

        var skipOutput = await RunIndexObservedAsync(SkipDependencyInjection, "incremental");
        Assert.Contains("No changes detected. Skipping incremental index.", skipOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Loading solution...", skipOutput, StringComparison.Ordinal);
        Assert.Contains($"Index complete. Snapshot: {snapshotId}", skipOutput, StringComparison.Ordinal);
        Assert.Equal(62L, Convert.ToInt64(Scalar(DbPath, "SELECT database_schema_version FROM snapshots WHERE snapshot_id = @id;", ("@id", snapshotId)), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task OldConfigurationAlsoForcesRebuild()
    {
        CreateProject("Core", new Dictionary<string, string> { ["Widget.cs"] = Source });
        RestoreSolution();
        await RunIndexObservedAsync([]);
        using var store = OpenStore(DbPath);
        var snapshotId = store.GetSelectedLatestSnapshotId(Workspace)!;
        store.Close();
        DowngradeStamp(snapshotId, alsoClearConfiguration: true);
        var output = await RunIndexObservedAsync([], "incremental");
        Assert.Contains("Full rebuild required", output, StringComparison.Ordinal);
        Assert.Contains("lacks a configuration hash", output, StringComparison.Ordinal);
        using var verify = OpenStore(DbPath);
        var metadata = verify.LoadSnapshotMetadata(snapshotId)!;
        Assert.Equal(62, metadata.DatabaseSchemaVersion);
        Assert.NotNull(metadata.ConfigurationHash);
    }

    [Fact]
    public async Task PinnedOldFactGenerationKeepsReadableOldDestinationAndBlocksRebuild()
    {
        CreateProject("Core", new Dictionary<string, string> { ["Widget.cs"] = Source });
        RestoreSolution();
        await RunIndexObservedAsync([]);
        string snapshotId;
        int edgeCount;
        using (var store = OpenStore(DbPath))
        {
            snapshotId = store.GetSelectedLatestSnapshotId(Workspace)!;
            edgeCount = store.GetEdges(snapshotId).Count;
            Assert.Null(store.GetPinnedSnapshot(Workspace));
        }
        DowngradeStamp(snapshotId);
        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshotId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunIndexObservedAsync([], "incremental"));
        Assert.Equal(
            $"snapshot '{snapshotId}' is pinned and was built before the minimum extraction fact generation; it cannot be rebuilt while pinned. Clear the pin with --mode=pin-snapshot --clear.",
            ex.Message);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(snapshotId, store.GetPinnedSnapshot(Workspace)?.PinnedSnapshotId);
            Assert.Equal(60, store.LoadSnapshotMetadata(snapshotId)!.DatabaseSchemaVersion);
            Assert.Equal(edgeCount, store.GetEdges(snapshotId).Count);
            Assert.NotNull(store.GetSource("src/Core/Widget.cs", snapshotId));
            var sink = new CapturingOutputSink();
            Assert.Throws<InvalidOperationException>(() =>
                ExistingSnapshotPolicy.ResolveDestination(store, snapshotId, Workspace, SnapshotBuildStrategies.Incremental, false, sink));
            store.ClearPinnedSnapshot();
        }

        var output = await RunIndexObservedAsync([], "incremental");
        Assert.Contains("was built before the minimum extraction fact generation; rebuilding", output, StringComparison.Ordinal);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(62, store.LoadSnapshotMetadata(snapshotId)!.DatabaseSchemaVersion);
            Assert.Equal(edgeCount, store.GetEdges(snapshotId).Count);
            Assert.NotNull(store.GetSource("src/Core/Widget.cs", snapshotId));
        }
    }

    [Fact]
    public async Task FailedRebuildKeepsOldSnapshotReadableThenRetrySucceeds()
    {
        CreateProject("Core", new Dictionary<string, string> { ["Widget.cs"] = Source });
        RestoreSolution();
        await RunIndexObservedAsync([]);
        string snapshotId;
        int edgeCount;
        using (var store = OpenStore(DbPath))
        {
            snapshotId = store.GetSelectedLatestSnapshotId(Workspace)!;
            edgeCount = store.GetEdges(snapshotId).Count;
        }
        DowngradeStamp(snapshotId);
        CompilationFactExtractor.DeclarationTestFault.Value = _ => throw new InvalidOperationException("injected fact rebuild failure");
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => RunIndexObservedAsync([], "incremental"));
        }
        finally
        {
            CompilationFactExtractor.DeclarationTestFault.Value = null;
        }
        using (var store = OpenStore(DbPath))
        {
            var metadata = store.LoadSnapshotMetadata(snapshotId)!;
            Assert.Equal(60, metadata.DatabaseSchemaVersion);
            Assert.Equal(edgeCount, store.GetEdges(snapshotId).Count);
            Assert.True(store.IsSnapshotReadable(snapshotId, out var status));
            Assert.Equal(SnapshotStatusValues.Complete, status);
        }
        var retryOutput = await RunIndexObservedAsync([], "incremental");
        Assert.Contains("Index complete. Snapshot:", retryOutput, StringComparison.Ordinal);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(62, store.LoadSnapshotMetadata(snapshotId)!.DatabaseSchemaVersion);
            Assert.Equal(edgeCount, store.GetEdges(snapshotId).Count);
        }
    }

    [Fact]
    public async Task OldFactGenerationBlocksNoChangeSkip()
    {
        CreateProject("Core", new Dictionary<string, string> { ["Widget.cs"] = Source });
        RestoreSolution();
        await RunIndexObservedAsync(SkipDependencyInjection);
        string snapshotId;
        using (var store = OpenStore(DbPath))
        {
            snapshotId = store.GetSelectedLatestSnapshotId(Workspace)!;
            var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
            var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
            Assert.NotNull(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot, null, false, SkipDependencyInjection));
        }
        DowngradeStamp(snapshotId);
        using (var store = OpenStore(DbPath))
        {
            var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
            var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
            Assert.Equal(60, store.LoadSnapshotMetadata(snapshotId)!.DatabaseSchemaVersion);
            Assert.NotNull(store.GetSource("src/Core/Widget.cs", snapshotId));
            Assert.Null(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot, null, false, SkipDependencyInjection));
        }
        var output = await RunIndexObservedAsync(SkipDependencyInjection, "incremental");
        Assert.DoesNotContain("Workspace load skipped", output, StringComparison.Ordinal);
        Assert.Contains("Full rebuild required", output, StringComparison.Ordinal);
        using var verify = OpenStore(DbPath);
        Assert.Equal(62, verify.LoadSnapshotMetadata(snapshotId)!.DatabaseSchemaVersion);
    }
}
