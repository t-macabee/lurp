using Lurp.Storage;
using Lurp.Workspace;
using System.Text.Json;

namespace Lurp.Handlers;

internal static class PinSnapshotHandler
{
    public static void Run(string[] args, IOutputSink output)
    {
        // Parsed before the database check, so a bad --output= fails the same way whatever the database state (B70).
        var parsedMode = HandlerBootstrap.ParseOutputMode(args, allowJsonl: false, defaultMode: OutputMode.Summary);
        var asJson = parsedMode == OutputMode.Json || args.Contains("--json");

        var outputDirArg = HandlerBootstrap.ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);
        var dbPath = Path.Combine(Path.GetFullPath(outputDirArg), "index.db");
        if (!File.Exists(dbPath))
            HandlerBootstrap.Fail("ERROR: " + SchemaVersionMessages.Missing(dbPath));

        var snapshotArg = HandlerBootstrap.GetArgValue(args, "--snapshot=");
        var clear = args.Contains("--clear");
        var isLatestLiteral = string.Equals(snapshotArg, "latest", StringComparison.OrdinalIgnoreCase);

        // Clear path: --clear or --snapshot=latest
        if (clear && !string.IsNullOrEmpty(snapshotArg) && !isLatestLiteral)
            HandlerBootstrap.Fail("ERROR: --clear cannot be combined with --snapshot=<id>. Pass one of them.");
        if (!clear && !isLatestLiteral && string.IsNullOrEmpty(snapshotArg))
            HandlerBootstrap.Fail("ERROR: --snapshot=<id> is required for --mode=pin-snapshot (or pass --clear / --snapshot=latest to clear the pin).");

        var store = HandlerBootstrap.OpenStoreUnchecked(dbPath);
        try
        {
            if (!clear && !isLatestLiteral)
                HandlerBootstrap.RequireSnapshotExists(store, snapshotArg!, "pinned");

            try
            {
                store.RunMigrations();
            }
            catch (NewerSchemaException ex)
            {
                HandlerBootstrap.Fail("ERROR: " + ex.Message);
            }

            if (clear || isLatestLiteral)
            {
                var cleared = store.ClearPinnedSnapshot();
                var effectiveLatest = store.GetLatestSnapshotId();
                var selectedLatest = store.GetSelectedLatestSnapshotId();
                if (asJson)
                {
                    var response = new PinSnapshotResponse("cleared", cleared, null, null, null, null,
                        effectiveLatest, selectedLatest, false);
                    output.WriteLine(JsonSerializer.Serialize(response, HandlerBootstrap.IndentedJson));
                }
                else
                {
                    if (cleared)
                        output.WriteLine($"Pin cleared. Effective latest is now the selected latest: {effectiveLatest ?? "(none)"}");
                    else
                        output.WriteLine($"No pin was set. Effective latest remains: {effectiveLatest ?? "(none)"}");
                }
                return;
            }

            var snapshotId = snapshotArg!;

            SetPinnedSnapshotResult result;
            try
            {
                result = store.SetPinnedSnapshot(snapshotId);
            }
            catch (InvalidOperationException ex)
            {
                HandlerBootstrap.Fail("ERROR: " + ex.Message);
                return;
            }

            if (result.StalePinnedSnapshotId != null)
                output.WriteErrorLine(HandlerBootstrap.StalePinRemovedNotice(result.StalePinnedSnapshotId));

            var pinnedRow = result.PinnedSnapshot;
            var workspaceId = pinnedRow.WorkspaceId;
            var previousId = result.PreviousPinnedSnapshotId;
            var selectedLatestId = result.SelectedLatestSnapshotId;
            var effectiveLatestId = result.EffectiveLatestSnapshotId;

            if (asJson)
            {
                var response = new PinSnapshotResponse("pinned", null, pinnedRow.PinnedSnapshotId,
                    previousId, pinnedRow.PinnedAtUtc, pinnedRow.BuiltAtUtc, effectiveLatestId, selectedLatestId, true);
                output.WriteLine(JsonSerializer.Serialize(response, HandlerBootstrap.IndentedJson));
            }
            else
            {
                output.WriteLine($"Pinned snapshot {snapshotId} (workspace {workspaceId}) at {pinnedRow.PinnedAtUtc:O}");
                if (previousId != null && !string.Equals(previousId, snapshotId, StringComparison.Ordinal))
                    output.WriteLine($"  Previous pin: {previousId}");
                output.WriteLine($"  Effective latest (reads default to): {effectiveLatestId}");
                output.WriteLine($"  Selected latest (last index run): {selectedLatestId}");
                if (!string.Equals(effectiveLatestId, selectedLatestId, StringComparison.Ordinal))
                    output.WriteLine($"  Note: reads with no --snapshot= will now resolve to the pinned snapshot, not the snapshot that the last index run selected.");
            }
        }
        finally
        {
            store.Close();
        }
    }
}

internal sealed record PinSnapshotResponse(
    string status, bool? cleared, string? pinned_snapshot_id, string? previous_pinned_snapshot_id,
    DateTime? pinned_at_utc, DateTime? built_at_utc, string? effective_latest_snapshot_id,
    string? selected_latest_snapshot_id, bool pin_active);
