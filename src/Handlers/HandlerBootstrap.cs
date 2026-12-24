using Lurp.Workspace;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Lurp.Handlers;

/// <summary>
///     How a read handler renders its payload. <see cref="Json" /> is the historical
///     default and stays the default everywhere, so no existing consumer changes shape
///     unless it asks to.
/// </summary>
internal enum OutputMode
{
    /// <summary>Human/agent-readable digest : counts, names, and the continuation token.</summary>
    Summary,

    /// <summary>One indented JSON document (the historical output).</summary>
    Json,

    /// <summary>
    ///     Newline-delimited JSON: a leading <c>{"type":"meta",...}</c> envelope followed by
    ///     one compact object per result, so a consumer can stream and stop early.
    /// </summary>
    Jsonl
}

internal static class HandlerBootstrap
{
    public static readonly JsonSerializerOptions IndentedJson = LurpJsonOptions.Indented;
    public static readonly JsonSerializerOptions CompactJson = LurpJsonOptions.Compact;

    /// <summary>
    ///     The single error+exit idiom for handlers: throws
    ///     <see cref="CliExitException" /> carrying <paramref name="message" /> and
    ///     <paramref name="code" />; <c>Program.Main</c> writes the message to stderr
    ///     and terminates with the code. Marked <c>[DoesNotReturn]</c> so callers
    ///     keep the definite-assignment and nullability behaviour they had when calling
    ///     <see cref="Environment.Exit(int)" /> inline.
    /// </summary>
    [DoesNotReturn]
    public static void Fail(string message, int code = 1)
    {
        throw new CliExitException(message, code);
    }

    public static string? GetArgValue(string[] args, string prefix)
    {
        return args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?.Split('=', 2)[1];
    }

    /// <summary>
    ///     Document paths are persisted with forward slashes (see <c>Identity</c>), so a
    ///     caller on Windows who pastes a native path from the shell would otherwise miss
    ///     every stored document. Normalize the CLI form to the stored form.
    /// </summary>
    [return: NotNullIfNotNull(nameof(path))]
    public static string? NormalizeDocumentPath(string? path)
    {
        return path is null ? null : PathNormalizer.ToForwardSlash(path);
    }

    /// <summary>
    ///     Parses <c>--output=summary|json|jsonl</c>. <paramref name="allowJsonl" /> is false for
    ///     surfaces whose payload is a single document rather than a sequence (the context
    ///     capsule): claiming to stream one object per line there would be a lie about the
    ///     shape, so it is rejected instead of silently degraded to <see cref="OutputMode.Json" />.
    ///     <paramref name="defaultMode" /> is returned when <c>--output=</c> is absent; the
    ///     historical default is <see cref="OutputMode.Json" />, while single-document surfaces
    ///     whose historical default is human-readable (status) pass
    ///     <see cref="OutputMode.Summary" />.
    /// </summary>
    public static OutputMode ParseOutputMode(string[] args, bool allowJsonl = true, OutputMode defaultMode = OutputMode.Json)
    {
        var raw = GetArgValue(args, "--output=");
        if (string.IsNullOrEmpty(raw))
            return defaultMode;

        switch (raw.ToLowerInvariant())
        {
            case "summary":
                return OutputMode.Summary;
            case "json":
                return OutputMode.Json;
            case "jsonl" when allowJsonl:
                return OutputMode.Jsonl;
            case "jsonl":
                Fail("ERROR: --output=jsonl is not supported for this mode; its payload is a single document. Use --output=json or --output=summary.");
                return OutputMode.Json;
            default:
                Fail($"ERROR: --output must be one of: summary, json{(allowJsonl ? ", jsonl" : "")}.");
                return OutputMode.Json;
        }
    }

    /// <summary>
    ///     <c>--quiet</c> suppresses everything that is not the payload : the freshness
    ///     stderr line here, and additionally the stdout echo of an artifact that was also
    ///     written to a file (see <c>--mode=context</c>).
    /// </summary>
    public static bool IsQuiet(string[] args)
    {
        return args.Contains("--quiet");
    }

    public static int ParsePositiveIntArg(string[] args, string prefix, int defaultValue)
    {
        var raw = GetArgValue(args, prefix);
        if (string.IsNullOrEmpty(raw))
            return defaultValue;

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 1) Fail($"ERROR: {prefix.TrimEnd('=')} must be a positive integer.");

        return value;
    }

    /// <summary>
    ///     Parses an optional non-negative integer argument. Returns null when the flag is
    ///     absent, so the caller keeps its own default; <c>0</c> is a valid value.
    /// </summary>
    public static int? ParseNonNegativeIntArg(string? raw, string prefix)
    {
        if (string.IsNullOrEmpty(raw))
            return null;

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
            Fail($"ERROR: {prefix.TrimEnd('=')} must be a non-negative integer.");

        return value;
    }

    public static FreshnessMode ParseFreshnessMode(string[] args)
    {
        var raw = GetArgValue(args, "--freshness=");
        if (string.IsNullOrEmpty(raw))
            return FreshnessMode.Auto;

        switch (raw.ToLowerInvariant())
        {
            case "auto":
                return FreshnessMode.Auto;
            case "hash":
                return FreshnessMode.Hash;
            case "off":
                if (args.Contains("--require-fresh"))
                    Fail("ERROR: --require-fresh cannot be combined with --freshness=off.", 1);
                return FreshnessMode.Off;
            default:
                Fail("ERROR: --freshness must be one of: auto, hash, off.");
                return FreshnessMode.Auto;
        }
    }

    public static FreshnessStamp ComputeFreshnessStamp(SqliteIndexStore store, string snapshotId, string[] args,
        SnapshotRow? snapshotMetadata = null)
    {
        return WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, ParseFreshnessMode(args), snapshotMetadata);
    }

    public static void EnforceRequireFresh(string[] args, FreshnessStamp stamp)
    {
        if (!args.Contains("--require-fresh"))
            return;

        if (stamp.State != "fresh") Fail($"ERROR: snapshot '{stamp.SnapshotId}' is not fresh (state={stamp.State}, method={stamp.Method}, changedDocuments={stamp.ChangedDocumentCount}). Re-index, or drop --require-fresh to read it anyway.", 2);
    }

    public static void PrintFreshnessLine(string[] args, FreshnessStamp stamp, IOutputSink output)
    {
        if (IsQuiet(args))
            return;

        var scope = stamp.Scope == "documents_only"
            ? " scope=documents_only (not a full compilation check)"
            : "";
        output.WriteErrorLine($"freshness: state={stamp.State} method={stamp.Method} changedDocuments={stamp.ChangedDocumentCount} snapshot={stamp.SnapshotId}{scope}");
    }

    public static TCursor? DecodeCursor<TCursor>(string? rawCursor, Func<string, TCursor?> decoder) where TCursor : class
    {
        if (string.IsNullOrEmpty(rawCursor))
            return null;

        var cursor = decoder(rawCursor);
        if (cursor is null)
            Fail("ERROR: --cursor is not a valid continuation token.");

        return cursor;
    }

    public static string RequireFlag(string[] args, FlagSpec spec, string mode, params string[] extraLines)
    {
        var hint = spec.ValueHint ?? (spec.AllowedValues is { Count: > 0 } ? string.Join("|", spec.AllowedValues) : "value");
        return RequireArg(args, spec.Name, [$"ERROR: {spec.Name}<{hint}> is required for --mode={mode}.", .. extraLines]);
    }

    public static string RequireArg(string[] args, string prefix, params string[] errorLines)
    {
        var value = GetArgValue(args, prefix);
        if (string.IsNullOrEmpty(value))
            Fail(string.Join(Environment.NewLine, errorLines));

        return value;
    }

    /// <summary>
    ///     Resolves the index directory from <c>--output-dir=</c>, the
    ///     <c>LURP_OUTPUT_DIR</c> variable, or the default cache of
    ///     <c>--solution=</c>. <paramref name="getEnvironmentVariable" /> is a seam
    ///     for tests that must resolve the default cache while the test process
    ///     inherits <c>LURP_OUTPUT_DIR</c>; production passes
    ///     <see cref="Environment.GetEnvironmentVariable(string)" />.
    /// </summary>
    public static string ResolveOutputDir(string[] args, IOutputSink output, Func<string, string?> getEnvironmentVariable)
    {
        var (outputDir, isExplicit, solutionArg) = LocateOutputDir(args, getEnvironmentVariable);
        if (outputDir == null)
            Fail("ERROR: --output-dir=path, LURP_OUTPUT_DIR, or --solution=path is required.");

        if (isExplicit)
            WarnIfOutputInsideSolution(outputDir, solutionArg, output);
        return outputDir;
    }

    public static string? IndexDbPathOrNull(string[] args) =>
        LocateOutputDir(args, Environment.GetEnvironmentVariable).OutputDir is { } outputDir
            ? IndexDbPath(outputDir)
            : null;

    internal static string IndexDbPath(string outputDir) => Path.Combine(Path.GetFullPath(outputDir), "index.db");

    private static (string? OutputDir, bool IsExplicit, string? SolutionArg) LocateOutputDir(string[] args, Func<string, string?> getEnvironmentVariable)
    {
        var solutionArg = GetArgValue(args, "--solution=")
                          ?? getEnvironmentVariable("LURP_SOLUTION_PATH");

        var outputDirArg = GetArgValue(args, "--output-dir=")
                           ?? getEnvironmentVariable("LURP_OUTPUT_DIR");
        if (!string.IsNullOrEmpty(outputDirArg))
            return (outputDirArg, true, solutionArg);

        // No explicit output directory: keep --solution= as the only flag a user
        // needs, and write outside the analyzed tree (audit B2/Q8).
        return string.IsNullOrEmpty(solutionArg)
            ? (null, false, solutionArg)
            : (LurpCache.ResolveSolutionCacheDir(solutionArg), false, solutionArg);
    }

    /// <summary>
    ///     Observability for the read-only guarantee: an explicit output directory
    ///     inside the solution tree is where the old default wrote <c>index.db</c>
    ///     and capsules, and a user who runs <c>git add .</c> commits it. The run
    ///     proceeds, but the caller is told to move it out.
    /// </summary>
    private static void WarnIfOutputInsideSolution(string outputDirArg, string? solutionArg, IOutputSink output)
    {
        if (string.IsNullOrEmpty(solutionArg))
            return;

        string solutionDir;
        string outputDir;
        try
        {
            solutionDir = Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(solutionArg)) ?? "");
            outputDir = Path.GetFullPath(outputDirArg);
        }
        catch
        {
            return;
        }

        if (solutionDir.Length == 0 || !IsSameOrSubdirectory(outputDir, solutionDir))
            return;

        // stderr: stdout stays payload/JSON on every surface, including MCP stdio.
        output.WriteErrorLine(
            $"WARNING: --output-dir '{outputDir}' is inside the solution directory '{solutionDir}'. " +
            "Lurp writes index.db and capsule files there. Pass a directory outside the tree, or omit " +
            $"--output-dir to use the default cache at {LurpCache.ResolveSolutionCacheDir(solutionArg)}.");
    }

    private static bool IsSameOrSubdirectory(string path, string directory)
    {
        var comparison = PathNormalizer.PathComparison;
        var trimmedPath = Path.TrimEndingDirectorySeparator(path);
        var trimmedDirectory = Path.TrimEndingDirectorySeparator(directory);
        if (string.Equals(trimmedPath, trimmedDirectory, comparison))
            return true;

        return trimmedPath.StartsWith(trimmedDirectory + Path.DirectorySeparatorChar, comparison);
    }

    public static string ResolveDbPath(string outputDir)
    {
        var dbPath = IndexDbPath(outputDir);
        if (!File.Exists(dbPath)) Fail("ERROR: " + SchemaVersionMessages.Missing(dbPath));

        return dbPath;
    }

    public static void RequireCurrentSchemaVersion(SqliteIndexStore store)
    {
        var actual = store.GetCurrentSchemaVersion();
        var expected = MigrationRunner.LatestVersion;
        if (actual == expected)
            return;

        if (actual < expected)
            Fail("ERROR: " + SchemaVersionMessages.Older(store.DbPath, actual, expected));

        Fail("ERROR: " + SchemaVersionMessages.Newer(store.DbPath, actual, expected));
    }

    /// <summary>
    ///     Opens a schema-checked store for the CLI read modes. Read-only by
    ///     contract: reads must not create journal files or open a writable handle.
    /// </summary>
    public static SqliteIndexStore OpenStore(string dbPath)
    {
        var store = new SqliteIndexStore(dbPath);
        store.OpenReadOnly();
        try
        {
            RequireCurrentSchemaVersion(store);
        }
        catch
        {
            store.Close();
            throw;
        }

        return store;
    }

    /// <summary>
    ///     Opens a schema-checked writable store for the annotation write modes.
    /// </summary>
    public static SqliteIndexStore OpenWritableStore(string dbPath)
    {
        var store = new SqliteIndexStore(dbPath);
        store.Open();
        try
        {
            RequireCurrentSchemaVersion(store);
        }
        catch
        {
            store.Close();
            throw;
        }

        return store;
    }

    /// <summary>
    ///     Opens a read-only store without the schema check, for <c>--mode=status</c>,
    ///     which reports a mismatched schema instead of failing on it.
    /// </summary>
    public static SqliteIndexStore OpenReadStoreUnchecked(string dbPath)
    {
        var store = new SqliteIndexStore(dbPath);
        store.OpenReadOnly();
        return store;
    }

    public static SqliteIndexStore OpenStoreUnchecked(string dbPath)
    {
        var store = new SqliteIndexStore(dbPath);
        store.Open();
        return store;
    }

    /// <summary>
    ///     Fails when <paramref name="snapshotId" /> is not a complete snapshot. The
    ///     <paramref name="action" /> names what the command does with the snapshot, so
    ///     that a read command does not report a pin error.
    /// </summary>
    public static void RequireSnapshotExists(SqliteIndexStore store, string snapshotId, string action = "read")
    {
        if (store.IsSnapshotReadable(snapshotId, out var status))
            return;
        if (status == null)
            Fail($"ERROR: snapshot '{snapshotId}' not found.");
        Fail($"ERROR: snapshot '{snapshotId}' has status '{status}' and cannot be {action}. Only snapshots with status 'complete' can be {action}.");
    }

    public static string StalePinWarning(string stalePinnedSnapshotId, string usedSnapshotId) =>
        $"WARNING: pinned snapshot '{stalePinnedSnapshotId}' is not complete; this command uses the latest snapshot '{usedSnapshotId}'. Clear the pin with --mode=pin-snapshot --clear.";

    public static string StalePinRemovedNotice(string stalePinnedSnapshotId) =>
        $"NOTICE: removed the stale pin on snapshot '{stalePinnedSnapshotId}' (the snapshot is not complete).";

    /// <summary>
    ///     True when the caller did not name a snapshot, or named the literal
    ///     <c>latest</c>: the cases in which the database pin decides the snapshot.
    /// </summary>
    private static bool UsesLatestSnapshot(string? snapshotArg)
    {
        return string.IsNullOrEmpty(snapshotArg) || string.Equals(snapshotArg, "latest", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveSnapshotId(SqliteIndexStore store, string? snapshotArg)
    {
        if (!UsesLatestSnapshot(snapshotArg))
        {
            RequireSnapshotExists(store, snapshotArg!);
            return snapshotArg!;
        }

        var snapshotId = store.GetLatestSnapshotId();
        if (snapshotId == null) Fail("ERROR: No snapshots found in the database.");

        return snapshotId;
    }

    /// <summary>
    ///     Opens the store for <paramref name="args" />, resolves the snapshot id from
    ///     <paramref name="snapshotArg" /> (or the latest snapshot when null), calls
    ///     <paramref name="body" />, and closes the store in a <c>finally</c>.
    /// </summary>
    public static void WithStore(string[] args, string? snapshotArg, Action<SqliteIndexStore, string> body, IOutputSink output)
    {
        var outputDir = ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);
        var dbPath = ResolveDbPath(outputDir);
        var store = OpenReadStoreUnchecked(dbPath);
        try
        {
            WithStore(store, snapshotArg, body, output);
        }
        finally
        {
            store.Close();
        }
    }

    internal static void WithStore(SqliteIndexStore store, string? snapshotArg, Action<SqliteIndexStore, string> body, IOutputSink output)
    {
        RequireCurrentSchemaVersion(store);
        var stalePin = UsesLatestSnapshot(snapshotArg)
            ? store.GetStalePinnedSnapshotId()
            : null;
        var snapshotId = ResolveSnapshotId(store, snapshotArg);
        if (stalePin != null)
            output.WriteErrorLine(HandlerBootstrap.StalePinWarning(stalePin, snapshotId));
        body(store, snapshotId);
    }

    /// <summary>
    ///     Same contract as <see cref="WithStore" /> with a writable connection, for the
    ///     two annotation write modes (annotate, retract-annotation).
    /// </summary>
    public static void WithWritableStore(string[] args, string? snapshotArg, Action<SqliteIndexStore, string> body, IOutputSink output)
    {
        var outputDir = ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);
        var dbPath = ResolveDbPath(outputDir);
        var store = OpenWritableStore(dbPath);
        try
        {
            if (UsesLatestSnapshot(snapshotArg))
                ClearStalePinWithNotice(store, output);
            var snapshotId = ResolveSnapshotId(store, snapshotArg);
            body(store, snapshotId);
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>Clears one stale pin if there is one, and names it on stderr.</summary>
    internal static void ClearStalePinWithNotice(SqliteIndexStore store, IOutputSink output)
    {
        var stalePin = store.ClearStalePin();
        if (stalePin != null)
            output.WriteErrorLine(StalePinRemovedNotice(stalePin));
    }

    /// <summary>
    ///     Computes freshness, enforces <c>--require-fresh</c>, and prints the freshness
    ///     line (unless <c>--quiet</c>). Returns the stamp so callers can embed it in
    ///     the payload.
    /// </summary>
    public static FreshnessStamp ResolveFreshness(string[] args, SqliteIndexStore store, string snapshotId, IOutputSink output,
        SnapshotRow? snapshotMetadata = null)
    {
        var stamp = ComputeFreshnessStamp(store, snapshotId, args, snapshotMetadata);
        EnforceRequireFresh(args, stamp);
        PrintFreshnessLine(args, stamp, output);
        return stamp;
    }

    internal const string AcceptedSymbolFormsText =
        "Pass the full 'docCommentId|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>).";

    /// <summary>
    ///     Resolves a symbol identifier argument to the canonical <c>docCommentId|assemblyIdentity</c>
    ///     form in <paramref name="snapshotId" /> using the four exact forms of D69 and D181.
    /// </summary>
    public static string ResolveSymbolArg(SqliteIndexStore store, string symbolArg, string snapshotId, bool includeGenerated = false)
    {
        return ResolveSymbolInfo(store, symbolArg, snapshotId, includeGenerated).SymbolId.Value;
    }

    /// <summary>
    ///     Resolves a symbol identifier argument to its indexed record in <paramref name="snapshotId" />
    ///     using the four exact forms of D69 and D181. Throws via <see cref="Fail" /> when no symbol
    ///     matches or when more than one symbol matches.
    /// </summary>
    public static IndexedSymbolInfo ResolveSymbolInfo(SqliteIndexStore store, string symbolArg, string snapshotId, bool includeGenerated = false)
    {
        if (TryResolveSymbolInfo(store, symbolArg, snapshotId, includeGenerated) is { } info)
            return info;

        if (ResolveBoundaryNode(store, symbolArg, snapshotId) is { } boundary)
        {
            var error = new RequestError(RequestErrorKind.ExternalTypeAnchor, FlagCatalog.Symbol, Value: boundary.NodeId);
            throw new CliExitException(error.FormatCli(), 1, error);
        }

        FailSymbolNotFound(symbolArg, snapshotId);
        return null!;
    }

    [DoesNotReturn]
    internal static void FailSymbolNotFound(string symbolArg, string snapshotId) =>
        Fail($"ERROR: Symbol '{symbolArg}' not found in snapshot '{snapshotId}'. {AcceptedSymbolFormsText}");

    internal static BoundaryNodeInfo? ResolveBoundaryNode(SqliteIndexStore store, string symbolArg, string snapshotId)
    {
        var separator = symbolArg.IndexOf('|');
        var identity = separator < 0 ? null : symbolArg[(separator + 1)..];
        var name = separator < 0 ? symbolArg : symbolArg[..separator];
        string docCommentId;
        if (IsDocCommentId(name))
            docCommentId = name;
        else if (separator < 0)
            docCommentId = "T:" + (name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name);
        else
            return null;

        var nodeId = SymbolId.Compose(docCommentId, BoundaryNodeInfo.AssemblyToken);
        if (!BoundaryNodeInfo.IsNodeId(nodeId) || !store.IsGraphNodeEdgeTarget(snapshotId, nodeId))
            return null;

        var identities = store.ReadBoundaryIdentities(snapshotId, nodeId);
        return identity is null or BoundaryNodeInfo.AssemblyToken || identities.Contains(identity, StringComparer.Ordinal)
            ? new BoundaryNodeInfo(nodeId, docCommentId, identities)
            : null;
    }

    private static bool IsDocCommentId(string value) =>
        value.Length >= 2 && value[1] == ':' && "TMPFEN".Contains(value[0]);

    internal static IndexedSymbolInfo? TryResolveSymbolInfo(SqliteIndexStore store, string symbolArg, string snapshotId, bool includeGenerated = false)
    {
        List<IndexedSymbolInfo> matches;
        if (symbolArg.Contains('|'))
        {
            matches = store.FindSymbols(SymbolKey.SymbolId, symbolArg, snapshotId, includeGenerated);
        }
        else if (IsDocCommentId(symbolArg))
        {
            matches = store.FindSymbols(SymbolKey.DocCommentId, symbolArg, snapshotId, includeGenerated);
        }
        else
        {
            var globalFqn = symbolArg.StartsWith("global::", StringComparison.Ordinal) ? symbolArg : $"global::{symbolArg}";
            matches = store.FindSymbols(SymbolKey.Fqn, globalFqn, snapshotId, includeGenerated);
            if (matches.Count == 0)
                matches = store.FindSymbols(SymbolKey.BareFqn, globalFqn, snapshotId, includeGenerated);
        }

        if (matches.Count == 1)
            return matches[0];

        if (matches.Count == 0)
            return null;

        var orderedIds = matches
            .Select(static m => m.SymbolId.Value)
            .OrderBy(static id => id, StringComparer.Ordinal);
        Fail($"ERROR: Symbol '{symbolArg}' matches {matches.Count.ToString(CultureInfo.InvariantCulture)} symbols in snapshot '{snapshotId}'. Pass one of these ids: {string.Join(", ", orderedIds)}.");
        return matches[0]; // unreachable
    }
}