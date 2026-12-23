using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurp.PerfHarness;

internal static class Program
{
    private const int SchemaVersion = 2;
    private const string WorkMarkerFileName = ".lurp-perf-work";
    private const string WorkMarkerContent = "lurp-perf-harness 1.0.0\n";
    private const string FixtureMarkerFileName = ".lurp-perf-gen";
    private static readonly string[] VersionArgs = ["--version"];
    private static readonly string[] Directions = OperationNames.Directions;
    private static readonly int[] Depths = OperationNames.Depths;
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static int Main(string[] args)
    {
        HarnessOptions options;
        try
        {
            options = HarnessOptions.Parse(args);
        }
        catch (HarnessError ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            Console.Error.WriteLine(HarnessOptions.Usage);
            return 2;
        }

        try
        {
            return Execute(options);
        }
        catch (HarnessError ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: unexpected harness failure: " + ex);
            return 3;
        }
    }

    private static int Execute(HarnessOptions options)
    {
        if (options.Baseline != null)
            return BaselineEvaluator.Evaluate(options);

        if (options.Evaluate != null)
            return GateEvaluator.Evaluate(options);

        var startedAt = DateTime.UtcNow;
        var binaryRepo = PathTools.FindRepoRoot(AppContext.BaseDirectory);
        var workingRepo = PathTools.FindRepoRoot(Directory.GetCurrentDirectory());
        var repoRoot = binaryRepo ?? workingRepo;
        var workDir = Path.GetFullPath(options.Work);
        var outPath = Path.GetFullPath(options.Out);

        var pathError = PathTools.CheckOutsideRepo("--work", workDir, isFile: false, binaryRepo, workingRepo)
            ?? PathTools.CheckOutsideRepo("--out", outPath, isFile: true, binaryRepo, workingRepo);
        if (pathError != null)
            throw new HarnessError(pathError);
        if (PathTools.IsInside(outPath, workDir))
            throw new HarnessError($"--out '{outPath}' is inside --work '{workDir}'.");

        string solutionPath;
        string? fixtureRoot = null;
        JsonObject? fixtureManifest = null;
        AnchorSet? anchors = null;

        if (options.Fixture != null)
        {
            fixtureRoot = Path.GetFullPath(options.Fixture);
            if (PathTools.IsInside(fixtureRoot, workDir))
                throw new HarnessError($"--fixture '{fixtureRoot}' is inside --work '{workDir}'.");
            if (!Directory.Exists(fixtureRoot))
                throw new HarnessError($"--fixture '{fixtureRoot}' does not exist.");
            if (PathTools.IsInside(workDir, fixtureRoot))
                throw new HarnessError($"--work '{workDir}' is inside the fixture. Use scratch space outside the fixture.");
            if (!File.Exists(Path.Combine(fixtureRoot, FixtureMarkerFileName)))
                throw new HarnessError($"--fixture '{fixtureRoot}' has no {FixtureMarkerFileName} marker; edit operations run only against generated fixtures.");
            var manifestPath = Path.Combine(fixtureRoot, "perf-manifest.json");
            if (!File.Exists(manifestPath))
                throw new HarnessError($"--fixture '{fixtureRoot}' has no perf-manifest.json.");
            fixtureManifest = JsonTools.TryParseObject(File.ReadAllText(manifestPath))
                              ?? throw new HarnessError($"perf-manifest.json in '{fixtureRoot}' is not a JSON object.");
            var expectedDocuments = JsonTools.GetInt(fixtureManifest, "documents")
                ?? throw new HarnessError($"perf-manifest.json in '{fixtureRoot}' has no valid documents count.");
            var actualDocuments = Session.FixtureDocuments(fixtureRoot).Count();
            if (actualDocuments != expectedDocuments)
                throw new HarnessError($"--fixture '{fixtureRoot}' has {actualDocuments} source documents. The manifest lists {expectedDocuments}.");
            anchors = ReadAnchors(fixtureManifest, requireEditDocument: true);
            var solutions = Directory.GetFiles(fixtureRoot, "*.slnx");
            if (solutions.Length != 1)
                throw new HarnessError($"--fixture '{fixtureRoot}' must hold exactly one .slnx solution; found {solutions.Length}.");
            solutionPath = solutions[0];
        }
        else
        {
            solutionPath = Path.GetFullPath(options.Solution!);
            if (!File.Exists(solutionPath))
                throw new HarnessError($"--solution '{solutionPath}' does not exist.");
            var solutionDir = Path.GetDirectoryName(solutionPath);
            if (solutionDir != null && PathTools.IsInside(solutionDir, workDir))
                throw new HarnessError($"solution directory '{solutionDir}' is inside --work '{workDir}'.");
            if (solutionDir != null && PathTools.IsInside(workDir, solutionDir))
                throw new HarnessError($"--work '{workDir}' is inside the solution tree '{solutionDir}'.");
            if (options.AnchorsPath != null)
            {
                var anchorsPath = Path.GetFullPath(options.AnchorsPath);
                if (PathTools.IsInside(anchorsPath, workDir))
                    throw new HarnessError($"--anchors '{anchorsPath}' is inside --work '{workDir}'.");
                if (!File.Exists(anchorsPath))
                    throw new HarnessError($"--anchors '{anchorsPath}' does not exist.");
                var anchorsSource = JsonTools.TryParseObject(File.ReadAllText(anchorsPath))
                                    ?? throw new HarnessError($"anchors file '{anchorsPath}' is not a JSON object.");
                anchors = ReadAnchors(anchorsSource, requireEditDocument: false);
            }
        }

        var toolArgv = ResolveToolArgv(options, repoRoot);
        var toolVersion = ReadToolVersion(toolArgv);
        var (repoCommit, repoDirty) = ReadRepoState(repoRoot);
        var runnerImage = Environment.GetEnvironmentVariable("ImageVersion");
        var solutionCommit = fixtureRoot == null ? ReadHeadCommit(Path.GetDirectoryName(solutionPath)!) : null;

        Console.WriteLine($"lurp perf harness: tool = {string.Join(" ", toolArgv)}");
        Console.WriteLine($"lurp perf harness: {(fixtureRoot != null ? $"fixture = {fixtureRoot}" : $"solution = {solutionPath}")}");
        Console.WriteLine($"lurp perf harness: work = {workDir}  protocol = {options.Protocol}  runs = {options.Runs}  warmup = {options.Warmup}");

        SetupWorkDirectory(workDir, options.KeepWork);
        var runDir = Path.Combine(workDir, $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        Directory.CreateDirectory(runDir);
        var primaryDir = Path.Combine(runDir, "full-index", $"run-{options.Warmup + 1:D2}");

        var session = new Session(options, toolArgv, fixtureRoot ?? "", solutionPath, runDir, primaryDir, anchors);
        var operations = session.Operations;

        operations.Add(session.FullIndex());
        var primarySnapshot = session.GetLatestSnapshotId(primaryDir);
        if (primarySnapshot == null)
        {
            Console.Error.WriteLine($"ERROR: the full index left no readable snapshot in '{primaryDir}'; every dependent operation is skipped.");
            AddAllSkipped(operations, anchors, fixtureRoot != null, "the full index produced no readable snapshot");
            WriteOutput(outPath, options, toolArgv, toolVersion, repoCommit, repoDirty, runnerImage, solutionCommit, fixtureManifest, fixtureRoot, solutionPath, workDir, runDir, startedAt, operations);
            PrintSummary(operations);
            return 1;
        }

        session.CurrentSnapshot = primarySnapshot;
        var fullSnapshotPinned = TryPinSnapshot(toolArgv, primaryDir, primarySnapshot);

        if (anchors != null && !ResolveAnchors(session, toolArgv, primaryDir))
            return 2;

        operations.Add(session.Incremental(OperationNames.NoopIncremental, 0));

        if (fixtureRoot != null)
        {
            operations.Add(session.Incremental(OperationNames.IncrementalOneFile, 1));
            operations.Add(session.Incremental(OperationNames.IncrementalTwentyFiles, 20));
        }
        else
        {
            operations.Add(Skipped(OperationNames.IncrementalOneFile, null, SkipReasons.NeverEdits));
            operations.Add(Skipped(OperationNames.IncrementalTwentyFiles, null, SkipReasons.NeverEdits));
        }

        if (fullSnapshotPinned)
            TryClearPin(toolArgv, primaryDir);

        if (anchors == null)
        {
            AddAnchorSkipped(operations, SkipReasons.NoAnchorsPassAnchors);
        }
        else
        {
            foreach (var role in Session.AnchorRoles)
            {
                var fqn = session.AnchorFqn(role)!;
                foreach (var direction in Directions)
                {
                    foreach (var depth in Depths)
                    {
                        operations.Add(session.Read(
                            OperationNames.Impact(direction, depth, role),
                            ["--mode=impact", $"--symbol={fqn}", $"--direction={direction}", $"--max-depth={depth}", "--output=json", "--quiet", $"--output-dir={primaryDir}"],
                            role));
                    }
                }

                operations.Add(session.Read(
                    OperationNames.ContextDefault(role),
                    ["--mode=context", $"--symbol={fqn}", "--output=summary", "--quiet", $"--output-dir={primaryDir}"],
                    role));
                operations.Add(session.Read(
                    OperationNames.ContextMaxHops6(role),
                    ["--mode=context", $"--symbol={fqn}", "--max-hops=6", "--output=summary", "--quiet", $"--output-dir={primaryDir}"],
                    role));
            }
        }

        if (anchors == null)
        {
            AddMiddleReadSkips(operations, SkipReasons.NoAnchors);
        }
        else
        {
            var middleFqn = session.AnchorFqn("middle")!;
            var simpleName = middleFqn[(middleFqn.LastIndexOf('.') + 1)..];
            string[] readArgs = ["--quiet", $"--output-dir={primaryDir}"];
            string[] jsonArgs = ["--output=json", .. readArgs];
            string[] symbolMetadataArgs = ["--mode=get-symbol", $"--symbol={middleFqn}", "--view=metadata", "--quiet", $"--output-dir={primaryDir}"];
            var (document, line) = ReadMiddleAnchorLocation(toolArgv, symbolMetadataArgs, middleFqn);

            operations.Add(session.Read(OperationNames.Search, ["--mode=search", $"--query={simpleName}", .. jsonArgs]));
            operations.Add(session.Read(OperationNames.Grep, ["--mode=grep", $"--query={simpleName}", .. jsonArgs]));
            operations.Add(session.Read(OperationNames.SymbolMetadata, symbolMetadataArgs));
            operations.Add(session.Read(OperationNames.Outline, ["--mode=outline", $"--document={document}", .. jsonArgs]));
            operations.Add(session.Read(OperationNames.Navigate, ["--mode=navigate", $"--file={document}", $"--line={line.ToString(CultureInfo.InvariantCulture)}", .. readArgs]));
            operations.Add(session.Read(OperationNames.GetSymbol, ["--mode=get-symbol", $"--symbol={middleFqn}", "--view=metadata", .. readArgs]));
            operations.Add(session.Read(OperationNames.GetAnnotationsDocument, ["--mode=get-annotations", $"--document={document}", .. jsonArgs]));
            operations.Add(session.Read(OperationNames.GrepIgnoreCase, ["--mode=grep", $"--query={simpleName}", "--ignore-case", .. jsonArgs]));
        }

        if (fixtureRoot == null)
        {
            operations.Add(Skipped(OperationNames.Diff, null, SkipReasons.NeverEdits));
        }
        else
        {
            var latestSnapshot = session.GetLatestSnapshotId(primaryDir);
            if (latestSnapshot == null)
                operations.Add(Skipped(OperationNames.Diff, null, "no latest snapshot id available"));
            else
                operations.Add(session.Read(OperationNames.Diff,
                    ["--mode=diff", $"--from-snapshot={primarySnapshot}", $"--to-snapshot={latestSnapshot}", $"--output-dir={primaryDir}"],
                    checkOutput: Session.CheckDiffOutput));
        }

        if (anchors == null)
        {
            operations.Add(Skipped(OperationNames.FreshnessAutoUntouched, null, SkipReasons.NoAnchors));
            operations.Add(Skipped(OperationNames.FreshnessHashUntouched, null, SkipReasons.NoAnchors));
        }
        else
        {
            var middleFqn = session.AnchorFqn("middle")!;
            operations.Add(session.Freshness(OperationNames.FreshnessAutoUntouched, "auto", middleFqn, primaryDir));
            operations.Add(session.Freshness(OperationNames.FreshnessHashUntouched, "hash", middleFqn, primaryDir));
        }

        operations.Add(session.Read(OperationNames.DeadCandidates, ["--mode=dead-candidates", "--output=json", "--quiet", $"--output-dir={primaryDir}"]));
        operations.Add(session.McpStatus(OperationNames.McpStatusDefault, full: false));
        operations.Add(session.McpStatus(OperationNames.McpStatusFull, full: true));

        // Change the tree after all other reads. Add the new file after the mtime touch
        // to keep it out of the touched file selection.
        if (fixtureRoot == null)
        {
            operations.Add(Skipped(OperationNames.FreshnessAutoTouched, null, SkipReasons.NeverTouches));
            operations.Add(Skipped(OperationNames.FreshnessHashTouched, null, SkipReasons.NeverTouches));
            operations.Add(Skipped(OperationNames.FreshnessAutoNewFile, null, SkipReasons.NeverEdits));
        }
        else if (anchors == null)
        {
            operations.Add(Skipped(OperationNames.FreshnessAutoTouched, null, SkipReasons.NoAnchors));
            operations.Add(Skipped(OperationNames.FreshnessHashTouched, null, SkipReasons.NoAnchors));
            operations.Add(Skipped(OperationNames.FreshnessAutoNewFile, null, SkipReasons.NoAnchors));
        }
        else
        {
            var middleFqn = session.AnchorFqn("middle")!;
            session.FreshnessTouchedOps(middleFqn, primaryDir);
            session.FreshnessNewFile(middleFqn, primaryDir);
        }

        WriteOutput(outPath, options, toolArgv, toolVersion, repoCommit, repoDirty, runnerImage, solutionCommit, fixtureManifest, fixtureRoot, solutionPath, workDir, runDir, startedAt, operations);
        PrintSummary(operations);
        return session.AnyFailure ? 1 : 0;
    }

    private static bool ResolveAnchors(Session session, string[] toolArgv, string primaryDir)
    {
        foreach (var role in Session.AnchorRoles)
        {
            var fqn = session.AnchorFqn(role)!;
            var outcome = ProcessRunner.Run(
                Session.BuildArgv(toolArgv, ["--mode=get-symbol", $"--symbol={fqn}", "--view=metadata", "--quiet", $"--output-dir={primaryDir}"]),
                2 * 60 * 1000);
            if (outcome.ExitCode != 0 || outcome.TimedOut)
            {
                Console.Error.WriteLine($"ERROR: anchor '{role}' ({fqn}) did not resolve in '{primaryDir}' (exit {outcome.ExitCode}).");
                if (!string.IsNullOrWhiteSpace(outcome.Stderr))
                    Console.Error.WriteLine(outcome.Stderr.Trim());
                return false;
            }
        }

        Console.WriteLine($"anchors resolved: {string.Join(", ", Session.AnchorRoles.Select(role => $"{role}={session.AnchorFqn(role)}"))}");
        return true;
    }

    private static (string Document, int Line) ReadMiddleAnchorLocation(string[] toolArgv, string[] symbolMetadataArgs, string middleFqn)
    {
        var outcome = ProcessRunner.Run(Session.BuildArgv(toolArgv, symbolMetadataArgs), 2 * 60 * 1000);
        if (outcome.TimedOut)
            throw new HarnessError($"The location lookup for middle anchor '{middleFqn}' timed out.");
        if (outcome.ExitCode != 0)
            throw new HarnessError($"The location lookup for middle anchor '{middleFqn}' exited with code {outcome.ExitCode}. {outcome.Stderr.Trim()}");

        if (JsonTools.TryParseObject(outcome.Stdout)?["locations"] is JsonArray { Count: > 0 } locations
            && locations[0] is JsonObject location
            && JsonTools.GetString(location, "document_path") is { Length: > 0 } document
            && JsonTools.GetInt(location, "start_line") is int line && line > 0)
            return (document, line);

        throw new HarnessError($"The middle anchor '{middleFqn}' has no readable declaration location.");
    }

    private static bool TryPinSnapshot(string[] toolArgv, string primaryDir, string snapshotId)
    {
        var outcome = ProcessRunner.Run(
            Session.BuildArgv(toolArgv, ["--mode=pin-snapshot", $"--snapshot={snapshotId}", $"--output-dir={primaryDir}"]),
            2 * 60 * 1000);
        if (outcome.ExitCode == 0 && !outcome.TimedOut)
            return true;

        Console.WriteLine($"warning: could not pin the full-index snapshot; the diff operation may fail: {outcome.Stderr.Trim()}");
        return false;
    }

    private static void TryClearPin(string[] toolArgv, string primaryDir)
    {
        var outcome = ProcessRunner.Run(
            Session.BuildArgv(toolArgv, ["--mode=pin-snapshot", "--clear", $"--output-dir={primaryDir}"]),
            2 * 60 * 1000);
        if (outcome.ExitCode != 0 || outcome.TimedOut)
            Console.WriteLine($"warning: could not clear the snapshot pin: {outcome.Stderr.Trim()}");
    }

    private static void AddAnchorSkipped(List<OperationRecord> operations, string reason)
    {
        foreach (var role in Session.AnchorRoles)
        {
            foreach (var direction in Directions)
            {
                foreach (var depth in Depths)
                    operations.Add(Skipped(OperationNames.Impact(direction, depth, role), role, reason));
            }

            operations.Add(Skipped(OperationNames.ContextDefault(role), role, reason));
            operations.Add(Skipped(OperationNames.ContextMaxHops6(role), role, reason));
        }
    }

    private static void AddMiddleReadSkips(List<OperationRecord> operations, string reason)
    {
        foreach (var name in OperationNames.MiddleReads)
            operations.Add(Skipped(name, null, reason));
    }

    private static void AddAllSkipped(List<OperationRecord> operations, AnchorSet? anchors, bool fixturePresent, string reason)
    {
        operations.Add(Skipped(OperationNames.NoopIncremental, null, reason));
        var editReason = fixturePresent ? reason : SkipReasons.NeverEdits;
        operations.Add(Skipped(OperationNames.IncrementalOneFile, null, editReason));
        operations.Add(Skipped(OperationNames.IncrementalTwentyFiles, null, editReason));
        AddAnchorSkipped(operations, anchors == null ? SkipReasons.NoAnchorsPassAnchors : reason);
        AddMiddleReadSkips(operations, anchors == null ? SkipReasons.NoAnchors : reason);
        operations.Add(Skipped(OperationNames.Diff, null, editReason));
        operations.Add(Skipped(OperationNames.FreshnessAutoUntouched, null, anchors == null ? SkipReasons.NoAnchors : reason));
        operations.Add(Skipped(OperationNames.FreshnessHashUntouched, null, anchors == null ? SkipReasons.NoAnchors : reason));
        operations.Add(Skipped(OperationNames.FreshnessAutoTouched, null, fixturePresent ? reason : SkipReasons.NeverTouches));
        operations.Add(Skipped(OperationNames.FreshnessHashTouched, null, fixturePresent ? reason : SkipReasons.NeverTouches));
        operations.Add(Skipped(OperationNames.FreshnessAutoNewFile, null, editReason));
        operations.Add(Skipped(OperationNames.DeadCandidates, null, reason));
        operations.Add(Skipped(OperationNames.McpStatusDefault, null, reason));
        operations.Add(Skipped(OperationNames.McpStatusFull, null, reason));
    }

    private static OperationRecord Skipped(string name, string? anchor, string reason)
        => new() { Name = name, Anchor = anchor, Skipped = true, SkipReason = reason };

    private static void SetupWorkDirectory(string workDir, bool keepWork)
    {
        Directory.CreateDirectory(workDir);
        var markerPath = Path.Combine(workDir, WorkMarkerFileName);
        if (Directory.EnumerateFileSystemEntries(workDir).Any())
        {
            if (!File.Exists(markerPath))
                throw new HarnessError($"--work '{workDir}' is not empty and has no {WorkMarkerFileName} marker. Point --work at a fresh or harness-owned directory.");
            var markerText = File.ReadAllText(markerPath);
            if (!markerText.StartsWith("lurp-perf-harness", StringComparison.Ordinal))
                throw new HarnessError($"{markerPath} was not written by this harness. Point --work at a fresh or harness-owned directory.");
        }

        File.WriteAllText(markerPath, WorkMarkerContent, new UTF8Encoding(false));
        if (keepWork)
            return;

        foreach (var dir in Directory.GetDirectories(workDir, "run-*"))
        {
            Directory.Delete(dir, recursive: true);
            Console.WriteLine($"cleaned previous run directory: {dir}");
        }
    }

    private static string[] ResolveToolArgv(HarnessOptions options, string? repoRoot)
    {
        if (!string.IsNullOrWhiteSpace(options.LurpCmd))
            return ProcessRunner.SplitCommandLine(options.LurpCmd);
        var envCmd = Environment.GetEnvironmentVariable("LURP_CMD");
        if (!string.IsNullOrWhiteSpace(envCmd))
            return ProcessRunner.SplitCommandLine(envCmd);
        if (repoRoot == null)
            throw new HarnessError("cannot locate the Lurp repo root (Lurp.slnx) for the default tool command; pass --lurp-cmd or set LURP_CMD.");
        var dll = Path.Combine(repoRoot, "src", "bin", "Release", "net10.0", "Lurp.dll");
        if (!File.Exists(dll))
            throw new HarnessError($"the default tool '{dll}' does not exist; build src in Release or pass --lurp-cmd.");
        return ["dotnet", dll];
    }

    private static string ReadToolVersion(string[] toolArgv)
    {
        var outcome = ProcessRunner.Run(Session.BuildArgv(toolArgv, VersionArgs), 2 * 60 * 1000);
        if (outcome.ExitCode != 0 || outcome.TimedOut)
            throw new HarnessError($"'{string.Join(" ", toolArgv)} --version' exited {outcome.ExitCode}: {outcome.Stderr.Trim()}");
        var lines = outcome.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[0] : "";
    }

    internal static (string? Commit, bool? Dirty) ReadRepoState(string? repoRoot)
    {
        if (repoRoot == null)
            return (null, null);

        var log = ProcessRunner.Run(["git", "-C", repoRoot, "log", "--oneline", "-1"], 60 * 1000);
        string? commit = null;
        if (log.ExitCode == 0 && !log.TimedOut)
        {
            var fields = log.Stdout.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 0)
                commit = fields[0];
        }

        var status = ProcessRunner.Run(["git", "-C", repoRoot, "status", "--short", "--untracked-files=no"], 60 * 1000);
        bool? dirty = status.ExitCode == 0 && !status.TimedOut ? status.Stdout.Trim().Length > 0 : null;
        return (commit, dirty);
    }

    private static string? ReadHeadCommit(string directory)
    {
        var head = ProcessRunner.Run(["git", "-C", directory, "rev-parse", "HEAD"], 60 * 1000);
        return head.ExitCode == 0 && !head.TimedOut ? head.Stdout.Trim() : null;
    }

    private static AnchorSet ReadAnchors(JsonObject source, bool requireEditDocument)
    {
        var anchors = source["anchors"] as JsonObject ?? source;
        var upstream = JsonTools.GetString(anchors, "upstream_wide");
        var downstream = JsonTools.GetString(anchors, "downstream_wide");
        var middle = JsonTools.GetString(anchors, "middle");
        if (string.IsNullOrWhiteSpace(upstream) || string.IsNullOrWhiteSpace(downstream) || string.IsNullOrWhiteSpace(middle))
            throw new HarnessError("no usable 'anchors' object: upstream_wide, downstream_wide and middle are required. Regenerate the fixture with the current scripts/perf/gen, or pass --anchors for --solution runs.");
        var editDocument = JsonTools.GetString(anchors, "edit_document");
        if (requireEditDocument && string.IsNullOrWhiteSpace(editDocument))
            throw new HarnessError("the fixture anchors lack edit_document; regenerate it with the current scripts/perf/gen.");
        return new AnchorSet(upstream, downstream, middle, editDocument);
    }

    internal static void WriteOutput(
        string outPath,
        HarnessOptions options,
        string[] toolArgv,
        string toolVersion,
        string? repoCommit,
        bool? repoDirty,
        string? runnerImage,
        string? solutionCommit,
        JsonObject? fixtureManifest,
        string? fixtureRoot,
        string solutionPath,
        string workDir,
        string runDir,
        DateTime startedAt,
        IReadOnlyList<OperationRecord> operations)
    {
        if (fixtureManifest != null && fixtureRoot != null)
            fixtureManifest["path"] = fixtureRoot;

        var root = new JsonObject
        {
            ["schema_version"] = SchemaVersion,
            ["tool_cmd"] = string.Join(" ", toolArgv),
            ["tool_version"] = toolVersion,
            ["repo_commit"] = repoCommit,
            ["repo_dirty"] = repoDirty,
            ["os"] = RuntimeInformation.OSDescription,
            ["runner_image"] = runnerImage,
            ["runner_os"] = Environment.GetEnvironmentVariable("ImageOS"),
            ["solution_commit"] = solutionCommit,
            ["fixture"] = fixtureManifest,
            ["solution"] = fixtureManifest == null ? solutionPath : null,
            ["work_dir"] = workDir,
            ["run_dir"] = runDir,
            ["started_at_utc"] = startedAt.ToString("O", CultureInfo.InvariantCulture),
            ["finished_at_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["protocol"] = options.Protocol,
            ["runs"] = options.Runs,
            ["warmup"] = options.Warmup,
            ["keep_work"] = options.KeepWork,
            ["operations"] = BuildOperationsJson(operations)
        };

        var parent = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(outPath, root.ToJsonString(IndentedJson), new UTF8Encoding(false));
        Console.WriteLine($"result JSON written: {outPath}");
    }

    private static JsonArray BuildOperationsJson(IReadOnlyList<OperationRecord> operations)
    {
        var array = new JsonArray();
        foreach (var op in operations)
        {
            var runs = new JsonArray();
            foreach (var run in op.Runs)
            {
                // peak_working_set_mb is derived for display and old readers. The gates use
                // peak_working_set_bytes, which keeps the polled value exact.
                runs.Add(JsonSerializer.SerializeToNode(new
                {
                    wall_ms = run.WallMs,
                    peak_working_set_bytes = run.PeakWorkingSetBytes,
                    peak_working_set_mb = ResultFile.CeilingMiB(run.PeakWorkingSetBytes),
                    exit_code = run.ExitCode,
                    db_bytes = run.DbBytes,
                    db_delta_bytes = run.DbDeltaBytes,
                    timings_total_ms = run.TimingsTotalMs,
                    timings_steps = run.TimingsSteps,
                    metric_peak_working_set_bytes = run.MetricPeakWorkingSetBytes,
                    metric_peak_working_set_exact = run.MetricPeakWorkingSetExact,
                    peak_cross_check = run.PeakCrossCheck,
                    error = run.Error
                }));
            }

            var summary = Summarize(op.Runs);
            object? median = summary == null
                ? null
                : new
                {
                    wall_ms = summary.MedianWallMs,
                    peak_working_set_bytes = summary.MedianPeakBytes,
                    peak_working_set_mb = ResultFile.CeilingMiB(summary.MedianPeakBytes)
                };
            object? max = summary == null
                ? null
                : new
                {
                    wall_ms = summary.MaxWallMs,
                    peak_working_set_bytes = summary.MaxPeakBytes,
                    peak_working_set_mb = ResultFile.CeilingMiB(summary.MaxPeakBytes)
                };
            array.Add(JsonSerializer.SerializeToNode(new
            {
                name = op.Name,
                anchor = op.Anchor,
                skipped = op.Skipped,
                skip_reason = op.SkipReason,
                failed = op.Failed,
                failure = op.Failure,
                server_exit_code = op.ServerExitCode,
                touched_files = op.TouchedFiles,
                freshness_state = op.FreshnessState,
                freshness_changed_document_count = op.FreshnessChangedDocumentCount,
                runs,
                median,
                max
            }));
        }

        return array;
    }

    private static void PrintSummary(IReadOnlyList<OperationRecord> operations)
    {
        Console.WriteLine();
        Console.WriteLine("| operation | anchor | runs | median wall_ms | max wall_ms | median peak MiB | max peak MiB | status |");
        Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---|");
        foreach (var op in operations)
        {
            if (op.Skipped)
            {
                Console.WriteLine($"| {op.Name} | {op.Anchor ?? ""} | 0 |  |  |  |  | skipped: {op.SkipReason} |");
                continue;
            }

            var summary = Summarize(op.Runs);
            var status = op.Failed ? "FAILED" : "ok";
            if (summary == null)
            {
                Console.WriteLine($"| {op.Name} | {op.Anchor ?? ""} | 0 |  |  |  |  | {status} (no measured runs) |");
                continue;
            }

            var medianWall = summary.MedianWallMs.ToString("F0", CultureInfo.InvariantCulture);
            var medianPeak = ResultFile.FormatPeak(ResultFile.PeakMeasurement.ExactBytes(summary.MedianPeakBytes));
            var maxPeak = ResultFile.FormatPeak(ResultFile.PeakMeasurement.ExactBytes(summary.MaxPeakBytes));
            Console.WriteLine($"| {op.Name} | {op.Anchor ?? ""} | {op.Runs.Count} | {medianWall} | {summary.MaxWallMs} | {medianPeak} | {maxPeak} | {status} |");
        }

        Console.WriteLine();
        Console.WriteLine("| index run | polled peak MiB | step-1 metric peak MiB | cross-check |");
        Console.WriteLine("|---|---:|---:|---|");
        foreach (var op in operations)
        {
            for (var i = 0; i < op.Runs.Count; i++)
            {
                var run = op.Runs[i];
                if (run.PeakCrossCheck == null)
                    continue;
                var metric = run.MetricPeakWorkingSetBytes is { } metricBytes
                    ? ResultFile.FormatPeak(new ResultFile.PeakMeasurement(metricBytes, run.MetricPeakWorkingSetExact == true))
                    : "";
                var polled = ResultFile.FormatPeak(ResultFile.PeakMeasurement.ExactBytes(run.PeakWorkingSetBytes));
                Console.WriteLine($"| {op.Name}#{i + 1} | {polled} | {metric} | {run.PeakCrossCheck} |");
            }
        }
    }

    private static Summary? Summarize(List<RunRecord> runs)
    {
        if (runs.Count == 0)
            return null;
        return new Summary(
            ResultFile.Median(runs.Select(run => (double)run.WallMs)),
            runs.Max(run => run.WallMs),
            ResultFile.Median(runs.Select(run => (double)run.PeakWorkingSetBytes)),
            runs.Max(run => run.PeakWorkingSetBytes));
    }

    private sealed record Summary(double MedianWallMs, long MaxWallMs, double MedianPeakBytes, long MaxPeakBytes);
}
