using Lurp.Workspace;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lurp.Handlers;

internal static class ContextHandler
{
    // Keep ordinary capsule paths below the legacy Windows MAX_PATH boundary even
    // when the output directory itself is moderately nested.
    private const int MaxCapsuleFileNameLength = 128;

    public static void Run(string[] args, IOutputSink output)
    {
        var affectedProjects = GetRepeatableArgs(args, "--affected-project=");
        var (request, parseError) = ContextRequest.Parse(
            HandlerBootstrap.GetArgValue(args, "--symbol="),
            HandlerBootstrap.NormalizeDocumentPath(HandlerBootstrap.GetArgValue(args, "--file=")),
            HandlerBootstrap.GetArgValue(args, "--line="),
            HandlerBootstrap.GetArgValue(args, "--intent="),
            HandlerBootstrap.GetArgValue(args, "--content-budget="),
            HandlerBootstrap.GetArgValue(args, "--max-hops="),
            HandlerBootstrap.GetArgValue(args, "--scope="),
            affectedProjects.Count > 0 ? [.. affectedProjects] : null,
            args.Contains("--include-generated"),
            args.Contains("--completeness-detail"));
        if (parseError != null)
            HandlerBootstrap.Fail(parseError.FormatCli());

        var snapshotArg = HandlerBootstrap.GetArgValue(args, "--snapshot=");
        var outputMode = HandlerBootstrap.ParseOutputMode(args, allowJsonl: false);
        var quiet = HandlerBootstrap.IsQuiet(args);
        var outputDirArg = HandlerBootstrap.ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);

        HandlerBootstrap.WithStore(args, snapshotArg, (store, snapshotId) =>
        {
            var (binding, bindError) = request!.Bind(store, snapshotId);
            if (bindError != null)
                HandlerBootstrap.Fail(bindError.FormatCli());

            var lookup = new ContextLookup(snapshotId, binding!.ResolvedSymbolId, request.File, request.Line);
            var assemblyOptions = new ContextAssemblyOptions(
                request.Intent, request.ContentBudget, request.MaxHops, request.IncludeGenerated,
                request.Scope, request.AffectedProjects, request.CompletenessDetail, CapsuleDeliveryFormat.Indented);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, assemblyOptions, store, store, store);
            var measuredBytes = ContextCapsuleJson.Measure(capsule);
            if (measuredBytes > capsule.Budget)
                HandlerBootstrap.Fail($"ERROR: --content-budget: the mandatory capsule metadata is {measuredBytes} UTF-8 bytes, over the {capsule.Budget}-byte ceiling. Raise --content-budget.");

            HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output);

            WriteCapsuleOutput(capsule, assemblyOptions, outputDirArg, outputMode, quiet, output);
        }, output);
    }

    internal static bool TryParseIntent(string value, out ContextIntent intent)
    {
        switch (value.ToLowerInvariant())
        {
            case "inspect":
                intent = ContextIntent.Inspect;
                return true;
            case "modify":
                intent = ContextIntent.Modify;
                return true;
            case "diagnose":
                intent = ContextIntent.Diagnose;
                return true;
            default:
                intent = ContextIntent.Inspect;
                return false;
        }
    }

    private static void WriteCapsuleOutput(ContextCapsule capsule, ContextAssemblyOptions options, string outputDirArg,
        OutputMode outputMode, bool quiet, IOutputSink output)
    {
        var json = ContextCapsuleJson.Serialize(capsule, options.DeliveryFormat);
        var outputPath = GetCapsuleOutputPath(outputDirArg, capsule, options);
        // Unique per-write temp name: two concurrent capsule runs for the same
        // symbol must not overwrite each other's scratch file before the move.
        var tempPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, outputPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }

        // The capsule file is always written; only the stdout echo is optional. --quiet
        // exists because the default duplicates an 81 KB artifact into the caller's
        // context for no gain when the file path is all they needed.
        if (quiet)
        {
            output.WriteLine(outputPath);
            return;
        }

        if (outputMode == OutputMode.Summary)
        {
            WriteCapsuleSummary(capsule, outputPath, output);
            return;
        }

        output.WriteLine(json);
    }

    internal static string GetCapsuleOutputPath(string outputDirArg, ContextCapsule capsule, ContextAssemblyOptions options)
    {
        var anchor = capsule.Anchor;
        var symbolId = anchor.SymbolId;
        var requestKey = new
        {
            symbolId,
            snapshotId = anchor.SnapshotId,
            intent = anchor.Intent,
            contentBudget = capsule.Budget,
            maxHops = anchor.MaxHops,
            scope = options.Scope ?? anchor.Scope,
            affectedProjects = (options.AffectedProjects ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            includeGenerated = options.IncludeGenerated,
            completenessDetail = options.IncludeCompletenessDetail
        };
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(requestKey)))[..16];
        var safeName = string.Concat(symbolId.Select(c =>
            c is '|' or ':' or '/' or '\\' || Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c));
        var prefixLength = MaxCapsuleFileNameLength - "capsule-".Length - 1 - hash.Length - ".json".Length;
        if (safeName.Length > prefixLength)
            safeName = safeName[..prefixLength];
        var outputFileName = $"capsule-{safeName}-{hash}.json";

        return Path.Combine(Path.GetFullPath(outputDirArg), outputFileName);
    }

    private static void WriteCapsuleSummary(ContextCapsule capsule, string outputPath, IOutputSink output)
    {
        output.WriteLine($"capsule {capsule.Anchor.FullyQualifiedName} ({capsule.Anchor.Kind})");
        output.WriteLine($"  snapshot: {capsule.Anchor.SnapshotId}  intent: {capsule.Anchor.Intent}  maxHops: {capsule.Anchor.MaxHops}");
        output.WriteLine($"  content bytes:  {ContextCapsuleJson.Measure(capsule)}/{capsule.Budget}");
        output.WriteLine($"  truncated: {capsule.Truncated}");

        foreach (var name in ContextAssembler.SectionNames)
        {
            var count = name == "relevant_tests"
                ? capsule.RelevantTests.Count
                : ContextAssembler.GetSectionRowCount(capsule, name);
            output.WriteLine($"  {name,-28} {count}");
        }

        output.WriteLine($"  incoming_witness_paths: {capsule.IncomingPaths.Count}  outgoing_witness_paths: {capsule.OutgoingPaths.Count}  uncertainties: {capsule.Uncertainties.Sum(static group => group.Items.Count)}/{capsule.Uncertainties.Sum(static group => group.Count)}");

        foreach (var omitted in capsule.OmittedTiers)
        {
            var continuationTool = omitted.Reason switch
            {
                "budget_exhausted" or "summarized" => "lurp_query",
                "scan_capped" => "lurp_impact",
                _ => null
            };
            var recoverable = continuationTool != null
                              && ContextAssembler.MappedSectionNames.Contains(omitted.Category, StringComparer.Ordinal);
            var continuation = recoverable ? $" : continue with the section's continue_with {continuationTool} request" : string.Empty;
            output.WriteLine($"  omitted: {omitted.Category} ({omitted.Reason}){continuation}");
        }

        output.WriteLine($"  written: {outputPath}");
    }

    private static List<string> GetRepeatableArgs(string[] args, string prefix)
    {
        return [.. args.Where(arg => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(arg => arg[prefix.Length..])
            .Where(static value => !string.IsNullOrWhiteSpace(value))];
    }
}
