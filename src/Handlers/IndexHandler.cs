using Lurp.Adapters;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal static class IndexHandler
{
    public static async Task Run(string[] args, IOutputSink output, CancellationToken cancellationToken = default)
    {
        var withAnalyzers = args.Contains("--with-analyzers");
        var explicitSkipAnalyzers = args.Contains("--skip-analyzers");
        if (withAnalyzers && explicitSkipAnalyzers)
            HandlerBootstrap.Fail("ERROR: --with-analyzers cannot be combined with --skip-analyzers.");
        var skipAnalyzers = !withAnalyzers;

        var solutionPathArg = HandlerBootstrap.GetArgValue(args, "--solution=")
                              ?? Environment.GetEnvironmentVariable("LURP_SOLUTION_PATH");
        if (string.IsNullOrEmpty(solutionPathArg) || !File.Exists(solutionPathArg)) HandlerBootstrap.Fail("ERROR: --solution=path or LURP_SOLUTION_PATH is required and must point to an existing .sln or .slnx file.");

        var outputDirArg = HandlerBootstrap.ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);

        var outputDir = Path.GetFullPath(outputDirArg);
        var dbPath = Path.Combine(outputDir, "index.db");

        var solutionLockKey = IndexRunLock.NormalizeKey(Path.GetFullPath(solutionPathArg));
        using var solutionLock = IndexRunLock.TryAcquire(solutionLockKey);
        if (solutionLock == null)
            HandlerBootstrap.Fail($"ERROR: another Lurp index run is using solution {Path.GetFullPath(solutionPathArg)}");

        using var databaseLock = IndexRunLock.TryAcquireDatabase(dbPath);
        if (databaseLock == null)
            HandlerBootstrap.Fail($"ERROR: another Lurp index run is using database {dbPath}");

        Directory.CreateDirectory(outputDir);
        var jsonExportPath = HandlerBootstrap.GetArgValue(args, "--output-json=");

        var skipAdapters = args.Where(a => a.StartsWith("--skip-adapter=", StringComparison.Ordinal))
            .Select(a => a.Split('=', 2)[1])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (skipAdapters.Count > 0)
        {
            var knownNames = new HashSet<string>(AdapterRegistry.Names, StringComparer.OrdinalIgnoreCase);
            foreach (var name in skipAdapters.Where(name => !knownNames.Contains(name)))
                output.WriteLine($"WARNING: Unknown adapter name '{name}'. Valid names: {string.Join(", ", knownNames)}");
            output.WriteLine($"Skipping adapters: {string.Join(", ", skipAdapters)}");
        }

        var strategyArg = HandlerBootstrap.GetArgValue(args, "--strategy=");
        if (strategyArg != null)
        {
            var strategy = strategyArg.ToLowerInvariant();
            if (!IndexRunner.Strategies.Contains(strategy, StringComparer.Ordinal)) HandlerBootstrap.Fail("ERROR: --strategy must be 'incremental' or 'full'.");
        }

        var verbose = args.Contains("--verbose");
        var skipDiff = args.Contains("--skip-diff");
        var force = args.Contains("--force");

        output.WriteLine($"Solution: {solutionPathArg}");
        output.WriteLine($"Output DB: {dbPath}");
        if (jsonExportPath != null)
            output.WriteLine($"JSON export: {jsonExportPath}");
        if (!skipAnalyzers)
            output.WriteLine("Running analyzer diagnostics (--with-analyzers).");
        output.WriteLine();

        var store = HandlerBootstrap.OpenStoreUnchecked(dbPath);
        try
        {
            try
            {
                store.RunMigrations();
            }
            catch (NewerSchemaException ex)
            {
                HandlerBootstrap.Fail("ERROR: " + ex.Message);
            }

            var selectedId = await IndexRunner.RunAsync(store, solutionPathArg, skipAdapters, strategyArg,
                verbose, output, skipDiff, force, skipAnalyzers, cancellationToken);
            if (jsonExportPath is not null)
            {
                var snapshot = store.LoadSnapshot(selectedId)
                    ?? throw new InvalidOperationException($"Could not load selected snapshot '{selectedId}' for JSON export.");
                try
                {
                    SnapshotManifest.FromStorageManifest(snapshot).ExportJson(jsonExportPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    HandlerBootstrap.Fail($"ERROR: Could not export snapshot manifest. {ex.Message}");
                }
            }
        }
        finally
        {
            store.Close();
        }
    }
}