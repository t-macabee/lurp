using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp;

public static class Program
{
    private static bool IsTraceRequested(string[] args) =>
        args.Contains("--verbose") || Environment.GetEnvironmentVariable("LURP_DEBUG") == "1";

    /// <summary>
    ///     Single source of truth for the CLI mode registry : mode name, one-line help
    ///     text, flag inventory, and dispatch handler. The unknown-mode error's mode list
    ///     and the <c>--help</c> MODES block are both derived from it, so adding a mode
    ///     is exactly one edit. The order is the presentation order used by both
    ///     <c>--help</c> and the unknown-mode error.
    /// </summary>
    internal static readonly ModeRegistryEntry[] ModeRegistry =
    [
        new("index", "Index a solution and store facts in the database.",
            [
                FlagCatalog.Solution with
                {
                    Requirement = FlagRequirement.Required,
                    EnvironmentVariable = "LURP_SOLUTION_PATH",
                },
                FlagCatalog.Strategy, FlagCatalog.OutputJson, FlagCatalog.SkipAdapter, FlagCatalog.WithAnalyzers, FlagCatalog.SkipAnalyzers, FlagCatalog.SkipDiff, FlagCatalog.Verbose, FlagCatalog.Force
            ],
            (a, output) => IndexHandler.Run(a, output)),
        new("get-source", "Retrieve source text for a document by relative path (--document=).",
            [
                FlagCatalog.Document with { Requirement = FlagRequirement.Required }, FlagCatalog.StartLine, FlagCatalog.EndLine,
                FlagCatalog.ContextLines,
                FlagCatalog.Snapshot,
                FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(GetSourceHandler.Run)),
        new("outline", "List declarations in a document with line spans (--document=).",
            [
                FlagCatalog.Document with { Requirement = FlagRequirement.Required },
                FlagCatalog.IncludeGenerated with { Description = "Include source-generated declarations." },
                FlagCatalog.Limit, FlagCatalog.Cursor, FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(OutlineHandler.Run)),
        new("get-symbol", "Look up symbol metadata.",
            [
                FlagCatalog.Symbol with { Requirement = FlagRequirement.Required },
                FlagCatalog.View with { Requirement = FlagRequirement.Required },
                FlagCatalog.ContextLines with { Description = $"Lines of context for `--view=surrounding` (default: {GetSymbolHandler.DefaultContextLines}, at most {McpLimits.MaxContextLines})." },
                FlagCatalog.IncludeGenerated with { Description = "Allow resolving a symbol whose declarations are all source-generated, and include generated declarations in source views (`--view=metadata` always lists every declaration with its own `is_generated`)." },
                FlagCatalog.Snapshot,
                FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(GetSymbolHandler.Run)),
        new("search", "Full-text search over source and symbols.",
            [
                FlagCatalog.Query with { Requirement = FlagRequirement.Required },
                FlagCatalog.Type, FlagCatalog.Kind,
                FlagCatalog.Limit with { Description = $"Max results per scope (default: {SearchHandler.DefaultLimit})." },
                FlagCatalog.SnippetTokens,
                FlagCatalog.Cursor with { Description = "Continue from a previous page's `page.next_cursor` (`--type=symbol` only). The cursor continues across all symbol match tiers." },
                FlagCatalog.IncludeGenerated,
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(SearchHandler.Run)),
        new("navigate", "Resolve an indexed declaration by file and line.",
            [
                FlagCatalog.File with { Requirement = FlagRequirement.Required },
                FlagCatalog.Line with { Requirement = FlagRequirement.Required },
                FlagCatalog.IncludeGenerated with { Description = "Include source-generated declarations." },
                FlagCatalog.Snapshot,
                FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(NavigateHandler.Run)),
        new("diff", "Show semantic changes between two snapshots.",
            [FlagCatalog.FromSnapshot with { Requirement = FlagRequirement.Required }, FlagCatalog.ToSnapshot with { Requirement = FlagRequirement.Required }],
            Sync(DiffHandler.Run)),
        new("impact", "List the symbols a changed symbol can reach, each with a witness path.",
            [
                FlagCatalog.Symbol with { Requirement = FlagRequirement.Required },
                FlagCatalog.Direction, FlagCatalog.Kinds, FlagCatalog.Provenance, FlagCatalog.MaxDepth,
                FlagCatalog.Limit with { Description = $"Most symbols per page (default: {ImpactRequest.DefaultLimit}). A JSON or JSONL page also ends before it passes {PageByteCap.MaxBytes} bytes. The response carries `page` with `returned`, `total`, `remaining`, `next_cursor` and `page_end`; `page_end` is `limit` or `size`." },
                FlagCatalog.Cursor with { Description = "Continue from a previous page's `page.next_cursor`." },
                FlagCatalog.ExcludeGenerated,
                FlagCatalog.IncludeGroups,
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(ImpactHandler.Run)),
        new("query", "List an anchor's neighborhood: its spans, counts and rows by direction, relation, route and node filter, without fetching source.",
            [
                FlagCatalog.Symbol with { Requirement = FlagRequirement.Conditional },
                FlagCatalog.File with { Description = "Source file path (use with `--line`).", Requirement = FlagRequirement.Conditional },
                FlagCatalog.Line with { Description = "Line number in the source file.", Requirement = FlagRequirement.Conditional },
                QueryRequest.DirectionFlag, FlagCatalog.Relations, FlagCatalog.Dispatch, FlagCatalog.Projects, FlagCatalog.ExcludeTests,
                FlagCatalog.NameContains, FlagCatalog.Scope, FlagCatalog.GroupBy, FlagCatalog.Evidence, FlagCatalog.EvidenceNameContains,
                FlagCatalog.Limit with { Description = $"Most rows per page, or groups per page with `--group-by=` (default: {QueryRequest.DefaultLimit}, max: {McpLimits.MaxLimit})." },
                FlagCatalog.Cursor with { Description = "Continue from a previous page's `page.next_cursor`. The cursor is bound to the snapshot, anchor, filters and order." },
                FlagCatalog.IncludeGenerated,
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(QueryHandler.Run)),
        new("context", "Assemble a context capsule for a symbol.",
            [
                FlagCatalog.Symbol with { Requirement = FlagRequirement.Conditional },
                FlagCatalog.File with { Description = "Source file path (use with `--line`).", Requirement = FlagRequirement.Conditional },
                FlagCatalog.Line with { Description = "Line number in the source file.", Requirement = FlagRequirement.Conditional },
                FlagCatalog.Intent, FlagCatalog.ContentBudget, FlagCatalog.MaxHops, FlagCatalog.Scope,
                FlagCatalog.AffectedProject,
                FlagCatalog.CompletenessDetail,
                FlagCatalog.IncludeGenerated,
                FlagCatalog.Snapshot,
                FlagCatalog.Output with { AllowedValues = ["summary", "json"], Description = "Payload rendering (default: `json`). `summary` is a digest; `jsonl` is rejected — the payload is a single document." },
                FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(ContextHandler.Run)),
        new("status", "Show the current database status.",
            [
                FlagCatalog.Solution with { Description = "If provided, it must be an existing file; compares the current workspace against the latest snapshot. Every flag is checked before the database is read." },
                FlagCatalog.Detail,
                FlagCatalog.Json with { Description = "Emit structured JSON instead of plain text. Back-compat alias for `--output=json`." },
                FlagCatalog.Output with { AllowedValues = ["summary", "json"], Description = "Payload rendering (default: `summary` when neither flag is given). `jsonl` is rejected — the payload is a single document." },
                FlagCatalog.MaxMismatches
            ],
            StatusHandler.Run),
        new("timings", "Show step-by-step timing data for a snapshot.",
            [FlagCatalog.Snapshot, FlagCatalog.Json],
            Sync(TimingsHandler.Run)),
        new("pin-snapshot", "Pin which snapshot reads use by default when --snapshot= is omitted.",
            [
                FlagCatalog.Snapshot with { Requirement = FlagRequirement.Conditional, Description = "Snapshot ID to pin. Only snapshots with `status='complete'` can be pinned. The literal `latest` is an alias for `--clear`." },
                FlagCatalog.Clear,
                FlagCatalog.Json with { Description = "Emit structured JSON instead of plain text. `--output=json` is an alias." },
                FlagCatalog.Output with { AllowedValues = ["summary", "json"], Description = "Payload rendering (default: `summary` when neither flag is given). `jsonl` is rejected — the payload is a single document." }
            ],
            Sync(PinSnapshotHandler.Run)),
        new("annotate", "Attach a user-authored annotation to a symbol.",
            [
                FlagCatalog.Symbol with { Requirement = FlagRequirement.Required },
                FlagCatalog.AnnotationKind, FlagCatalog.Value,
                FlagCatalog.Snapshot
            ],
            Sync(AnnotationHandler.RunAnnotate)),
        new("retract-annotation", "Retract one annotation by ID. User notes are workspace-wide. Extractor annotations are snapshot-specific.",
            [
                FlagCatalog.AnnotationId,
                FlagCatalog.Snapshot with { Description = "Snapshot to act on (default: latest, or the pinned snapshot when one is set). User notes are removed from the workspace. Extractor annotations are removed from this snapshot only." }
            ],
            Sync(AnnotationHandler.RunRetractAnnotation)),
        new("get-annotations", "Retrieve annotations by symbol, document, or snapshot (with kind/limit/cursor paging).",
            [
                FlagCatalog.Symbol with { Description = $"{FlagCatalog.Symbol.Description} Mutually exclusive with `--document=`." },
                FlagCatalog.Document with { Description = "Relative path of the document within the solution. Returns the annotations whose `document_path` is that document and the annotations of every symbol declared in it, user annotations included. Mutually exclusive with `--symbol=`." },
                FlagCatalog.Kind with { Description = "Filter to one annotation kind.", ValueHint = "kind", AllowedValues = null },
                FlagCatalog.Limit with { Description = $"Max annotations per page (default: {AnnotationHandler.DefaultLimit}; positive integer)." },
                FlagCatalog.Cursor,
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(AnnotationHandler.RunGetAnnotations)),
        new("diagnostics", "List compiler and analyzer diagnostics captured at index time (--document=, --project=, --severity=, --id=).",
            [
                FlagCatalog.Document with { Description = "Filter to diagnostics in this document. A path that is not in the snapshot and has no diagnostics is an error." },
                FlagCatalog.Project,
                FlagCatalog.Severity, FlagCatalog.Id,
                FlagCatalog.Limit with { Description = $"Max diagnostics per page (default: {DiagnosticsHandler.DefaultLimit})." },
                FlagCatalog.Cursor,
                FlagCatalog.IncludeGenerated with { Description = "Include diagnostics in files matching generated filename patterns, snapshot documents with a leading `<auto-generated` or `<autogenerated` comment, compile items that MSBuild wrote into a project's intermediate directory, and out-of-snapshot `bin/**` or `obj/**` build outputs. Default excludes them." },
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(DiagnosticsHandler.Run)),
        new("grep", "Literal/exact-text search over source content with line numbers (--query=).",
            [
                FlagCatalog.Query with { Description = "Exact substring to find. The match is byte-exact, including punctuation and spacing. Case-sensitive by default; pass `--ignore-case` for case-insensitive.", Requirement = FlagRequirement.Required },
                FlagCatalog.Limit with { Description = $"Max matches per page (default: {GrepHandler.DefaultLimit})." },
                FlagCatalog.Cursor,
                FlagCatalog.IgnoreCase,
                FlagCatalog.IncludeGenerated with { Description = "Include source-generated documents." },
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet
            ],
            Sync(GrepHandler.Run)),
        new("dead-candidates", "List dead-code candidates: symbols with no incoming LIVE edge after suppression-ladder filtering.",
            [
                FlagCatalog.Project with { Description = "Filter to this project (assembly simple name, e.g. `eNote.API`). A name that is not in the snapshot is an error." },
                FlagCatalog.Document with { Description = "Filter to symbols declared in this document (forward-slash, relative to the solution root, not the repo root)." },
                FlagCatalog.Kind with { Description = "Filter by symbol kind (case-insensitive).", AllowedValues = DeadCandidateLiveness.CandidateKinds },
                FlagCatalog.DeadStatus,
                FlagCatalog.Limit with { Description = $"Max dead candidates per page (default: {DeadCandidateLiveness.DefaultPageSize}, max: {DeadCandidateLiveness.MaxPageSize}). A JSON or JSONL page also ends before it passes {PageByteCap.MaxBytes} bytes; `page.page_end` says which bound ended it." },
                FlagCatalog.Cursor,
                FlagCatalog.Snapshot,
                FlagCatalog.Output, FlagCatalog.Freshness, FlagCatalog.RequireFresh, FlagCatalog.Quiet,
                FlagCatalog.IncludePublic,
                FlagCatalog.IncludeGenerated with { Description = "Include source-generated symbols (default excludes symbols whose every declaration is generated). Surfaced as `uncertain` reason `generated_excluded` when no other signal." },
                FlagCatalog.IncludeTests
            ],
            Sync(DeadCandidatesHandler.Run)),
        new("serve", "Run an MCP server over the index (stdio).",
            [
                FlagCatalog.Solution with { Description = "The solution the session was started with. `lurp_index` indexes it, and `lurp_status` with `full:true` compares it to the snapshot." },
                FlagCatalog.EnableWriteTools
            ],
            (args, _) => McpServeHandler.Run(args, Console.OpenStandardInput(), Console.OpenStandardOutput()))
    ];

    /// <summary>Finds a mode by exact name, or null. The single mode lookup for dispatch and tests.</summary>
    internal static ModeRegistryEntry? FindMode(string name) =>
        ModeRegistry.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));

    private static Func<string[], IOutputSink, Task> Sync(Action<string[], IOutputSink> handler)
    {
        return (args, output) =>
        {
            handler(args, output);
            return Task.CompletedTask;
        };
    }

    /// <summary>
    ///     Builds the two-line <c>--version</c> output: the tool version plus the
    ///     schema/extractor/contract versions this binary was built with. Extracted
    ///     from Main so the string is unit-testable without spawning a process;
    ///     Main stays a thin dispatcher.
    /// </summary>
    internal static string BuildVersionOutput()
    {
        return
            $"lurp {VersionConstants.ToolVersion}\n" +
            $"  schema v{MigrationRunner.LatestVersion}  extractor v{VersionConstants.ExtractorVersion}  cli/mcp contract v{VersionConstants.CliMcpContractVersion}  output schema v{VersionConstants.OutputSchemaVersion}";
    }

    public static async Task Main(string[] args)
    {
        // The composition root: the only place that binds the CLI's output to the process console.
        ConsoleOutputSink output = ConsoleOutputSink.Instance;

        if (args.Contains("--version"))
        {
            output.WriteLine(BuildVersionOutput());
            return;
        }

        if (args.Contains("--help") || args.Contains("-h") || args.Contains("--mode=help") || args.Length == 0)
        {
            var requestedMode = args.FirstOrDefault(a => a.StartsWith("--mode=", StringComparison.Ordinal));
            if (requestedMode is null || requestedMode == "--mode=help")
                HelpText.PrintHelp(output);
            else if (FindMode(requestedMode["--mode=".Length..]) is { } helpEntry)
                HelpText.PrintModeHelp(helpEntry, output);
            else
            {
                if (RetiredSurfaces.ModeMessage(requestedMode["--mode=".Length..]) is { } retiredHelp)
                {
                    output.WriteErrorLine($"ERROR: {retiredHelp}");
                    Environment.Exit(1);
                }
                HelpText.PrintUnknownModeError(output);
                Environment.Exit(1);
            }
            return;
        }

        var modeArg = args.FirstOrDefault(a => a.StartsWith("--mode=", StringComparison.Ordinal));
        if (modeArg is null)
        {
            HelpText.PrintUnknownModeError(output);
            Environment.Exit(1);
            return;
        }

        var mode = modeArg["--mode=".Length..];
        var entry = FindMode(mode);
        if (entry != null)
        {
            var exitCode = await RunModeAsync(entry, args, output, Console.Error);
            if (exitCode != 0)
                Environment.Exit(exitCode);
        }
        else
        {
            if (RetiredSurfaces.ModeMessage(mode) is { } retiredMode)
            {
                output.WriteErrorLine($"ERROR: {retiredMode}");
                Environment.Exit(1);
            }
            HelpText.PrintUnknownModeError(output);
            Environment.Exit(1);
        }
    }

    internal static async Task<int> RunModeAsync(ModeRegistryEntry entry, string[] args, IOutputSink output, TextWriter stderr)
    {
        try
        {
            foreach (var arg in args)
            {
                if (RetiredSurfaces.CliFlagMessage(entry.Name, arg) is { } retiredFlag)
                {
                    output.WriteErrorLine($"ERROR: {retiredFlag}");
                    return 1;
                }
            }
            CliFlagValidation.Validate(entry, args);
            await entry.Handler(args, output);
            return 0;
        }
        catch (CliExitException ex)
        {
            // A diagnosed CLI failure (e.g. bad flags, missing database).
            // HandlerBootstrap.Fail throws this instead of exiting, so every
            // failure path is testable and process control lives in Main.
            // Sync flush is intentional: Environment.Exit terminates the process
            // immediately; a blocking WriteLine guarantees delivery to stderr
            // (console or redirected pipe) before exit. An async write would
            // require awaiting and risks fire-and-forget loss if a future edit
            // drops the await. Qodana MethodHasAsyncOverload intentionally suppressed.
            // ReSharper disable once MethodHasAsyncOverload
            stderr.WriteLine(ex.Message);
            return ex.ExitCode;
        }
        catch (WorkspaceUnreadableException ex)
        {
            // A diagnosed refusal, not a crash. The operator needs the remediation
            // and an exit code, not a stack trace into Lurp's internals.
            // Sync flush is intentional: see comment above. Both writes must
            // complete before Main exits the process.
            // ReSharper disable once MethodHasAsyncOverload
            stderr.WriteLine();
            // ReSharper disable once MethodHasAsyncOverload
            stderr.WriteLine($"ERROR: {ex.Message}");
            if (IsTraceRequested(args))
            {
                // ReSharper disable once MethodHasAsyncOverload
                stderr.WriteLine(ex.ToString());
            }
            return 2;
        }
        catch (SqliteException ex) when (IndexDatabaseErrors.IsUnreadable(ex))
        {
            var message = HandlerBootstrap.IndexDbPathOrNull(args) is { } dbPath
                ? IndexDatabaseErrors.Describe(ex, dbPath)
                : ex.Message;
            stderr.WriteLine($"ERROR: {message}");
            if (IsTraceRequested(args))
                stderr.WriteLine(ex.ToString());
            return 1;
        }
        catch (Exception ex)
        {
            // Last-resort crash path. Diagnosed failures throw CliExitException
            // above; anything reaching this catch is a bug or an unexpected
            // environment failure. Report one line and exit with the documented
            // general-failure code (1) instead of the runtime's unhandled-
            // exception dump, whose stack frames carry build-machine source
            // paths from the shipped PDB. The full trace is opt-in.
            // ReSharper disable once MethodHasAsyncOverload
            stderr.WriteLine($"ERROR: {ex.Message}");
            if (IsTraceRequested(args))
            {
                // ReSharper disable once MethodHasAsyncOverload
                stderr.WriteLine(ex.ToString());
            }

            return 1;
        }
    }

    /// <summary>
    ///     One CLI mode: name, one-line help, the flag records it reads, and its dispatch target.
    ///     <para>
    ///         <paramref name="Specs" /> is the mode's complete flag inventory excluding the globals
    ///         in <see cref="CliFlagValidation" />. A valued flag's <see cref="FlagSpec.Name" /> ends
    ///         with '=' (<c>"--content-budget="</c>) and a bare flag's does not (<c>"--quiet"</c>); the
    ///         validator matches on that shape, so the two forms are not interchangeable. Flags a handler
    ///         reads indirectly through a <see cref="Handlers.HandlerBootstrap" /> helper belong here too :
    ///         the helper call is invisible to the validator.
    ///     </para>
    /// </summary>
    internal sealed record ModeRegistryEntry(string Name, string HelpText, FlagSpec[] Specs, Func<string[], IOutputSink, Task> Handler)
    {
        /// <summary>The flag names of <see cref="Specs" />, in the same order. Name-based readers use this.</summary>
        public string[] Flags { get; } = Specs.Select(static s => s.Name).ToArray();
    }
}
