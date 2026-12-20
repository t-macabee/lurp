using Lurp.Storage;

namespace Lurp.Workspace;

internal enum ExistingSnapshotDisposition
{
    Fresh,
    Retry,
    Reuse,
    Rebuild
}

/// <summary>
///     The single rule for what an index run does when the computed snapshot id already exists (D5, D42, D47, D158.1).
/// </summary>
internal static class ExistingSnapshotPolicy
{
    internal static ExistingSnapshotDisposition ResolveDestination(
        SqliteIndexStore store, string snapshotId, string workspaceId, string strategy, bool force, IOutputSink sink)
    {
        var existing = store.LoadSnapshotMetadata(snapshotId);
        var missingInventory = existing is { GeneratedTreesIncluded: false };
        if (missingInventory && strategy == SnapshotBuildStrategies.Incremental)
            throw new FullRebuildRequiredException([WorkspaceFreshness.MissingGeneratedInventory]);

        return Resolve(store, snapshotId, workspaceId, strategy, force, sink,
            needsConfigurationUpgrade: existing is { ConfigurationHash: null },
            needsGeneratedInventory: missingInventory,
            needsFactGenerationUpgrade: existing is { DatabaseSchemaVersion: < VersionConstants.MinimumFactGeneration },
            needsExtractorUpgrade: existing is not null &&
                (!string.Equals(existing.ExtractorVersion, VersionConstants.ExtractorVersion, StringComparison.Ordinal) ||
                 store.HasStaleExtractorVersions(snapshotId, ExtractorRegistry.AllVersions)));
    }

    internal static ExistingSnapshotDisposition Resolve(
        SqliteIndexStore store,
        string snapshotId,
        string workspaceId,
        string strategy,
        bool force,
        IOutputSink sink,
        bool needsConfigurationUpgrade = false,
        bool needsGeneratedInventory = false,
        bool needsExtractorUpgrade = false,
        bool needsFactGenerationUpgrade = false)
    {
        var existing = store.GetExistingSnapshotState(snapshotId, workspaceId);
        if (existing is null)
            return ExistingSnapshotDisposition.Fresh;

        var (status, buildStrategy) = existing.Value;
        if (!string.Equals(status, SnapshotStatusValues.Complete, StringComparison.Ordinal))
        {
            sink.WriteLine($"Snapshot {snapshotId} exists with status '{status}'; removing it and retrying {strategy} index.");
            return ExistingSnapshotDisposition.Retry;
        }

        var strategyAllowsReuse = string.Equals(strategy, SnapshotBuildStrategies.Incremental, StringComparison.Ordinal) ||
                                  string.Equals(buildStrategy, SnapshotBuildStrategies.Full, StringComparison.Ordinal);
        if (!force && !needsConfigurationUpgrade && !needsExtractorUpgrade && !needsGeneratedInventory && !needsFactGenerationUpgrade && strategyAllowsReuse)
        {
            sink.WriteLine($"Identical complete snapshot {snapshotId} already exists for this workspace; reusing it.");
            return ExistingSnapshotDisposition.Reuse;
        }

        if (store.IsPinnedSnapshot(snapshotId))
        {
            string message;
            if (needsConfigurationUpgrade)
                message = $"snapshot '{snapshotId}' is pinned and lacks a configuration hash; it cannot be upgraded while pinned. Clear the pin with --mode=pin-snapshot --clear.";
            else if (needsFactGenerationUpgrade)
                message = $"snapshot '{snapshotId}' is pinned and was built before the minimum extraction fact generation; it cannot be rebuilt while pinned. Clear the pin with --mode=pin-snapshot --clear.";
            else if (needsExtractorUpgrade)
                message = $"snapshot '{snapshotId}' is pinned and its extractor output is stale; it cannot be rebuilt while pinned. Clear the pin with --mode=pin-snapshot --clear.";
            else if (needsGeneratedInventory)
                message = $"Snapshot '{snapshotId}' is pinned and lacks generated inventory. Clear the pin with --mode=pin-snapshot --clear to rebuild it.";
            else if (!strategyAllowsReuse)
            {
                var retry = force ? "run with --strategy=incremental without --force." : "run with --strategy=incremental.";
                message = $"snapshot '{snapshotId}' is pinned and an incremental run built it. --strategy=full cannot rebuild it. Clear the pin with --mode=pin-snapshot --clear, or {retry}";
            }
            else
                message = $"snapshot '{snapshotId}' is pinned; --force cannot rebuild it. Clear the pin with --mode=pin-snapshot --clear, or run without --force.";
            throw new InvalidOperationException(message);
        }

        if (force)
            sink.WriteLine($"Identical complete snapshot {snapshotId} already exists; --force given, rebuilding it while the existing snapshot remains readable.");
        else if (needsConfigurationUpgrade)
            sink.WriteLine($"Snapshot {snapshotId} exists and lacks a configuration hash; rebuilding it while the existing snapshot remains readable.");
        else if (needsExtractorUpgrade)
            sink.WriteLine($"Snapshot {snapshotId} exists with stale extractor output; rebuilding it while the existing snapshot remains readable.");
        else if (needsFactGenerationUpgrade)
            sink.WriteLine($"Snapshot {snapshotId} was built before the minimum extraction fact generation; rebuilding it while the existing snapshot remains readable.");
        else if (needsGeneratedInventory)
            sink.WriteLine($"Snapshot {snapshotId} lacks generated inventory. Rebuilding it while the existing snapshot remains readable.");
        else
            sink.WriteLine($"Snapshot {snapshotId} exists and an incremental run built it; --strategy=full rebuilds it while the existing snapshot remains readable.");

        return ExistingSnapshotDisposition.Rebuild;
    }
}
