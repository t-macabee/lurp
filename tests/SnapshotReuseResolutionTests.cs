using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class SnapshotReuseResolutionTests : IDisposable
{
    private const string WorkspaceId = "w1";
    private const string SnapshotId = "s1";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-reuse-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace(WorkspaceId, "gitroot", "solution.sln");
        return store;
    }

    private static SnapshotRow NewSnapshot(string buildStrategy = SnapshotBuildStrategies.Incremental)
    {
        return new SnapshotRow
        {
            SnapshotId = SnapshotId,
            WorkspaceId = WorkspaceId,
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow,
            BuildStrategy = buildStrategy
        };
    }

    [Fact]
    public void NoExistingRow_FullNoForce_ResolvesFresh_AndWritesNothing()
    {
        using var store = OpenStore();
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: false, sink);

        Assert.Equal(ExistingSnapshotDisposition.Fresh, disposition);
        Assert.Null(store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(string.Empty, sink.Output.ToString());
    }

    [Fact]
    public void IncompleteExistingRow_ResolvesRetry_AndWaitsForManifestSave()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot());
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: false, sink);

        Assert.Equal(ExistingSnapshotDisposition.Retry, disposition);
        Assert.Equal(SnapshotStatusValues.InProgress, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(
            $"Snapshot {SnapshotId} exists with status 'in_progress'; removing it and retrying full index.",
            sink.Output.ToString().TrimEnd());
    }

    [Fact]
    public void CompleteIncrementalRow_IncrementalNoForce_ResolvesReuse()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Incremental));
        store.MarkSnapshotComplete(SnapshotId);
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Incremental, force: false, sink);

        Assert.Equal(ExistingSnapshotDisposition.Reuse, disposition);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(
            $"Identical complete snapshot {SnapshotId} already exists for this workspace; reusing it.",
            sink.Output.ToString().TrimEnd());
    }

    [Fact]
    public void CompleteFullRow_FullNoForce_ResolvesReuse()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Full));
        store.MarkSnapshotComplete(SnapshotId);
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: false, sink);

        Assert.Equal(ExistingSnapshotDisposition.Reuse, disposition);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(
            $"Identical complete snapshot {SnapshotId} already exists for this workspace; reusing it.",
            sink.Output.ToString().TrimEnd());
    }

    [Fact]
    public void CompleteIncrementalRow_FullNoForce_ResolvesRebuild_AndWaitsForManifestSave()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Incremental));
        store.MarkSnapshotComplete(SnapshotId);
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: false, sink);

        Assert.Equal(ExistingSnapshotDisposition.Rebuild, disposition);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(
            $"Snapshot {SnapshotId} exists and an incremental run built it; --strategy=full rebuilds it while the existing snapshot remains readable.",
            sink.Output.ToString().TrimEnd());
    }

    [Fact]
    public void CompleteFullRow_FullForce_ResolvesRebuild_AndWaitsForManifestSave()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Full));
        store.MarkSnapshotComplete(SnapshotId);
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: true, sink);

        Assert.Equal(ExistingSnapshotDisposition.Rebuild, disposition);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(
            $"Identical complete snapshot {SnapshotId} already exists; --force given, rebuilding it while the existing snapshot remains readable.",
            sink.Output.ToString().TrimEnd());
    }

    [Fact]
    public void CompleteIncrementalRow_IncrementalForce_ResolvesRebuild_AndWaitsForManifestSave()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Incremental));
        store.MarkSnapshotComplete(SnapshotId);
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Incremental, force: true, sink);

        Assert.Equal(ExistingSnapshotDisposition.Rebuild, disposition);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(
            $"Identical complete snapshot {SnapshotId} already exists; --force given, rebuilding it while the existing snapshot remains readable.",
            sink.Output.ToString().TrimEnd());
    }

    [Fact]
    public void CompleteFullRow_FullNoForce_WithMissingConfigurationHash_ResolvesRebuild()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Full));
        store.MarkSnapshotComplete(SnapshotId);
        var sink = new CapturingOutputSink();

        var disposition = ExistingSnapshotPolicy.Resolve(
            store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: false, sink, needsConfigurationUpgrade: true);

        Assert.Equal(ExistingSnapshotDisposition.Rebuild, disposition);
        Assert.Equal(
            $"Snapshot {SnapshotId} exists and lacks a configuration hash; rebuilding it while the existing snapshot remains readable.",
            sink.Output.ToString().TrimEnd());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompleteFullRow_WithMissingConfigurationHash_WhenPinned_ThrowsUpgradeMessage(bool force)
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Full));
        store.MarkSnapshotComplete(SnapshotId);
        store.SetPinnedSnapshot(SnapshotId);
        var sink = new CapturingOutputSink();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ExistingSnapshotPolicy.Resolve(
                store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force, sink, needsConfigurationUpgrade: true));

        Assert.Equal(
            $"snapshot '{SnapshotId}' is pinned and lacks a configuration hash; it cannot be upgraded while pinned. Clear the pin with --mode=pin-snapshot --clear.",
            ex.Message);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(string.Empty, sink.Output.ToString());
    }

    [Fact]
    public void CompleteFullRow_FullForce_WhenPinned_ThrowsBeforeDeleteOrLine()
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Full));
        store.MarkSnapshotComplete(SnapshotId);
        store.SetPinnedSnapshot(SnapshotId);
        var sink = new CapturingOutputSink();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force: true, sink));

        Assert.Equal(
            $"snapshot '{SnapshotId}' is pinned; --force cannot rebuild it. Clear the pin with --mode=pin-snapshot --clear, or run without --force.",
            ex.Message);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(SnapshotId, store.GetPinnedSnapshot(WorkspaceId)?.PinnedSnapshotId);
        Assert.Equal(string.Empty, sink.Output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompleteIncrementalRow_Full_WhenPinned_SuggestsIncremental(bool force)
    {
        using var store = OpenStore();
        store.SaveSnapshot(NewSnapshot(SnapshotBuildStrategies.Incremental));
        store.MarkSnapshotComplete(SnapshotId);
        store.SetPinnedSnapshot(SnapshotId);
        var sink = new CapturingOutputSink();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ExistingSnapshotPolicy.Resolve(store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Full, force, sink));

        var retry = force ? "run with --strategy=incremental without --force." : "run with --strategy=incremental.";
        Assert.Equal(
            $"snapshot '{SnapshotId}' is pinned and an incremental run built it. --strategy=full cannot rebuild it. Clear the pin with --mode=pin-snapshot --clear, or {retry}",
            ex.Message);
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(SnapshotId, WorkspaceId));
        Assert.Equal(SnapshotId, store.GetPinnedSnapshot(WorkspaceId)?.PinnedSnapshotId);
        Assert.Equal(string.Empty, sink.Output.ToString());
        Assert.Equal(ExistingSnapshotDisposition.Reuse, ExistingSnapshotPolicy.Resolve(
            store, SnapshotId, WorkspaceId, SnapshotBuildStrategies.Incremental, force: false, sink));
    }
}

public sealed class HistoricalSnapshotReuseTests : IntegrationTestBase
{
    private const string SourceA = """
        namespace P;

        public class Svc
        {
            public int Value() => 42;
        }
        """;

    private const string SourceExtra = """
        namespace P;

        public static class Extra
        {
            public static int Value() => 1;
        }
        """;

    private const string StaleAggregate = "9.9.9-bump";

    private async Task<(string IdA, string IdB, string ConfigurationHash, int EdgesInB, string WorkspaceId)> IndexABAsync()
    {
        CreateProject("P", new Dictionary<string, string> { ["Svc.cs"] = SourceA });
        RestoreSolution();
        var idA = await RunFullIndexAsync(DbPath);
        string configurationHash;
        string workspaceId;
        using (var store = OpenStore(DbPath))
        {
            var metadataA = store.LoadSnapshotMetadata(idA);
            Assert.NotNull(metadataA);
            Assert.Equal(VersionConstants.ExtractorVersion, metadataA!.ExtractorVersion);
            configurationHash = metadataA.ConfigurationHash!;
            Assert.NotNull(configurationHash);
            workspaceId = metadataA.WorkspaceId;
            Assert.Contains(store.GetEdges(idA), edge => edge.ExtractorVersion == "declares-v3");
            Assert.False(store.HasStaleExtractorVersions(idA, ExtractorRegistry.AllVersions));
        }

        WriteFile("P", "Extra.cs", SourceExtra);
        var (idB, _) = await RunIndexAsync("incremental");
        Assert.NotEqual(idA, idB);
        int edgesInB;
        using (var store = OpenStore(DbPath))
        {
            Assert.False(store.HasStaleExtractorVersions(idB, ExtractorRegistry.AllVersions));
            edgesInB = store.GetEdges(idB).Count;
            Assert.True(edgesInB > 0);
        }

        return (idA, idB, configurationHash, edgesInB, workspaceId);
    }

    private void RestoreHistoricalASource()
    {
        DeleteFile("P", "Extra.cs");
        WriteFile("P", "Svc.cs", SourceA);
    }

    private async Task<int> CorruptProducerLabelsAsync(string idA)
    {
        await using var connection = TestDatabase.Open(DbPath);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE edges SET extractor_version = 'declares-v1' WHERE snapshot_id = @sid AND extractor_version = 'declares-v3';";
        command.Parameters.AddWithValue("@sid", idA);
        return await command.ExecuteNonQueryAsync();
    }

    private async Task CorruptAggregateAsync(string idA)
    {
        await using var connection = TestDatabase.Open(DbPath);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE snapshots SET extractor_version = @version WHERE snapshot_id = @sid;";
        command.Parameters.AddWithValue("@version", StaleAggregate);
        command.Parameters.AddWithValue("@sid", idA);
        await command.ExecuteNonQueryAsync();
    }

    private void AssertBReadable(string idB, string workspaceId, int edgesInB)
    {
        using var store = OpenStore(DbPath);
        Assert.Contains(idB, store.GetSnapshotIds(workspaceId));
        var metadataB = store.LoadSnapshotMetadata(idB);
        Assert.NotNull(metadataB);
        Assert.Equal(VersionConstants.ExtractorVersion, metadataB!.ExtractorVersion);
        Assert.False(store.HasStaleExtractorVersions(idB, ExtractorRegistry.AllVersions));
        Assert.Equal(edgesInB, store.GetEdges(idB).Count);
    }

    private async Task AssertRepairedEqualsCleanBuildAsync(string idA, string configurationHash, string freshDbName)
    {
        var freshDb = Path.Combine(TestDir, freshDbName);
        var freshId = await RunFullIndexAsync(freshDb);
        Assert.Equal(idA, freshId);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, idA, freshDb, freshId);
        using var store = OpenStore(DbPath);
        var metadata = store.LoadSnapshotMetadata(idA);
        Assert.NotNull(metadata);
        Assert.Equal(VersionConstants.ExtractorVersion, metadata!.ExtractorVersion);
        Assert.Equal(configurationHash, metadata.ConfigurationHash);
        Assert.False(store.HasStaleExtractorVersions(idA, ExtractorRegistry.AllVersions));
        Assert.DoesNotContain(store.GetEdges(idA), edge => edge.ExtractorVersion == "declares-v1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalDestinationWithoutConfigurationHash_RequiresUpgrade(bool pinned)
    {
        var (idA, idB, configurationHash, edgesInB, workspaceId) = await IndexABAsync();
        await using (var connection = TestDatabase.Open(DbPath))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE snapshots SET configuration_hash = NULL WHERE snapshot_id = @sid;";
            command.Parameters.AddWithValue("@sid", idA);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        using (var store = OpenStore(DbPath))
        {
            Assert.Null(store.LoadSnapshotMetadata(idA)!.ConfigurationHash);
            if (pinned)
                store.SetPinnedSnapshot(idA);
        }

        RestoreHistoricalASource();
        if (pinned)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunIndexAsync("incremental"));
            Assert.Contains("pinned and lacks a configuration hash", error.Message);
            using var store = OpenStore(DbPath);
            Assert.Equal(idA, store.GetPinnedSnapshot(workspaceId)?.PinnedSnapshotId);
            Assert.Null(store.LoadSnapshotMetadata(idA)!.ConfigurationHash);
        }
        else
        {
            var (resultId, output) = await RunIndexAsync("incremental");
            Assert.Equal(idA, resultId);
            Assert.Contains("lacks a configuration hash", output);
            await AssertRepairedEqualsCleanBuildAsync(idA, configurationHash, "fresh-historical-configuration.db");
        }
        AssertBReadable(idB, workspaceId, edgesInB);
    }

    [Fact]
    public async Task HealthyHistoricalA_ReusedWithoutReextraction()
    {
        var (idA, idB, _, edgesInB, workspaceId) = await IndexABAsync();
        DateTime builtAtA;
        int edgesInA;
        using (var store = OpenStore(DbPath))
        {
            builtAtA = store.LoadSnapshotMetadata(idA)!.CreatedAtUtc;
            edgesInA = store.GetEdges(idA).Count;
        }

        RestoreHistoricalASource();
        var (resultId, output) = await RunIndexAsync("incremental");

        Assert.Equal(idA, resultId);
        Assert.Contains($"Identical complete snapshot {idA} already exists", output);
        Assert.Contains("projects_reextracted_this_run:", output);
        Assert.DoesNotContain("stale extractor output", output);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(builtAtA, store.LoadSnapshotMetadata(idA)!.CreatedAtUtc);
            Assert.Equal(edgesInA, store.GetEdges(idA).Count);
        }
        AssertBReadable(idB, workspaceId, edgesInB);
    }

    [Fact]
    public async Task StaleProducerLabelsInHistoricalA_RebuiltAndConvergesWithCleanBuild()
    {
        var (idA, idB, configurationHash, edgesInB, workspaceId) = await IndexABAsync();
        Assert.True(await CorruptProducerLabelsAsync(idA) > 0);
        using (var store = OpenStore(DbPath))
        {
            Assert.True(store.HasStaleExtractorVersions(idA, ExtractorRegistry.AllVersions));
            var metadataA = store.LoadSnapshotMetadata(idA)!;
            Assert.Equal(VersionConstants.ExtractorVersion, metadataA.ExtractorVersion);
            Assert.Equal(configurationHash, metadataA.ConfigurationHash);
        }

        RestoreHistoricalASource();
        var (resultId, output) = await RunIndexAsync("incremental");

        Assert.Equal(idA, resultId);
        Assert.Contains("stale extractor output", output);
        Assert.DoesNotContain($"Identical complete snapshot {idA} already exists for this workspace; reusing it.", output);
        AssertBReadable(idB, workspaceId, edgesInB);
        await AssertRepairedEqualsCleanBuildAsync(idA, configurationHash, "fresh-historical-producer.db");

        var (againId, againOutput) = await RunIndexAsync("incremental");
        Assert.Equal(idA, againId);
        Assert.Contains("Workspace load skipped", againOutput);
        AssertBReadable(idB, workspaceId, edgesInB);
    }

    [Fact]
    public async Task StaleAggregateInHistoricalA_RebuiltAndConvergesWithCleanBuild()
    {
        var (idA, idB, configurationHash, edgesInB, workspaceId) = await IndexABAsync();
        await CorruptAggregateAsync(idA);
        using (var store = OpenStore(DbPath))
        {
            Assert.False(store.HasStaleExtractorVersions(idA, ExtractorRegistry.AllVersions));
            var metadataA = store.LoadSnapshotMetadata(idA)!;
            Assert.Equal(StaleAggregate, metadataA.ExtractorVersion);
            Assert.Equal(configurationHash, metadataA.ConfigurationHash);
        }

        RestoreHistoricalASource();
        var (resultId, output) = await RunIndexAsync("incremental");

        Assert.Equal(idA, resultId);
        Assert.Contains("stale extractor output", output);
        Assert.DoesNotContain($"Identical complete snapshot {idA} already exists for this workspace; reusing it.", output);
        AssertBReadable(idB, workspaceId, edgesInB);
        await AssertRepairedEqualsCleanBuildAsync(idA, configurationHash, "fresh-historical-aggregate.db");

        var (againId, againOutput) = await RunIndexAsync("incremental");
        Assert.Equal(idA, againId);
        Assert.Contains("Workspace load skipped", againOutput);
        AssertBReadable(idB, workspaceId, edgesInB);
    }

    [Fact]
    public async Task PinnedStaleProducerLabelsInHistoricalA_ThrowsAndKeepsADataAndPin()
    {
        var (idA, idB, configurationHash, edgesInB, workspaceId) = await IndexABAsync();
        Assert.True(await CorruptProducerLabelsAsync(idA) > 0);
        using (var store = OpenStore(DbPath))
        {
            store.SetPinnedSnapshot(idA);
            Assert.Equal(idA, store.GetPinnedSnapshot(workspaceId)?.PinnedSnapshotId);
        }

        RestoreHistoricalASource();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunIndexAsync("incremental"));

        Assert.Equal(
            $"snapshot '{idA}' is pinned and its extractor output is stale; it cannot be rebuilt while pinned. Clear the pin with --mode=pin-snapshot --clear.",
            ex.Message);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(idA, store.GetPinnedSnapshot(workspaceId)?.PinnedSnapshotId);
            Assert.True(store.HasStaleExtractorVersions(idA, ExtractorRegistry.AllVersions));
            var metadataA = store.LoadSnapshotMetadata(idA)!;
            Assert.Equal(VersionConstants.ExtractorVersion, metadataA.ExtractorVersion);
            Assert.Equal(configurationHash, metadataA.ConfigurationHash);
        }
        AssertBReadable(idB, workspaceId, edgesInB);
    }

    [Fact]
    public async Task PinnedStaleAggregateInHistoricalA_ThrowsAndKeepsADataAndPin()
    {
        var (idA, idB, configurationHash, edgesInB, workspaceId) = await IndexABAsync();
        await CorruptAggregateAsync(idA);
        using (var store = OpenStore(DbPath))
        {
            store.SetPinnedSnapshot(idA);
            Assert.Equal(idA, store.GetPinnedSnapshot(workspaceId)?.PinnedSnapshotId);
        }

        RestoreHistoricalASource();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunIndexAsync("incremental"));

        Assert.Equal(
            $"snapshot '{idA}' is pinned and its extractor output is stale; it cannot be rebuilt while pinned. Clear the pin with --mode=pin-snapshot --clear.",
            ex.Message);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(idA, store.GetPinnedSnapshot(workspaceId)?.PinnedSnapshotId);
            Assert.False(store.HasStaleExtractorVersions(idA, ExtractorRegistry.AllVersions));
            var metadataA = store.LoadSnapshotMetadata(idA)!;
            Assert.Equal(StaleAggregate, metadataA.ExtractorVersion);
            Assert.Equal(configurationHash, metadataA.ConfigurationHash);
        }
        AssertBReadable(idB, workspaceId, edgesInB);
    }

    private async Task<List<(string Name, string Version, string? Description)>> ReadExtractorsTableAsync()
    {
        var rows = new List<(string Name, string Version, string? Description)>();
        await using var connection = TestDatabase.Open(DbPath);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, version, description FROM extractors ORDER BY name, version;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return rows;
    }

    private async Task RewriteDeclaresVersionToOldAsync(string snapshotId)
    {
        await using var connection = TestDatabase.Open(DbPath);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE extractors SET version = 'declares-old' WHERE version = 'declares-v3';
            UPDATE edges SET extractor_version = 'declares-old' WHERE snapshot_id = @sid AND extractor_version = 'declares-v3';
            """;
        command.Parameters.AddWithValue("@sid", snapshotId);
        Assert.True(await command.ExecuteNonQueryAsync() > 0);
    }

    [Fact]
    public async Task FullRunRebuildsWhenEdgeLabelsAreStale()
    {
        CreateProject("P", new Dictionary<string, string> { ["Svc.cs"] = SourceA });
        RestoreSolution();
        var originalId = await RunFullIndexAsync(DbPath);
        await RewriteDeclaresVersionToOldAsync(originalId);

        var (resultId, output) = await RunIndexAsync("full");

        Assert.Equal(originalId, resultId);
        Assert.DoesNotContain($"Identical complete snapshot {originalId} already exists for this workspace; reusing it.", output);
        using var store = OpenStore(DbPath);
        Assert.DoesNotContain(store.GetEdges(resultId), edge => edge.ExtractorVersion == "declares-old");
    }

    [Fact]
    public async Task PinnedSnapshotThrowDoesNotWriteExtractors()
    {
        var (idA, _, _, _, _) = await IndexABAsync();
        await RewriteDeclaresVersionToOldAsync(idA);
        var before = await ReadExtractorsTableAsync();
        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(idA);

        RestoreHistoricalASource();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunIndexAsync("incremental"));

        Assert.Contains("pinned", ex.Message);
        var after = await ReadExtractorsTableAsync();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task FreshnessPrecheckDoesNotWrite()
    {
        CreateProject("P", new Dictionary<string, string> { ["Svc.cs"] = SourceA });
        RestoreSolution();
        var id = await RunFullIndexAsync(DbPath);
        await RewriteDeclaresVersionToOldAsync(id);
        var before = await ReadExtractorsTableAsync();

        using (var store = OpenStore(DbPath))
        {
            var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
            var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
            _ = WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot);
        }

        var after = await ReadExtractorsTableAsync();
        Assert.Equal(before, after);
    }
}
