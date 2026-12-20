using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Lurp.Tests;

/// <summary>
///     Smoke tests for the <see cref="CliExitException" /> contract: every
///     <see cref="HandlerBootstrap.Fail" /> caller reports failure by throwing the
///     typed exception (with the exit code) instead of terminating the process, so
///     the paths are unit-testable and <c>Program.Main</c> owns
///     <see cref="Environment.Exit(int)" />.
/// </summary>
public sealed class CliExitSmokeTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-exit-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    private SqliteIndexStore OpenEmptyStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace("w1", "gitroot", "solution.sln");
        return store;
    }

    [Fact]
    public void Fail_ThrowsCliExitException_WithMessageAndDefaultCode()
    {
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.Fail("ERROR: test failure"));
        Assert.Equal(1, ex.ExitCode);
        Assert.Equal("ERROR: test failure", ex.Message);
    }

    [Fact]
    public void Fail_ThrowsCliExitException_WithExplicitCode()
    {
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.Fail("ERROR: not fresh", 2));
        Assert.Equal(2, ex.ExitCode);
    }

    [Fact]
    public void ParseOutputMode_InvalidValue_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.ParseOutputMode(["--output=banana"]));
        Assert.Contains("--output must be one of", ex.Message);
    }

    [Fact]
    public void ParseOutputMode_JsonlDisallowed_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.ParseOutputMode(["--output=jsonl"], false));
        Assert.Contains("single document", ex.Message);
    }

    [Fact]
    public void ParseFreshnessMode_UnknownValue_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.ParseFreshnessMode(["--freshness=banana"]));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("--freshness must be one of: auto, hash, off", ex.Message);
    }

    [Fact]
    public void ParseFreshnessMode_KnownValuesAndMissing_Parse()
    {
        Assert.Equal(FreshnessMode.Auto, HandlerBootstrap.ParseFreshnessMode([]));
        Assert.Equal(FreshnessMode.Auto, HandlerBootstrap.ParseFreshnessMode(["--freshness=auto"]));
        Assert.Equal(FreshnessMode.Hash, HandlerBootstrap.ParseFreshnessMode(["--freshness=HASH"]));
        Assert.Equal(FreshnessMode.Off, HandlerBootstrap.ParseFreshnessMode(["--freshness=off"]));
    }

    [Fact]
    public void ParseFreshnessMode_AllowedValuesOfTheFlagRecord_Parse()
    {
        foreach (var value in FlagCatalog.Freshness.AllowedValues!)
            HandlerBootstrap.ParseFreshnessMode([$"--freshness={value}"]);
    }

    [Fact]
    public void ResolveFreshness_UnknownWithCheckEnabled_ThrowsWithExitTwo()
    {
        using var store = OpenEmptyStore();
        var output = new CapturingOutputSink();

        var ex = Assert.Throws<CliExitException>(() =>
            HandlerBootstrap.ResolveFreshness(["--freshness=auto", "--require-fresh"], store, "missing", output));

        Assert.Equal(2, ex.ExitCode);
        Assert.Contains("state=unknown", ex.Message);
    }

    // A directory that does not exist, so it holds no index.db (the value checks run before any database access).
    private static string NoIndexOutputDir() => Path.Combine(Path.GetTempPath(), $"lurp-exit-{Guid.NewGuid():N}");

    [Fact]
    public void SearchHandler_UnknownType_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() => SearchHandler.Run(["--query=x", "--type=banana"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("--type must be one of: all, source, symbol", ex.Message);
    }

    [Fact]
    public void SearchHandler_UppercaseType_PassesTheTypeCheck()
    {
        var ex = Assert.Throws<CliExitException>(() => SearchHandler.Run(["--query=x", "--type=ALL", $"--output-dir={NoIndexOutputDir()}"], new CapturingOutputSink()));
        Assert.Contains("Index database not found", ex.Message);
    }

    [Fact]
    public void PinSnapshot_UnknownOutput_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() => PinSnapshotHandler.Run(["--output=banana", $"--output-dir={NoIndexOutputDir()}"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("--output must be one of: summary, json", ex.Message);

        var jsonl = Assert.Throws<CliExitException>(() => PinSnapshotHandler.Run(["--output=jsonl", $"--output-dir={NoIndexOutputDir()}"], new CapturingOutputSink()));
        Assert.Contains("jsonl is not supported", jsonl.Message);
    }

    [Fact]
    public void ImpactHandler_BadDirection_ThrowsCliExit()
    {
        var ex = Assert.Throws<CliExitException>(() => ImpactHandler.Run(["--symbol=x", "--direction=x"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("Invalid direction 'x'. Use 'upstream' or 'downstream'.", ex.Message);
    }

    [Fact]
    public void ImpactHandler_EmptyDirection_ThrowsCliExit()
    {
        var ex = Assert.Throws<CliExitException>(() => ImpactHandler.Run(["--symbol=x", "--direction="], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("Invalid direction ''. Use 'upstream' or 'downstream'.", ex.Message);
    }

    [Fact]
    public void ImpactHandler_UnknownKind_ThrowsCliExit()
    {
        var ex = Assert.Throws<CliExitException>(() => ImpactHandler.Run(["--symbol=x", "--kinds=Bogus"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("Unknown edge kind 'Bogus'", ex.Message);
    }

    [Fact]
    public void ImpactHandler_UnknownProvenance_ThrowsCliExit()
    {
        var ex = Assert.Throws<CliExitException>(() => ImpactHandler.Run(["--symbol=x", "--provenance=bogus"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("Unknown provenance 'bogus'", ex.Message);
    }

    [Fact]
    public void Impact_GlobalImplementationRelationProvenance_FailsWithUnknownProvenance()
    {
        var ex = Assert.Throws<CliExitException>(() => ImpactHandler.Run(["--symbol=x", "--provenance=global_implementation_relation"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("Unknown provenance 'global_implementation_relation' in --provenance", ex.Message);
        Assert.Contains("compiler_proved, framework_derived, possible, convention, name_candidate, runtime_unknown", ex.Message);
    }

    [Fact]
    public void Impact_ReceiverFilteredDispatchCandidateProvenance_FailsWithUnknownProvenance()
    {
        var ex = Assert.Throws<CliExitException>(() => ImpactHandler.Run(["--symbol=x", "--provenance=receiver_filtered_dispatch_candidate"], new CapturingOutputSink()));

        Assert.Contains("Unknown provenance 'receiver_filtered_dispatch_candidate' in --provenance", ex.Message);
    }

    [Fact]
    public void ContextHandler_BadIntent_ThrowsCliExit()
    {
        var ex = Assert.Throws<CliExitException>(() => ContextHandler.Run(["--symbol=T:Crash.Probe|probe", "--intent=banana", $"--output-dir={NoIndexOutputDir()}"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("--intent must be one of: inspect, modify, diagnose.", ex.Message);
    }

    [Fact]
    public void ContextRootScopeIsRejected()
    {
        var ex = Assert.Throws<CliExitException>(() =>
            ContextHandler.Run(["--symbol=T:Crash.Probe|probe", "--scope=/", $"--output-dir={NoIndexOutputDir()}"], new CapturingOutputSink()));
        Assert.Equal(1, ex.ExitCode);
        Assert.Equal("ERROR: --scope must name a document path prefix.", ex.Message);
    }

    [Fact]
    public void RequireArg_Missing_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() =>
            HandlerBootstrap.RequireArg([], "--symbol=", "ERROR: --symbol is required."));
        Assert.Equal("ERROR: --symbol is required.", ex.Message);
    }

    [Fact]
    public void SearchAndGrep_InvalidCursor_UseUnifiedMessage()
    {
        var dir = CreateIndexedDir(withSnapshot: true, out _);
        try
        {
            var args = new[] { "--query=x", "--cursor=not-valid", $"--output-dir={dir}" };
            var output = new CapturingOutputSink();
            var search = Assert.Throws<CliExitException>(() => SearchHandler.Run([.. args, "--type=symbol"], output));
            var grep = Assert.Throws<CliExitException>(() => GrepHandler.Run(args, output));

            const string expected = "ERROR: --cursor is not a valid continuation token.";
            Assert.Equal(expected, search.Message);
            Assert.Equal(expected, grep.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void RequireFlag_FormatsPlaceholderFromFlagSpec_AndRejectsMissing()
    {
        var output = new CapturingOutputSink();
        Assert.Equal("ERROR: --symbol=<id> is required for --mode=get-symbol.",
            Assert.Throws<CliExitException>(() => GetSymbolHandler.Run([], output)).Message);
        Assert.Equal("ERROR: --symbol=<id> is required for --mode=annotate.",
            Assert.Throws<CliExitException>(() => AnnotationHandler.RunAnnotate([], output)).Message);
        Assert.Equal("ERROR: --document=<relative-path> is required for --mode=get-source.",
            Assert.Throws<CliExitException>(() => GetSourceHandler.Run([], output)).Message);
    }

    [Fact]
    public void ParsePositiveIntArg_Invalid_Throws()
    {
        var ex = Assert.Throws<CliExitException>(() =>
            HandlerBootstrap.ParsePositiveIntArg(["--limit=zero"], "--limit=", 20));
        Assert.Contains("must be a positive integer", ex.Message);
    }

    [Fact]
    public void ParseNonNegativeIntArg_ZeroAndMissing_Parse()
    {
        Assert.Null(HandlerBootstrap.ParseNonNegativeIntArg(null, "--context-lines="));
        Assert.Null(HandlerBootstrap.ParseNonNegativeIntArg(string.Empty, "--context-lines="));
        Assert.Equal(0, HandlerBootstrap.ParseNonNegativeIntArg("0", "--context-lines="));
        Assert.Equal(7, HandlerBootstrap.ParseNonNegativeIntArg("7", "--context-lines="));
    }

    [Fact]
    public void ParseNonNegativeIntArg_NegativeOrInvalid_Throws()
    {
        var negative = Assert.Throws<CliExitException>(() =>
            HandlerBootstrap.ParseNonNegativeIntArg("-1", "--context-lines="));
        Assert.Equal(1, negative.ExitCode);
        Assert.Equal("ERROR: --context-lines must be a non-negative integer.", negative.Message);

        var invalid = Assert.Throws<CliExitException>(() =>
            HandlerBootstrap.ParseNonNegativeIntArg("abc", "--context-lines="));
        Assert.Equal("ERROR: --context-lines must be a non-negative integer.", invalid.Message);
    }

    /// <summary>
    ///     The test process can inherit <c>LURP_OUTPUT_DIR</c> from the runner (the
    ///     suite is also run with it set), but these tests are about the default
    ///     cache. Do not mutate the process environment: xUnit runs classes in
    ///     parallel. Other variables keep their normal values.
    /// </summary>
    private static string? EnvironmentWithoutOutputDir(string name) =>
        name == "LURP_OUTPUT_DIR" ? null : Environment.GetEnvironmentVariable(name);

    [Fact]
    public void ResolveOutputDir_NoSource_Throws()
    {
        Assert.Throws<CliExitException>(() =>
            HandlerBootstrap.ResolveOutputDir([], new CapturingOutputSink(), EnvironmentWithoutOutputDir));
    }

    [Fact]
    public void ResolveOutputDir_SolutionOnly_UsesDefaultCache()
    {
        var solution = Path.Combine(Path.GetTempPath(), $"lurp-outdir-{Guid.NewGuid():N}", "Test.slnx");

        var resolved = HandlerBootstrap.ResolveOutputDir([$"--solution={solution}"], new CapturingOutputSink(), EnvironmentWithoutOutputDir);

        Assert.Equal(LurpCache.ResolveSolutionCacheDir(solution), resolved);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.StartsWith(Path.Combine(localAppData, "lurp"), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveOutputDir_ExplicitInsideSolution_WarnsOnStderr()
    {
        var solutionDir = Path.Combine(Path.GetTempPath(), $"lurp-outdir-{Guid.NewGuid():N}");
        var solution = Path.Combine(solutionDir, "Test.slnx");

        var sink = new CapturingOutputSink();
        var resolved = HandlerBootstrap.ResolveOutputDir([$"--solution={solution}", $"--output-dir={solutionDir}"], sink, EnvironmentWithoutOutputDir);

        Assert.Equal(solutionDir, resolved);
        Assert.Contains("is inside the solution directory", sink.Stderr);
    }

    [Fact]
    public void ResolveOutputDir_ExplicitOutsideSolution_DoesNotWarn()
    {
        var solutionDir = Path.Combine(Path.GetTempPath(), $"lurp-outdir-{Guid.NewGuid():N}");
        var solution = Path.Combine(solutionDir, "Test.slnx");
        var outputDir = solutionDir + "-out";

        var sink = new CapturingOutputSink();
        var resolved = HandlerBootstrap.ResolveOutputDir([$"--solution={solution}", $"--output-dir={outputDir}"], sink, EnvironmentWithoutOutputDir);

        Assert.Equal(outputDir, resolved);
        Assert.DoesNotContain("is inside the solution directory", sink.Stderr);
    }

    [Fact]
    public void ResolveDbPath_MissingDatabase_Throws()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), $"lurp-nodb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyDir);
        try
        {
            var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.ResolveDbPath(emptyDir));
            Assert.Contains("Index database not found", ex.Message);
        }
        finally
        {
            TestFiles.DeleteDirectory(emptyDir);
        }
    }

    [Fact]
    public void ResolveSnapshotId_NoSnapshots_Throws()
    {
        using var store = OpenEmptyStore();
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.ResolveSnapshotId(store, null));
        Assert.Contains("No snapshots found", ex.Message);
    }

    [Fact]
    public void ResolveSnapshotId_Latest_ResolvesToSameIdAsOmittingSnapshot()
    {
        using var store = OpenEmptyStore();
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = "s1",
            WorkspaceId = "w1",
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow
        });
        store.MarkSnapshotComplete("s1");

        var byLatest = HandlerBootstrap.ResolveSnapshotId(store, "latest");
        var byNull = HandlerBootstrap.ResolveSnapshotId(store, null);

        Assert.Equal(byNull, byLatest);
    }

    [Fact]
    public void ResolveSymbolArg_Unresolvable_Throws()
    {
        using var store = OpenEmptyStore();
        var ex = Assert.Throws<CliExitException>(() => HandlerBootstrap.ResolveSymbolArg(store, "Some.Type", "s1"));
        Assert.Equal(
            $"ERROR: Symbol 'Some.Type' not found in snapshot 's1'. {HandlerBootstrap.AcceptedSymbolFormsText}",
            ex.Message);
    }

    [Fact]
    public void CliFlagValidation_UnknownFlag_Throws()
    {
        var entry = new Program.ModeRegistryEntry("search", "help", [new FlagSpec("--query=", "x", "text")], (_, _) => Task.CompletedTask);
        var ex = Assert.Throws<CliExitException>(() =>
            CliFlagValidation.Validate(entry, ["--query=x", "--bogus-flag=1"]));
        Assert.Contains("unknown flag '--bogus-flag='", ex.Message);
    }

    [Fact]
    public void CliFlagValidation_ValueFlagTwice_Throws()
    {
        var entry = new Program.ModeRegistryEntry("context", "help", [new FlagSpec("--symbol=", "x", "id")], (_, _) => Task.CompletedTask);
        var ex = Assert.Throws<CliExitException>(() =>
            CliFlagValidation.Validate(entry, ["--symbol=a", "--symbol=b"]));
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("given more than once", ex.Message);
        Assert.Contains("--symbol=", ex.Message);
    }

    [Fact]
    public void CliFlagValidation_BooleanSwitchTwice_DoesNotThrow()
    {
        var entry = new Program.ModeRegistryEntry("status", "help", [new FlagSpec("--json", "x")], (_, _) => Task.CompletedTask);
        CliFlagValidation.Validate(entry, ["--json", "--json"]);
    }

    [Fact]
    public void CliFlagValidation_RepeatableValueFlagTwice_DoesNotThrow()
    {
        var index = new Program.ModeRegistryEntry("index", "help", [new FlagSpec("--skip-adapter=", "x", "name", Repeatable: true)], (_, _) => Task.CompletedTask);
        CliFlagValidation.Validate(index, ["--skip-adapter=A", "--skip-adapter=B"]);

        var context = new Program.ModeRegistryEntry("context", "help", [new FlagSpec("--affected-project=", "x", "name", Repeatable: true)], (_, _) => Task.CompletedTask);
        CliFlagValidation.Validate(context, ["--affected-project=A", "--affected-project=B"]);
    }

    [Fact]
    public async Task StatusHandler_OutputMode_MatchesDocumentedVocabulary()
    {
        // The refactor routes status through HandlerBootstrap.ParseOutputMode; this pins the
        // documented contract: default summary text, --json alias for --output=json, and the
        // same jsonl/invalid rejections as every other single-document surface.
        var dir = Path.Combine(Path.GetTempPath(), $"lurp-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var summaryDefault = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([$"--output-dir={dir}"], sink));
            Assert.Null(summaryDefault.Failure);
            Assert.Contains("Status: not indexed", summaryDefault.Stdout);

            var json = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([$"--output-dir={dir}", "--output=json"], sink));
            Assert.Null(json.Failure);
            using (var doc = JsonDocument.Parse(json.Stdout))
                Assert.True(doc.RootElement.TryGetProperty("indexed", out _));

            var jsonAlias = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([$"--output-dir={dir}", "--json"], sink));
            Assert.Null(jsonAlias.Failure);
            using (var docAlias = JsonDocument.Parse(jsonAlias.Stdout))
                Assert.True(docAlias.RootElement.TryGetProperty("indexed", out _));

            var summary = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([$"--output-dir={dir}", "--output=summary"], sink));
            Assert.Null(summary.Failure);
            Assert.Contains("Status: not indexed", summary.Stdout);

            var jsonl = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([$"--output-dir={dir}", "--output=jsonl"], sink));
            Assert.NotNull(jsonl.Failure);
            Assert.Contains("single document", jsonl.Failure!.Message);

            var invalid = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([$"--output-dir={dir}", "--output=banana"], sink));
            Assert.NotNull(invalid.Failure);
            Assert.Contains("--output must be one of: summary, json.", invalid.Failure.Message);
        }
        finally
        {
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Diff_MissingFromSnapshot_Throws()
    {
        var dir = CreateIndexedDir(withSnapshot: false);
        try
        {
            var ex = Assert.Throws<CliExitException>(() =>
                DiffHandler.Run([$"--output-dir={dir}", "--from-snapshot=bogus", "--to-snapshot=also-bogus"], new CapturingOutputSink()));
            Assert.Contains("snapshot 'bogus' not found", ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Diff_MissingToSnapshot_Throws()
    {
        var dir = CreateIndexedDir(withSnapshot: true, out var snapshotId);
        try
        {
            var ex = Assert.Throws<CliExitException>(() =>
                DiffHandler.Run([$"--output-dir={dir}", $"--from-snapshot={snapshotId}", "--to-snapshot=bogus"], new CapturingOutputSink()));
            Assert.Contains("snapshot 'bogus' not found", ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void GetSymbol_UnknownSnapshot_FailsWithSnapshotText()
    {
        var dir = CreateIndexedDir(withSnapshot: true);
        try
        {
            var ex = Assert.Throws<CliExitException>(() => GetSymbolHandler.Run([
                "--symbol=T:Some.Type|assembly",
                "--view=metadata",
                "--snapshot=nope",
                $"--output-dir={dir}"
            ], new CapturingOutputSink()));
            Assert.Equal(1, ex.ExitCode);
            Assert.Equal("ERROR: snapshot 'nope' not found.", ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Diagnostics_UnknownSeverity_ExactText()
    {
        var dir = CreateIndexedDir(withSnapshot: true);
        try
        {
            var ex = Assert.Throws<CliExitException>(() => DiagnosticsHandler.Run([
                "--severity=bogus",
                $"--output-dir={dir}"
            ], new CapturingOutputSink()));
            Assert.Equal(1, ex.ExitCode);
            Assert.Equal(
                "ERROR: Unknown severity 'bogus'; must be one of: Hidden, Info, Warning, Error, or 'all' (case-insensitive).",
                ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    // Regression: --snapshot=latest must resolve like every other read mode, not be
    // passed to GetTimings as a literal id.
    [Fact]
    public void Timings_SnapshotLatest_ResolvesToLatestSnapshot()
    {
        var dir = CreateIndexedDir(withSnapshot: true, out var snapshotId);
        try
        {
            using (var store = new SqliteIndexStore(Path.Combine(dir, "index.db")))
            {
                store.Open();
                store.SaveTimings(snapshotId, [new SnapshotTimingRow("extraction_loop", 42)]);
            }

            var result = CapturingOutputSink.Capture(sink => TimingsHandler.Run([$"--output-dir={dir}", "--snapshot=latest", "--json"], sink));

            Assert.Null(result.Failure);
            using var doc = JsonDocument.Parse(result.Stdout);
            Assert.Equal(snapshotId, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("steps")[0].GetProperty("elapsed_ms").GetInt64());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Timings_Json_WithoutRows_PrintsTheSameKeys()
    {
        var dir = CreateIndexedDir(withSnapshot: true, out var snapshotId);
        try
        {
            var result = CapturingOutputSink.Capture(sink => TimingsHandler.Run([$"--output-dir={dir}", "--json"], sink));

            Assert.Null(result.Failure);
            using var doc = JsonDocument.Parse(result.Stdout);
            var root = doc.RootElement;
            Assert.Equal(["snapshot_id", "total_ms", "steps", "metrics"], root.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal(snapshotId, root.GetProperty("snapshot_id").GetString());
            Assert.Equal(0L, root.GetProperty("total_ms").GetInt64());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("steps").ValueKind);
            Assert.Equal(0, root.GetProperty("steps").GetArrayLength());
            Assert.Equal(JsonValueKind.Object, root.GetProperty("metrics").ValueKind);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    // R137: --mode=timings goes through HandlerBootstrap.WithStore like every other
    // read mode, so a missing database is an ERROR on stderr with exit 1 instead of
    // a stdout note with exit 0.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timings_MissingDatabase_ExitsOneWithOneErrorLine(bool asJson)
    {
        var dir = NoIndexOutputDir();
        string[] args = asJson
            ? ["--mode=timings", "--json", $"--output-dir={dir}"]
            : ["--mode=timings", $"--output-dir={dir}"];

        var result = RunCli(args);

        AssertSingleCliError(result, "ERROR: Index database not found at " + Path.Combine(Path.GetFullPath(dir), "index.db"));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    public void Diagnostics_RequireFreshWithFreshnessOff_ExitsOneWithOneErrorLine(string freshness)
    {
        var dir = CreateIndexedDir(withSnapshot: true);
        try
        {
            var result = RunCli("--mode=diagnostics", $"--output-dir={dir}", $"--freshness={freshness}", "--require-fresh");

            AssertSingleCliError(result, "ERROR: --require-fresh cannot be combined with --freshness=off.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void ModeHelp_IsScoped_AndRejectsUnknownMode()
    {
        var help = RunCli("--mode=annotate", "--help");
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("--mode=annotate", help.Stdout);
        Assert.Contains("--symbol", help.Stdout);
        Assert.DoesNotContain("--mode=index", help.Stdout);
        var unknown = RunCli("--mode=bogus", "--help");
        Assert.Equal(1, unknown.ExitCode);
        Assert.Contains("Unknown mode", unknown.Stderr);
    }

    // R135: each bad input must fail the whole CLI with exit 1, one ERROR line on
    // stderr, and no stdout. These run the built CLI as a child process, so the
    // assertions cover Program.Main's stderr write and exit code, not only the
    // handler's exception.
    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        var argv = LurpTool.Argv(args);
        return TestProcess.Run(argv[0], argv[1..], TimeSpan.FromMinutes(2));
    }

    private static void AssertSingleCliError((int ExitCode, string Stdout, string Stderr) result, string expected)
    {
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);

        var lines = result.Stderr.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        Assert.Equal(expected, Assert.Single(lines));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    public void Search_InvalidLimit_ExitsOneWithOneErrorLine(string value)
    {
        var result = RunCli("--mode=search", "--query=x", $"--limit={value}", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: --limit must be a positive integer.");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public void Search_InvalidSnippetTokens_ExitsOneWithOneErrorLine(string value)
    {
        var result = RunCli("--mode=search", "--query=x", $"--snippet-tokens={value}", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: --snippet-tokens must be a positive integer.");
    }

    [Fact]
    public void Grep_InvalidLimit_ExitsOneWithOneErrorLine()
    {
        var result = RunCli("--mode=grep", "--query=x", "--limit=abc", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: --limit must be a positive integer.");
    }

    [Theory]
    [InlineData("metadata", "abc")]
    [InlineData("metadata", "-1")]
    [InlineData("signature", "abc")]
    [InlineData("signature", "-1")]
    [InlineData("body", "abc")]
    [InlineData("body", "-1")]
    [InlineData("declaration", "abc")]
    [InlineData("declaration", "-1")]
    [InlineData("containing-type", "abc")]
    [InlineData("containing-type", "-1")]
    [InlineData("surrounding", "abc")]
    [InlineData("surrounding", "-1")]
    public void GetSymbol_InvalidContextLines_ExitsOneWithOneErrorLine(string view, string value)
    {
        var dir = CreateIndexedDir(withSnapshot: true, out var snapshotId);
        try
        {
            SeedSymbol(dir, snapshotId, "T:Some.Type|assembly");
            var result = RunCli("--mode=get-symbol", "--symbol=T:Some.Type|assembly", $"--view={view}",
                $"--context-lines={value}", $"--output-dir={dir}");
            AssertSingleCliError(result, "ERROR: --context-lines must be a non-negative integer.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void GetSymbol_MetadataView_ValidContextLines_ExitsZero()
    {
        var dir = CreateIndexedDir(withSnapshot: true, out var snapshotId);
        try
        {
            SeedSymbol(dir, snapshotId, "T:Some.Type|assembly");
            var result = RunCli("--mode=get-symbol", "--symbol=T:Some.Type|assembly", "--view=metadata",
                "--context-lines=2", $"--output-dir={dir}");
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("\"symbol_id\": \"T:Some.Type|assembly\"", result.Stdout);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    private static void SeedSymbol(string dir, string snapshotId, string symbolId)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(dir, "index.db")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO documents (document_id, relative_path)
            VALUES ('doc-seed', 'src/Some.cs');
            INSERT OR IGNORE INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated)
            VALUES ('dv-seed', 'doc-seed', 'h-seed', X'636C6173732054207B7D', 'utf-8', 10, '[0]', 0);
            INSERT OR IGNORE INTO snapshot_documents (snapshot_id, document_version_id)
            VALUES (@snapshotId, 'dv-seed');
            INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
            VALUES (@symbolId, 'T:Some.Type', 'assembly', 'Type');
            INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
            VALUES (@snapshotId, @symbolId, 'global::Some.Type', 'global::Some.Type', NULL);
            INSERT INTO declarations (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end, body_start, body_end, name_start, name_end, is_partial, is_generated)
            VALUES (@symbolId, 'dv-seed', 0, 10, 0, 10, 0, 10, 6, 7, 0, 0);
            INSERT INTO snapshot_declarations (snapshot_id, declaration_id)
            SELECT @snapshotId, declaration_id FROM declarations WHERE symbol_id = @symbolId AND document_version_id = 'dv-seed';
            """;
        command.Parameters.AddWithValue("@symbolId", symbolId);
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Context_BothAnchorForms_ExitsOneWithOneErrorLine()
    {
        var result = RunCli("--mode=context", "--symbol=T:Some.Type|assembly", "--file=a.cs", "--line=3",
            $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: Provide either --symbol or --file with --line, not both.");
    }

    [Theory]
    [InlineData("--file=a.cs")]
    [InlineData("--line=3")]
    public void Context_HalfOfFileAndLine_ExitsOneWithOneErrorLine(string anchor)
    {
        var result = RunCli("--mode=context", anchor, $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: --file and --line must be given together.");
    }

    [Fact]
    public void PinSnapshot_ClearWithSnapshotId_ExitsOneWithOneErrorLine()
    {
        var dir = CreateIndexedDir(withSnapshot: true);
        try
        {
            var result = RunCli("--mode=pin-snapshot", "--snapshot=s1", "--clear", $"--output-dir={dir}");
            AssertSingleCliError(result, "ERROR: --clear cannot be combined with --snapshot=<id>. Pass one of them.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    [Fact]
    public void PinSnapshot_ClearWithLatest_StaysValid()
    {
        var dir = CreateIndexedDir(withSnapshot: true);
        try
        {
            var result = RunCli("--mode=pin-snapshot", "--snapshot=latest", "--clear", $"--output-dir={dir}");
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(string.Empty, result.Stderr);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(dir);
        }
    }

    // R136: an empty or comma-only name filter is a rejection, not "no filter". A
    // wrong filter must not read as a real answer (3.0.2 notes).
    [Fact]
    public void Impact_EmptyKinds_ExitsOneWithOneErrorLine()
    {
        var result = RunCli("--mode=impact", "--symbol=T:Some.Type|assembly", "--kinds=", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, $"ERROR: --kinds must name at least one edge kind. Use one of: {string.Join(", ", ImpactRequest.EdgeKindNames)} (case-insensitive).");
    }

    [Fact]
    public void Impact_EmptyProvenance_ExitsOneWithOneErrorLine()
    {
        var result = RunCli("--mode=impact", "--symbol=T:Some.Type|assembly", "--provenance=", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, $"ERROR: --provenance must name at least one provenance. Use one of: {string.Join(", ", Provenance.All)} (case-insensitive).");
    }

    [Theory]
    [InlineData("Calls,")]
    [InlineData(",Calls")]
    public void Impact_KindsWithEmptyItem_ExitsOneWithOneErrorLine(string value)
    {
        var result = RunCli("--mode=impact", "--symbol=T:Some.Type|assembly", $"--kinds={value}", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: --kinds contains an empty item.");
    }

    [Theory]
    [InlineData("compiler_proved,")]
    [InlineData(",compiler_proved")]
    public void Impact_ProvenanceWithEmptyItem_ExitsOneWithOneErrorLine(string value)
    {
        var result = RunCli("--mode=impact", "--symbol=T:Some.Type|assembly", $"--provenance={value}", $"--output-dir={NoIndexOutputDir()}");
        AssertSingleCliError(result, "ERROR: --provenance contains an empty item.");
    }

    /// <summary>
    ///     A temp directory holding a migrated index.db with the workspace row
    ///     <see cref="DiffHandler.Run" /> joins against, optionally containing one
    ///     complete snapshot.
    /// </summary>
    private static string CreateIndexedDir(bool withSnapshot) => CreateIndexedDir(withSnapshot, out _);

    private static string CreateIndexedDir(bool withSnapshot, out string snapshotId)
    {
        var dir = IndexedDirFixture.Create(withSnapshot ? 1 : 0, stalePin: false, out _, out var latestId);
        snapshotId = latestId;
        return dir;
    }
}
