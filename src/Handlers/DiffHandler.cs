using Lurp.Workspace;
using System.Text.Json;

namespace Lurp.Handlers;

internal static class DiffHandler
{
    public static void Run(string[] args, IOutputSink output)
    {
        var outputDirArg = HandlerBootstrap.ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);

        var dbPath = HandlerBootstrap.ResolveDbPath(outputDirArg);

        var fromSnapshot = HandlerBootstrap.GetArgValue(args, "--from-snapshot=");
        var toSnapshot = HandlerBootstrap.GetArgValue(args, "--to-snapshot=");
        if (string.IsNullOrEmpty(fromSnapshot) || string.IsNullOrEmpty(toSnapshot)) HandlerBootstrap.Fail("ERROR: --from-snapshot=<id> and --to-snapshot=<id> are required for --mode=diff.");

        var store = HandlerBootstrap.OpenStore(dbPath);

        try
        {
            HandlerBootstrap.RequireSnapshotExists(store, fromSnapshot!);
            HandlerBootstrap.RequireSnapshotExists(store, toSnapshot!);

            var differ = new SemanticDiffer(store, store, store);
            var (changes, skippedComparisons) = differ.ComputeDiff(fromSnapshot, toSnapshot);

            var json = JsonSerializer.Serialize(new
            {
                from_snapshot = fromSnapshot,
                to_snapshot = toSnapshot,
                page = PageEnvelope.Offset(changes.Count, changes.Count, 0, null, null),
                skipped_comparisons = skippedComparisons,
                changes = changes.Select(c => new
                {
                    change_id = c.ChangeId,
                    change_type = c.ChangeType,
                    symbol_id = c.SymbolId,
                    detail = c.DetailJson != null ? JsonSerializer.Deserialize<object>(c.DetailJson) : null,
                    created_at_utc = c.CreatedAtUtc
                })
            }, HandlerBootstrap.IndentedJson);
            output.WriteLine(json);
        }
        finally
        {
            store.Close();
        }
    }
}