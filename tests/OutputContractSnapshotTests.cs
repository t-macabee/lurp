using System.Globalization;
using System.Text.Json;
using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

/// <summary>
///     Output-contract snapshot test (code review F6 step 1). Runs every CLI mode
///     (JSON, JSONL, and raw-source text) against the CallShapes fixture, reduces
///     each payload to a sorted list of "path: type" lines, and compares with the
///     committed snapshot. A later change to any output field, type, or shape shows
///     as a reviewed diff. The snapshot starts empty; the first run writes the
///     .actual file and fails with instructions.
/// </summary>
[Trait("Category", "Slow")]
public sealed class OutputContractSnapshotTests(OutputContractFixture fixture) : IClassFixture<OutputContractFixture>
{

    // Known data maps, by full path: objects whose keys are data values (document
    // paths, project names), not schema fields. Under a map path every key is
    // recorded as "{*}", so the values never become part of the contract. An object
    // that is not listed here must have keys matching ^[a-z][a-z0-9_]*$; a key that
    // does not is collected as a violation instead of being descended into (T6).
    // A new entry needs a model type that is a dictionary; a key violation alone is
    // not a reason to add one (R10).
    private static readonly HashSet<string> MapPaths = new(StringComparer.Ordinal)
    {
        // SnapshotManifest.CompilationOptionsFingerprints: keys are project names ("Core", "App").
        "$.compilation_options_fingerprints",
        // SnapshotManifest.AssemblyNames: keys are project names.
        "$.assembly_names",
        // SnapshotManifest.InternalsVisibleTo: keys are project names.
        "$.internals_visible_to",
        // SnapshotCompleteness.ActiveTfms: keys are target framework monikers ("net8.0").
        "$.completeness.active_tfms",
        // SnapshotManifest.DocumentVersions: keys are document paths ("App/ShapeCallers.cs").
        "$.document_versions",
        // SnapshotManifest.MetadataReferenceIdentities: keys are project names.
        "$.metadata_reference_identities",
        // SnapshotManifest.ProjectDocuments: keys are project names.
        "$.project_documents",
        // SnapshotManifest.ProjectGraph: keys are project names.
        "$.project_graph",
        // SnapshotManifest.TargetFrameworks: keys are project names.
        "$.target_frameworks",
        // The status payload nests the manifest one level deeper, under "$.manifest".
        // SnapshotManifest.CompilationOptionsFingerprints: keys are project names.
        "$.manifest.compilation_options_fingerprints",
        // SnapshotCompleteness.ActiveTfms: keys are target framework monikers.
        "$.manifest.completeness.active_tfms",
        // SnapshotManifestJson.Render metadata_reference_counts (--detail=references off): keys are project names.
        "$.manifest.metadata_reference_counts",
        // SnapshotManifest.ProjectDocuments: keys are project names.
        "$.manifest.project_documents",
        // SnapshotManifestJson.Render project_document_counts (--detail=documents off): keys are project names.
        "$.manifest.project_document_counts",
        // SnapshotManifest.AssemblyNames: keys are project names.
        "$.manifest.assembly_names",
        // SnapshotManifest.InternalsVisibleTo: keys are project names.
        "$.manifest.internals_visible_to",
        // SnapshotManifest.ProjectGraph: keys are project names.
        "$.manifest.project_graph",
        // SnapshotManifest.TargetFrameworks: keys are project names.
        "$.manifest.target_frameworks",
        // StatusHandler --detail=documents: SnapshotManifest.DocumentVersions, keys are document paths.
        "$.manifest.document_versions",
        // StatusHandler --detail=references: SnapshotManifest.MetadataReferenceIdentities, keys are project names.
        "$.manifest.metadata_reference_identities"
    };

    private readonly HashSet<string> coveredModes = new(StringComparer.Ordinal);

    // Modes that are deliberately never run through RunMode, with the reason (T10). Every
    // Program.ModeRegistry name must be in coveredModes or here. A mode in both sets is a
    // problem: an excluded mode that was run means the exclusion is stale (R8). Only
    // `serve` is excluded; get-source is covered as a text surface.
    private static readonly Dictionary<string, string> ExcludedModes = new(StringComparer.Ordinal)
    {
        ["serve"] = "MCP stdio transport; MCP surface is governed by CliMcpContractSnapshotTests and tests/Mcp/."
    };

    // Key-pattern violations collected while walking every payload (T6). The test
    // reports all of them at once.
    private readonly List<string> keyViolations = new();

    // One accumulator for every payload (T5): surface -> path -> set of types.
    // Every run of the same surface unions its shapes here, so a surface that is
    // exercised twice (for example pin-snapshot) cannot emit duplicate paths.
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> surfaceShapes = new(StringComparer.Ordinal);

    [Fact]
    public async Task OutputContract_MatchesSnapshot()
    {
        // --- index export (surface: cli:index:export) ---
        // index runs inside the fixture, through the same ModeRegistry + CliFlagValidation
        // path every other mode uses (fixture.IndexModeRan). Record it here, beside the
        // export surface it produced, and only once that surface was captured.
        ExtractJsonShape("cli:index:export", ReadFile(fixture.ExportAPath));
        if (fixture.IndexModeRan && surfaceShapes.ContainsKey("cli:index:export"))
            coveredModes.Add("index");

        // --- write modes, in the order the reads depend on them ---
        // annotate twice; each annotation_id is read from that call's JSON stdout,
        // never from the store. "retract-cli" is retracted below, and "keep" stays attached.
        var annotationIds = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var value in new[] { "keep", "retract-cli" })
            annotationIds[value] = await Annotate(value);

        await Annotate("get-symbol-target", fixture.CallerSymbolId);
        await Annotate("constraint-on-caller", fixture.CallerSymbolId, "constraint");

        // get-annotations while both annotations exist.
        ExtractJsonShape("cli:get-annotations:json",
            await RunMode("get-annotations", $"--symbol={fixture.MethodGroupSymbolId}", "--output=json"));
        ExtractJsonlShape("get-annotations",
            await RunMode("get-annotations", $"--symbol={fixture.MethodGroupSymbolId}", "--output=jsonl"));

        ExtractJsonShape("cli:retract-annotation:json",
            await RunMode("retract-annotation", $"--annotation-id={annotationIds["retract-cli"]}"));

        // pin-snapshot: set then clear. --json and --output=json are an alias pair. pin-snapshot
        // changes state, so each spelling runs a full set/clear cycle from the same unpinned
        // state; otherwise previous_pinned_snapshot_id differs between the two spellings.
        var setJson = await RunMode("pin-snapshot", $"--snapshot={fixture.SnapshotB}", "--json");
        var clearJson = await RunMode("pin-snapshot", "--clear", "--json");
        var setOutput = await RunMode("pin-snapshot", $"--snapshot={fixture.SnapshotB}", "--output=json");
        var clearOutput = await RunMode("pin-snapshot", "--clear", "--output=json");
        ExtractJsonAliasPair("cli:pin-snapshot:json", setJson, setOutput);
        ExtractJsonAliasPair("cli:pin-snapshot:json", clearJson, clearOutput);

        // A second pin replaces the first, so previous_pinned_snapshot_id is a string here.
        await RunMode("pin-snapshot", $"--snapshot={fixture.SnapshotA}", "--json");
        ExtractJsonShape("cli:pin-snapshot:json",
            await RunMode("pin-snapshot", $"--snapshot={fixture.SnapshotB}", "--json"));
        await RunMode("pin-snapshot", "--clear", "--json");

        // --- read modes ---
        // get-source prints raw text, not JSON (T4).
        ExtractTextSurface("cli:get-source:text",
            await RunMode("get-source", $"--document={fixture.DocPath}"));

        ExtractJsonShape("cli:outline:json",
            await RunMode("outline", $"--document={fixture.DocPath}", "--output=json"));

        // get-symbol has no --output= flag; --view= selects the payload. metadata is JSON;
        // the other five views print raw source, so each records a text surface. A type
        // symbol's parent is its namespace (no source), so containing-type uses the member
        // symbol; surrounding uses the type symbol (T7).
        ExtractJsonShape("cli:get-symbol:json",
            await RunMode("get-symbol", $"--symbol={fixture.CallerSymbolId}", "--view=metadata"));
        ExtractTextSurface("cli:get-symbol:signature:text",
            await RunMode("get-symbol", $"--symbol={fixture.CallerSymbolId}", "--view=signature"));
        ExtractTextSurface("cli:get-symbol:body:text",
            await RunMode("get-symbol", $"--symbol={fixture.CallerSymbolId}", "--view=body"));
        ExtractTextSurface("cli:get-symbol:declaration:text",
            await RunMode("get-symbol", $"--symbol={fixture.CallerSymbolId}", "--view=declaration"));
        ExtractTextSurface("cli:get-symbol:containing-type:text",
            await RunMode("get-symbol", $"--symbol={fixture.CallerSymbolId}", "--view=containing-type"));
        ExtractTextSurface("cli:get-symbol:surrounding:text",
            await RunMode("get-symbol", $"--symbol={fixture.TypeSymbolId}", "--view=surrounding"));

        // Search exercises each --type= value in JSON and JSONL.
        foreach (var type in new[] { "all", "source", "symbol" })
        {
            ExtractJsonShape("cli:search:json",
                await RunMode("search", "--query=CoreApi", $"--type={type}", "--output=json"));
            ExtractJsonlShape("search",
                await RunMode("search", "--query=CoreApi", $"--type={type}", "--output=jsonl"));
        }

        // Type anchor (T11): a named type's metadata carries base_type, interfaces,
        // is_record and type_kind, which a method anchor does not.
        ExtractJsonShape("cli:get-symbol:json",
            await RunMode("get-symbol", $"--symbol={fixture.ContractImplSymbolId}", "--view=metadata"));
        ExtractJsonShape("cli:get-symbol:json",
            await RunMode("get-symbol", $"--symbol={fixture.ExternalMemberImplSymbolId}", "--view=metadata"));

        ExtractJsonShape("cli:navigate:json",
            await RunMode("navigate", $"--file={fixture.NavDocPath}", $"--line={fixture.NavLine}"));

        ExtractJsonShape("cli:diff:json",
            await RunMode("diff", $"--from-snapshot={fixture.SnapshotA}", $"--to-snapshot={fixture.SnapshotB}"));

        // Impact runs on DiffSymbolId with --direction=upstream: DiffSymbolId is new in
        // snapshot B, so it has a persisted semantic change, and upstream reaches
        // OutputContractCaller, so symbols and groups stay filled.
        ExtractJsonShape("cli:impact:json",
            await RunMode("impact", $"--symbol={fixture.DiffSymbolId}", "--direction=upstream", "--output=json"));
        ExtractJsonShape("cli:impact:json",
            await RunMode("impact", $"--symbol={fixture.DiffSymbolId}", "--direction=upstream", "--include-groups", "--output=json"));
        ExtractJsonShape("cli:impact:json:implementers",
            await RunMode("impact", $"--symbol={fixture.ContractSymbolId}", "--direction=upstream", "--output=json"));

        ExtractJsonShape("cli:query:json",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--output=json"));
        ExtractJsonShape("cli:query:external:json",
            await RunMode("query", "--symbol=T:System.IDisposable", "--output=json"));
        ExtractJsonShape("cli:query:selection:json",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--direction=incoming", "--limit=5", "--output=json"));
        ExtractJsonShape("cli:query:groups:json",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--direction=incoming", "--group-by=project,dispatch_route", "--limit=5", "--output=json"));
        ExtractJsonShape("cli:query:evidence:json",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--direction=incoming", "--evidence=member_body", "--limit=5", "--output=json"));

        // context: a capsule for each anchor.
        // JSONL is not supported for context.
        foreach (var anchor in fixture.AnchorSymbolIds)
            ExtractJsonShape("cli:context:json",
                await RunMode("context", $"--symbol={anchor}", "--affected-project=CallShapes.App", "--output=json"),
                "capsule");

        // A capsule that a limit cuts: one hop fills truncation_reason, a small content
        // budget fills omitted_tiers_budget_exhausted. The default limits cut nothing here.
        ExtractJsonShape("cli:context:json",
            await RunMode("context", $"--symbol={fixture.CallerSymbolId}", "--max-hops=1", "--output=json"),
            "capsule");
        ExtractJsonShape("cli:context:json",
            await RunMode("context", $"--symbol={fixture.TypeSymbolId}", "--content-budget=6000", "--output=json"),
            "capsule");
        ExtractJsonShape("cli:context:json",
            await RunMode("context", $"--file={fixture.NavDocPath}", "--line=9999", "--output=json"),
            "capsule");

        ExtractJsonShape("cli:diagnostics:json",
            await RunMode("diagnostics", $"--document={fixture.DocPath}", "--output=json"));

        ExtractJsonShape("cli:grep:json",
            await RunMode("grep", "--query=CoreApi.", "--output=json"));

        ExtractJsonShape("cli:dead-candidates:json",
            await RunMode("dead-candidates", "--output=json"));

        // --- read modes: the remaining JSONL variants (T8) ---
        ExtractJsonlShape("impact",
            await RunMode("impact", $"--symbol={fixture.DiffSymbolId}", "--direction=upstream", "--output=jsonl"));
        ExtractJsonlShape("impact",
            await RunMode("impact", $"--symbol={fixture.DiffSymbolId}", "--direction=upstream", "--include-groups", "--output=jsonl"));
        ExtractJsonlShape("impact",
            await RunMode("impact", $"--symbol={fixture.ContractSymbolId}", "--direction=upstream", "--output=jsonl"), "implementers");
        ExtractJsonlShape("query",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--output=jsonl"));
        ExtractJsonlShape("query",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--direction=incoming", "--output=jsonl"));
        ExtractJsonlShape("query",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--direction=incoming", "--group-by=project", "--output=jsonl"),
            "groups");
        ExtractJsonlShape("query",
            await RunMode("query", $"--symbol={fixture.DiffSymbolId}", "--direction=incoming", "--evidence=member_body", "--limit=5", "--output=jsonl"),
            "evidence");
        ExtractJsonlShape("diagnostics",
            await RunMode("diagnostics", $"--document={fixture.DocPath}", "--output=jsonl"));
        ExtractJsonlShape("grep",
            await RunMode("grep", "--query=CoreApi.", "--output=jsonl"));
        ExtractJsonlShape("dead-candidates",
            await RunMode("dead-candidates", "--output=jsonl"));
        ExtractJsonlShape("outline",
            await RunMode("outline", $"--document={fixture.DocPath}", "--output=jsonl"));

        // timings then status last (T8), so status surfaces see the final database.
        ExtractJsonShape("cli:timings:json",
            await RunMode("timings", "--json"));
        // Status exercises the default JSON aliases, detail options and snapshot-only path.
        ExtractJsonAliasPair("cli:status:json",
            await RunMode("status", "--json"),
            await RunMode("status", "--output=json"));
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json", "--detail=documents"));
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json", "--detail=references"));
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json", "--detail=completeness"));
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json", "--detail=all"));
        // Snapshot-only path (ReportSnapshotOnly): no --solution=.
        ExtractJsonShape("cli:status:json",
            await RunModeWithoutSolution("status", "--output=json"));

        // status with an active pin (T12): the pin fields.
        await RunMode("pin-snapshot", $"--snapshot={fixture.SnapshotB}", "--json");
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json"));
        await RunMode("pin-snapshot", "--clear", "--json");

        // status with a stale pin (T12, R107): stale_pinned_snapshot_id. Snapshot A is failed, so the pin is stale. The newer complete B replaced it, so latest_failure is absent.
        await RunMode("pin-snapshot", $"--snapshot={fixture.SnapshotA}", "--json");
        SetSnapshotState(fixture.SnapshotA, "failed", "fixture_failure", "fixture failure message");
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json"));
        SetSnapshotState(fixture.SnapshotA, "complete");
        await RunMode("pin-snapshot", "--clear", "--json");

        // status with a failed snapshot newer than the last complete one (B115, R139): latest_failure is present.
        var snapshotABuiltAtUtc = GetSnapshotBuiltAtUtc(fixture.SnapshotA);
        SetSnapshotState(fixture.SnapshotA, "failed", "fixture_failure", "fixture failure message",
            DateTime.UtcNow.AddDays(1).ToString("O", CultureInfo.InvariantCulture));
        ExtractJsonShape("cli:status:json",
            await RunMode("status", "--output=json"));
        SetSnapshotState(fixture.SnapshotA, "complete", builtAtUtc: snapshotABuiltAtUtc);

        // status with an older failed snapshot and a newer complete one (R139, F13): the
        // newest snapshot did not fail, so latest_failure must be absent.
        var failedThenCompleteDir = CopyDatabaseWithFailedThenComplete();
        ExtractJsonShape("cli:status:json",
            await RunMode("status", $"--output-dir={failedThenCompleteDir}", "--output=json"));

        // status with no database at all (R129, B120): the never-indexed branch follows the
        // same null rule as the other branches, so no latest_failure or schema_version key.
        // A directory of its own: the copy helpers below put an index.db into TempDir itself.
        var noDbDir = Path.Combine(fixture.TempDir, "no-database");
        Directory.CreateDirectory(noDbDir);
        ExtractJsonShape("cli:status:json",
            await RunMode("status", $"--output-dir={noDbDir}", "--output=json"));

        // status with a database whose snapshots are all failed (R129, B123): the
        // never-indexed branch with schema_version and latest_failure present.
        var failedDir = CopyDatabaseWithFailedSnapshots();
        ExtractJsonShape("cli:status:json",
            await RunMode("status", $"--output-dir={failedDir}", "--output=json"));

        // --- compare with snapshot ---
        EnforceCompletenessThenCompare();
    }

    // --- helpers ---

    // Runs --mode=annotate once for value, records its JSON shape, and returns the
    // annotation_id from that call's stdout (never from the store). The optional symbolId
    // defaults to the fixture's MethodGroupSymbolId and kind defaults to "output-contract".
    private async Task<long> Annotate(string value, string? symbolId = null, string kind = "output-contract")
    {
        var run = await RunMode("annotate", $"--symbol={symbolId ?? fixture.MethodGroupSymbolId}",
            $"--annotation-kind={kind}", $"--value={value}");
        ExtractJsonShape("cli:annotate:json", run);
        using var doc = JsonDocument.Parse(run.Stdout);
        return doc.RootElement.GetProperty("annotation_id").GetInt64();
    }

    // Runs one CLI mode through the registry: resolves the entry by name, applies the
    // shared --output-dir/--solution defaults unless the call already sets them, validates
    // the flags the way Program.Main does, and captures stdout. A CliExitException is
    // rethrown as InvalidOperationException with the mode, args and captured stdout, so a
    // failed call can never pass as an empty payload.
    private Task<(string Args, string Stdout)> RunMode(string mode, params string[] args)
    {
        return RunModeCore(mode, true, args);
    }

    // The status snapshot-only path (ReportSnapshotOnly) is selected by the absence of
    // --solution=; this variant omits the default so that path is exercised.
    private Task<(string Args, string Stdout)> RunModeWithoutSolution(string mode, params string[] args)
    {
        return RunModeCore(mode, false, args);
    }

    private async Task<(string Args, string Stdout)> RunModeCore(string mode, bool includeSolution, string[] args)
    {
        var fullArgs = new List<string>(args);
        if (!fullArgs.Any(a => a.StartsWith("--output-dir=", StringComparison.Ordinal)))
            fullArgs.Add($"--output-dir={fixture.OutputDir}");
        if (includeSolution && !fullArgs.Any(a => a.StartsWith("--solution=", StringComparison.Ordinal)))
            fullArgs.Add($"--solution={fixture.SolutionPath}");

        var stdout = await CliModeRunner.RunAsync(mode, fullArgs.ToArray());

        coveredModes.Add(mode);
        return ($"{mode} {string.Join(" ", fullArgs)}", stdout);
    }

    private void ExtractJsonShape(string surface, string json)
    {
        ExtractJsonShape(surface, string.Empty, json);
    }

    private void ExtractJsonShape(string surface, string args, string json)
    {
        Accumulate(surface, ParseJsonShapes(surface, args, json));
    }

    // Parses one JSON payload into a path -> type-set map without recording it. The same
    // empty-output and invalid-JSON checks guard ExtractJsonShape and the alias-pair helper.
    private Dictionary<string, HashSet<string>> ParseJsonShapes(string surface, string args, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException(
                $"JSON surface '{surface}' produced empty output. Args: [{args}]. " +
                $"Stdout (first 500 chars):\n{First500(json)}");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"JSON surface '{surface}' is not valid JSON. Args: [{args}]. " +
                $"Stdout (first 500 chars):\n{First500(json)}", ex);
        }

        using (doc)
        {
            return ExtractShape(doc.RootElement, surface);
        }
    }

    // Both spellings of one payload must emit the same paths and type sets.
    private void ExtractJsonAliasPair(
        string surface,
        (string Args, string Stdout) first,
        (string Args, string Stdout) second)
    {
        var firstShapes = ParseJsonShapes(surface, first.Args, first.Stdout);
        var secondShapes = ParseJsonShapes(surface, second.Args, second.Stdout);

        var differences = new List<string>();
        foreach (var path in firstShapes.Keys
                     .Concat(secondShapes.Keys)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            firstShapes.TryGetValue(path, out var firstTypes);
            secondShapes.TryGetValue(path, out var secondTypes);
            if (firstTypes is null)
                differences.Add($"{path}: only in [{second.Args}] ({JsonShape.FormatTypes(secondTypes!)})");
            else if (secondTypes is null)
                differences.Add($"{path}: only in [{first.Args}] ({JsonShape.FormatTypes(firstTypes)})");
            else if (!firstTypes.SetEquals(secondTypes))
                differences.Add(
                    $"{path}: {JsonShape.FormatTypes(firstTypes)} in [{first.Args}] vs {JsonShape.FormatTypes(secondTypes)} in [{second.Args}]");
        }

        Assert.True(differences.Count == 0,
            $"Alias pair for surface '{surface}' differs:\n  {string.Join("\n  ", differences)}\n" +
            $"First args:  [{first.Args}]\nSecond args: [{second.Args}]");

        Accumulate(surface, firstShapes);
    }

    private void ExtractJsonShape(string baseSurface, (string Args, string Stdout) run, string? variant = null)
    {
        var surface = variant is null ? baseSurface : $"{baseSurface}[{variant}]";
        ExtractJsonShape(surface, run.Args, run.Stdout);
    }

    private void ExtractJsonlShape(string mode, (string Args, string Stdout) run, string? variant = null)
    {
        var baseSurface = variant is null ? $"cli:{mode}:jsonl" : $"cli:{mode}:{variant}:jsonl";
        var lines = run.Stdout.Split('\n')
            .Select((line, index) => (Line: line, Number: index + 1))
            .Where(x => !string.IsNullOrWhiteSpace(x.Line))
            .ToList();

        if (lines.Count == 0)
        {
            throw new InvalidOperationException(
                $"JSONL surface '{baseSurface}' produced no non-blank lines. Args: [{run.Args}]. " +
                $"Stdout (first 500 chars):\n{First500(run.Stdout)}");
        }

        foreach (var (line, number) in lines)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"JSONL surface '{baseSurface}' line {number} is not valid JSON. " +
                    $"Args: [{run.Args}]. Line: {line}", ex);
            }

            using (doc)
            {
                var root = doc.RootElement;
                var type = number == lines[0].Number ? "meta" : Handlers.CliOutputWriter.JsonlItemTypes[mode];
                Assert.Equal(["type", type], root.EnumerateObject().Select(property => property.Name));
                Assert.Equal(type, root.GetProperty("type").GetString());
                Assert.Equal(JsonValueKind.Object, root.GetProperty(type).ValueKind);

                var surface = $"{baseSurface}:{type}";
                Accumulate(surface, ExtractShape(root, surface));
            }
        }
    }

    private void ExtractTextSurface(string surface, (string Args, string Stdout) run)
    {
        Assert.False(string.IsNullOrWhiteSpace(run.Stdout),
            $"Expected non-empty text output for surface '{surface}'. Args: [{run.Args}].");
        Assert.False(LooksLikeJson(run.Stdout),
            $"Expected non-JSON text output for surface '{surface}'. Args: [{run.Args}]. " +
            $"Stdout (first 500 chars):\n{First500(run.Stdout)}");

        Accumulate(surface, new Dictionary<string, HashSet<string>> { ["$"] = new HashSet<string> { "text" } });
    }

    private readonly ObjectKeyConsistency objectKeys = new();

    private Dictionary<string, HashSet<string>> ExtractShape(JsonElement root, string surface) =>
        JsonShape.Extract(root, MapPaths, surface, keyViolations,
            visitObject: (path, element) => objectKeys.Record(surface, path, element));

    internal sealed class ObjectKeyConsistency
    {
        private readonly Dictionary<(string Surface, string Path), HashSet<string>> objectKeys = new();
        internal HashSet<string> Problems { get; } = new(StringComparer.Ordinal);

        internal void Record(string surface, string path, JsonElement element)
        {
            if (surface is "cli:context:json[capsule]" or "cli:index:export"
                || MapPaths.Any(map => IsAtOrUnder(path, map))
                || IsAtOrUnder(path, "$.manifest")
                || IsAtOrUnder(path, "$.metadata")
                || IsAtOrUnder(path, "$.changes[].detail")
                || IsAtOrUnder(path, "$.semantic_causes[].detail") || IsAtOrUnder(path, "$.meta.semantic_causes[].detail")
                || (surface == "cli:search:json" && (path == "$" || IsAtOrUnder(path, "$.results[]")))
                || (surface == "cli:search:jsonl:meta" && path == "$.meta")
                || (surface == "cli:search:jsonl:result" && IsAtOrUnder(path, "$.result")))
                return;

            var keys = element.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
            if (objectKeys.TryAdd((surface, path), keys))
                return;

            var expected = objectKeys[(surface, path)];
            if (!expected.SetEquals(keys))
            {
                var missing = string.Join(", ", expected.Except(keys).Order(StringComparer.Ordinal));
                var extra = string.Join(", ", keys.Except(expected).Order(StringComparer.Ordinal));
                Problems.Add($"{surface} {path}: missing keys [{missing}], extra keys [{extra}]");
            }
        }

        private static bool IsAtOrUnder(string path, string ancestor) =>
            path == ancestor || path.StartsWith(ancestor + ".", StringComparison.Ordinal)
                || path.StartsWith(ancestor + "[]", StringComparison.Ordinal);
    }

    // Unions one payload's path -> type-set map into the per-surface accumulator (T5),
    // so repeated runs of a surface contribute a single line per path.
    private void Accumulate(string surface, Dictionary<string, HashSet<string>> shapes)
    {
        if (!surfaceShapes.TryGetValue(surface, out var existing))
        {
            existing = new Dictionary<string, HashSet<string>>();
            surfaceShapes[surface] = existing;
        }

        foreach (var (path, types) in shapes)
        {
            if (!existing.TryGetValue(path, out var set))
            {
                set = new HashSet<string>();
                existing[path] = set;
            }
            set.UnionWith(types);
        }
    }

    // Emits one "surface path types" line per surface+path, types sorted and joined with
    // "|", then sorts every line ordinally (T5).
    private List<string> FormatSurfaces()
    {
        return surfaceShapes
            .SelectMany(kv => JsonShape.Format(kv.Key, kv.Value))
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToList();
    }

    private static bool LooksLikeJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string First500(string text)
    {
        return text.Length <= 500 ? text : text[..500];
    }

    // T10: one pass that collects every completeness and key problem, writes the .actual
    // file, and only then compares with the committed snapshot. Failing on the problems
    // first keeps a single run from reporting a shape diff that is really a missing mode
    // or an unexercised tool.
    private void EnforceCompletenessThenCompare()
    {
        var problems = new List<string>();

        // Modes: every registry mode must be covered or explicitly excluded; every
        // covered name must exist in the registry.
        var registryModes = Program.ModeRegistry.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var mode in registryModes)
            if (!coveredModes.Contains(mode) && !ExcludedModes.ContainsKey(mode))
                problems.Add($"mode '{mode}' was neither run nor excluded");
        foreach (var mode in coveredModes)
            if (!registryModes.Contains(mode))
                problems.Add($"covered mode '{mode}' is not in Program.ModeRegistry");
        // A stale exclusion: the mode is listed as excluded but was actually run (R8).
        foreach (var mode in coveredModes)
            if (ExcludedModes.ContainsKey(mode))
                problems.Add($"excluded mode '{mode}' was run");

        // Keys: every schema-invalid key collected while walking the payloads (T6).
        problems.AddRange(keyViolations);
        problems.AddRange(objectKeys.Problems.Order(StringComparer.Ordinal));

        // Always write the actual file first, so a single run shows the whole picture.
        var snapshotDir = SnapshotDirectory();
        var snapshotPath = Path.Combine(snapshotDir, "output-contract.txt");
        var actualPath = Path.Combine(snapshotDir, "output-contract.actual.txt");
        var actual = string.Join("\n", FormatSurfaces().Select(l => l.TrimEnd())) + "\n";
        File.WriteAllText(actualPath, actual);

        if (problems.Count > 0)
        {
            var completeness = new System.Text.StringBuilder();
            completeness.Append("Output-contract completeness failed with ");
            completeness.Append(problems.Count);
            completeness.AppendLine(" problem(s):");
            foreach (var problem in problems) completeness.AppendLine("  " + problem);
            completeness.AppendLine();
            completeness.AppendLine("Actual output written to: " + actualPath);
            Assert.Fail(completeness.ToString());
        }

        if (!File.Exists(snapshotPath))
        {
            Assert.Fail($"Snapshot file does not exist. Review {actualPath}, copy it to " +
                        $"{snapshotPath}, and re-run.");
        }

        var expected = File.ReadAllText(snapshotPath);
        if (expected == actual)
            return; // match

        // Produce a diff for the failure message. An empty expected file is a plain
        // mismatch (every line is "only in actual"), not a crash.
        var expectedLines = expected.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var actualLines = actual.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

        var onlyInExpected = expectedLines.Except(actualLines).ToList();
        var onlyInActual = actualLines.Except(expectedLines).ToList();

        var message = new System.Text.StringBuilder();
        message.AppendLine("Output-contract snapshot mismatch. Review the diff:");
        message.AppendLine();
        if (onlyInExpected.Count > 0)
        {
            message.AppendLine("--- only in expected (removed from actual) ---");
            foreach (var l in onlyInExpected) message.AppendLine("  " + l);
        }
        if (onlyInActual.Count > 0)
        {
            message.AppendLine("--- only in actual (added) ---");
            foreach (var l in onlyInActual) message.AppendLine("  " + l);
        }
        message.AppendLine();
        message.AppendLine("Actual output written to: " + actualPath);
        message.AppendLine("Review the diff. Copy the .actual file over output-contract.txt. " +
                           "Bump CliMcpContractVersion if the change is breaking (VERSIONING.md).");

        Assert.Fail(message.ToString());
    }

    // tests/Snapshots, resolved from the fixture root exactly as T10 specifies.
    private static string SnapshotDirectory()
    {
        var directory = Path.GetFullPath(Path.Combine(GroundTruthFixture.LocateFixtureRoot(), "..", "..", "Snapshots"));
        Assert.True(Directory.Exists(directory), $"Snapshot directory does not exist: {directory}");
        return directory;
    }

    private static string ReadFile(string path)
    {
        return File.ReadAllText(path);
    }

    private void SetSnapshotState(string snapshotId, string status, string? reasonCode = null, string? message = null,
        string? builtAtUtc = null)
    {
        using var connection = TestDatabase.Open(fixture.DbPath);
        SetSnapshotState(connection, snapshotId, status, reasonCode, message, builtAtUtc);
    }

    private string GetSnapshotBuiltAtUtc(string snapshotId)
    {
        using var connection = TestDatabase.Open(fixture.DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT built_at_utc FROM snapshots WHERE snapshot_id = @id;";
        command.Parameters.AddWithValue("@id", snapshotId);
        return (string)command.ExecuteScalar()!;
    }

    // R129: a copy of the fixture database whose every snapshot row is failed and whose pin
    // row is cleared, so LoadLatestSnapshot (complete rows only) finds no snapshot.
    private string CopyDatabaseWithFailedSnapshots()
    {
        var directory = Path.Combine(fixture.TempDir);
        Directory.CreateDirectory(directory);
        var dbPath = Path.Combine(directory, "index.db");
        SqliteConnection.ClearAllPools();
        File.Copy(fixture.DbPath, dbPath, overwrite: true);

        using var connection = TestDatabase.Open(dbPath);
        var snapshotIds = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT snapshot_id FROM snapshots;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                snapshotIds.Add(reader.GetString(0));
        }

        foreach (var snapshotId in snapshotIds)
            SetSnapshotState(connection, snapshotId, "failed", "fixture_failure", "fixture failure message");

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM snapshot_pins;";
            command.ExecuteNonQuery();
        }

        return directory;
    }

    private string CopyDatabaseWithFailedThenComplete()
    {
        var directory = Path.Combine(fixture.TempDir);
        Directory.CreateDirectory(directory);
        var dbPath = Path.Combine(directory, "index.db");
        SqliteConnection.ClearAllPools();
        File.Copy(fixture.DbPath, dbPath, overwrite: true);

        using var connection = TestDatabase.Open(dbPath);
        SetSnapshotState(connection, fixture.SnapshotA, "failed", "fixture_failure", "fixture failure message");
        return directory;
    }

    private static void SetSnapshotState(SqliteConnection connection, string snapshotId, string status, string? reasonCode,
        string? message, string? builtAtUtc = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = builtAtUtc is null
            ? "UPDATE snapshots SET status = @status, failure_reason_code = @reasonCode, failure_message = @message WHERE snapshot_id = @id;"
            : "UPDATE snapshots SET status = @status, failure_reason_code = @reasonCode, failure_message = @message, built_at_utc = @builtAtUtc, selected_at_utc = @builtAtUtc WHERE snapshot_id = @id;";
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@reasonCode", (object?)reasonCode ?? DBNull.Value);
        command.Parameters.AddWithValue("@message", (object?)message ?? DBNull.Value);
        if (builtAtUtc is not null)
            command.Parameters.AddWithValue("@builtAtUtc", builtAtUtc);
        command.Parameters.AddWithValue("@id", snapshotId);
        command.ExecuteNonQuery();
    }
}

public sealed class OutputContractFixture : IAsyncLifetime
{
    public string FixtureRoot { get; private set; } = null!;
    public string TempDir { get; private set; } = null!;
    public string SolutionPath { get; private set; } = null!;
    public string OutputDir { get; private set; } = null!;
    public string DbPath { get; private set; } = null!;
    public string ExportAPath { get; private set; } = null!;
    public string SnapshotA { get; private set; } = null!;
    public string SnapshotB { get; private set; } = null!;

    // T10: true once the fixture's indexing has run through Program.ModeRegistry (not
    // directly through IndexHandler.Run). The test records "index" as a covered mode only
    // when this is set and the export surface was captured.
    public bool IndexModeRan { get; private set; }

    // T7: real anchors, resolved by doc-comment-id prefix, instead of arbitrary
    // snapshot entries. Each one is the input that fills a mode's array.
    public string MethodGroupSymbolId { get; private set; } = null!;
    public string ContractSymbolId { get; private set; } = null!;
    public string CallerSymbolId { get; private set; } = null!;
    public string DiffSymbolId { get; private set; } = null!;
    public string TypeSymbolId { get; private set; } = null!;
    public string ContractImplSymbolId { get; private set; } = null!;
    public string ExternalMemberImplSymbolId { get; private set; } = null!;
    public string DocPath { get; private set; } = null!;
    public string NavDocPath { get; private set; } = null!;
    public int NavLine { get; private set; }

    // Every anchor, in the order the cursor search probes them.
    public IReadOnlyList<string> AnchorSymbolIds =>
        [MethodGroupSymbolId, ContractSymbolId, CallerSymbolId, DiffSymbolId, TypeSymbolId, ContractImplSymbolId];

    public Task InitializeAsync()
    {
        IntegrationHarness.EnsureMSBuildRegistered();

        FixtureRoot = GroundTruthFixture.LocateFixtureRoot();
        TempDir = Path.Combine(Path.GetTempPath(), $"lurp-output-contract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(TempDir);
        var treeDir = Path.Combine(TempDir, "tree");
        GroundTruthFixture.CopyTree(FixtureRoot, treeDir);
        SolutionPath = Path.Combine(treeDir, "CallShapes", "CallShapes.slnx");
        OutputDir = Path.Combine(TempDir, "out");
        Directory.CreateDirectory(OutputDir);
        DbPath = Path.Combine(OutputDir, "index.db");

        var coreProjectPath = Path.Combine(treeDir, "CallShapes", "Core", "CallShapes.Core.csproj");
        var coreProjectContent = File.ReadAllText(coreProjectPath);
        coreProjectContent = coreProjectContent.Insert(coreProjectContent.LastIndexOf("</Project>", StringComparison.Ordinal),
            "  <ItemGroup>\n" +
            "    <FrameworkReference Include=\"Microsoft.AspNetCore.App\" />\n" +
            "  </ItemGroup>\n\n");
        File.WriteAllText(coreProjectPath, coreProjectContent);

        var coreApiPath = Path.Combine(treeDir, "CallShapes", "Core", "CoreApi.cs");
        File.WriteAllText(coreApiPath, "using Microsoft.Extensions.DependencyInjection;\n" + File.ReadAllText(coreApiPath));

        TestProcess.RestoreSolution(SolutionPath);

        // Step 1: full index with export -> snapshot A.
        ExportAPath = Path.Combine(TempDir, "export-a.json");
        RunIndex(new[] { $"--solution={SolutionPath}", $"--output-dir={OutputDir}", $"--output-json={ExportAPath}" });
        SnapshotA = GetLatestSnapshot();

        // Step 2: modify files, incremental index -> snapshot B.
        // The incremental indexer detects the content-hash change and writes a new snapshot.
        // Both files use a file-scoped namespace, so each new member goes before its
        // class's closing brace; appending after the brace would not compile.
        var shapeCallersPath = Path.Combine(treeDir, "CallShapes", "App", "ShapeCallers.cs");
        var shapeCallersContent = File.ReadAllText(shapeCallersPath);
        // Move the location of an existing call edge (FromContract -> ContractValue) so
        // the A->B diff carries an edge_location_changed change with before/after spans.
        const string fromContractLine = "    public static int FromContract(IShapeContract contract) => contract.ContractValue();";
        var fromContractIndex = shapeCallersContent.IndexOf(fromContractLine, StringComparison.Ordinal);
        if (fromContractIndex < 0)
            throw new InvalidOperationException($"No FromContract line in {shapeCallersPath}.");
        shapeCallersContent = shapeCallersContent.Insert(fromContractIndex, "\n");
        shapeCallersContent = shapeCallersContent.Insert(shapeCallersContent.LastIndexOf('}'),
            "\n    public static int OutputContractCaller()\n" +
            "    {\n" +
            "        int unusedLocal = 0; // CS0219 warning: gives diagnostics output real rows\n" +
            "        return CoreApi.OutputContractTarget();\n" +
            "    }\n");
        File.WriteAllText(shapeCallersPath, shapeCallersContent);
        Assert.Contains("OutputContractCaller", File.ReadAllText(shapeCallersPath));

        var coreApiContent = File.ReadAllText(coreApiPath);
        coreApiContent = coreApiContent.Insert(coreApiContent.LastIndexOf('}'),
            "    public static int OutputContractTarget()\n" +
            "    {\n" +
            "        new ServiceCollection().AddLogging();\n" +
            "        return 23;\n" +
            "    }\n");
        File.WriteAllText(coreApiPath, coreApiContent);
        Assert.Contains("OutputContractTarget", File.ReadAllText(coreApiPath));
        RunIndex(new[] { $"--solution={SolutionPath}", $"--output-dir={OutputDir}" });
        SnapshotB = GetLatestSnapshot();

        // Collect inputs for the read modes from snapshot B. T7: resolve each anchor
        // by doc-comment-id prefix so the store picks the exact declaration; an
        // arbitrary store entry leaves the mode's arrays empty.
        using (var store = OpenStore())
        {
            MethodGroupSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "M:CallShapes.Core.CoreApi.MethodGroupTarget(System.Int32)|");
            ContractSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "M:CallShapes.Core.IShapeContract.ContractValue|");
            CallerSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "M:CallShapes.App.ShapeCallers.FromContract(CallShapes.Core.IShapeContract)|");
            DiffSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "M:CallShapes.Core.CoreApi.OutputContractTarget|");
            TypeSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "T:CallShapes.App.ShapeCallers|");
            ContractImplSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "T:CallShapes.Core.ShapeContractImpl|");
            ExternalMemberImplSymbolId = ResolveSymbolIdByPrefix(store, SnapshotB, "M:CallShapes.Core.ShapeBaseResource.Dispose|");

            var documentVersions = store.GetDocumentVersionIdsByPath(SnapshotB);
            DocPath = documentVersions.Keys.FirstOrDefault(path => path.EndsWith("App/ShapeCallers.cs", StringComparison.Ordinal))
                ?? throw new InvalidOperationException(
                    $"No document path in snapshot '{SnapshotB}' ends with 'App/ShapeCallers.cs'. " +
                    $"Paths: {string.Join(", ", documentVersions.Keys)}");

            // Navigate needs a line that actually contains a declaration. T7 names
            // FromContract; the copied tree already carries T2's insertion.
            NavDocPath = DocPath;
            var shapeCallersLines = File.ReadAllLines(shapeCallersPath);
            NavLine = Array.FindIndex(shapeCallersLines, line => line.Contains("public static int FromContract(", StringComparison.Ordinal)) + 1;
            if (NavLine < 1)
                throw new InvalidOperationException($"No 'public static int FromContract(' line in {shapeCallersPath}.");
        }

        return Task.CompletedTask;
    }

    // T7: every anchor must be a real symbol. A prefix that matches nothing is a
    // test bug, so fail with the same-type candidates instead of guessing.
    private static string ResolveSymbolIdByPrefix(SqliteIndexStore store, string snapshotId, string prefix)
    {
        var matches = store.GetSymbolIdsInSnapshot(snapshotId)
            .Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (matches.Count == 0)
        {
            var docCommentId = prefix[..prefix.IndexOf('|')];
            var candidates = store.GetSymbolIdsInSnapshot(snapshotId)
                .Where(id => id.StartsWith(docCommentId, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Take(20)
                .ToList();
            throw new InvalidOperationException(
                $"No symbol id in snapshot '{snapshotId}' starts with '{prefix}'. " +
                $"Ids starting with '{docCommentId}': {string.Join(", ", candidates)}");
        }

        if (matches.Count > 1)
            throw new InvalidOperationException(
                $"Prefix '{prefix}' matches {matches.Count} symbol ids in snapshot '{snapshotId}': " +
                $"{string.Join(", ", matches)}");

        return matches[0];
    }

    public Task DisposeAsync()
    {
        if (!string.IsNullOrEmpty(SolutionPath))
            TestDatabase.DeleteSolutionCache(SolutionPath);
        TestDatabase.DeleteDirectory(TempDir);

        return Task.CompletedTask;
    }

    public SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(DbPath);
        store.Open();
        store.RunMigrations();
        return store;
    }

    private void RunIndex(string[] args)
    {
        // T10: index must run through the same ModeRegistry + CliFlagValidation path every
        // other mode uses, so the snapshot proves the registry entry works, not just the
        // handler. IndexModeRan records that this path ran.
        var entry = Program.FindMode("index")
            ?? throw new InvalidOperationException("No Program.ModeRegistry entry named 'index'.");
        CliFlagValidation.Validate(entry, args);

        // Index progress goes to stdout; not part of the contract. Ignore it.
        entry.Handler(args, new CapturingOutputSink()).GetAwaiter().GetResult();

        IndexModeRan = true;
    }

    private string GetLatestSnapshot()
    {
        using var store = OpenStore();
        return store.GetLatestSnapshotId() ?? throw new InvalidOperationException("No snapshot found");
    }
}
