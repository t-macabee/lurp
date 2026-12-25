using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp.Formatting;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class StatusTool
{
    private readonly McpSessionContext _session;
    private const int DefaultMaxDocuments = 50;
    internal const int DefaultMaxBytes = McpLimits.DefaultPayloadBytes;

    public StatusTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_status", Title = "Lurp Status", ReadOnly = true, OpenWorld = false)]
    [Description("Show active snapshot status and freshness (or report an unindexed workspace before the first lurp_index run). Cheap stat check by default; pass full=true for MSBuild freshness (requires serve --solution=). max_bytes (default 16000) bounds manifest parts only; over target, largest parts are summarized or omitted and listed in omitted_fields. Pass projects to narrow the manifest.")]
    public Task<CallToolResult> LurpStatus(
        string? snapshot_id = null,
        [Description("Legacy; use sections. true selects sections=manifest; false or omitted selects none. Accepts true, false, 1 or 0; any other value is an error.")] object? detail = null,
        [Description("Sections to include, comma-separated: freshness, manifest, documents, references, completeness or all. Values combine as a union; documents returns the per-document version map and the per-project document paths. Unknown values are an error.")] string? sections = null,
        [Description("Maximum documents listed in freshness (default 50, max 500).")] int? max_documents = null,
        [Description("Maximum mismatch rows listed in a full check (default 50, max 500).")] int? max_mismatches = null,
        [Description("Document paths relative to the directory containing the solution, with forward slashes, for per-document freshness. Empty array omits per-document freshness; blank entry is an error.")] string[]? documents = null,
        [Description("Run the full MSBuild workspace freshness check (default false; needs serve --solution=).")] bool? full = null,
        [Description("Project names (from target_frameworks) to filter the manifest. Requires a manifest section (any sections value except freshness).")] string[]? projects = null,
        [Description("Manifest size target in UTF-8 bytes (default 16000, max 400000). Over target, largest manifest parts are summarized or omitted in omitted_fields; other sections stay in full.")] int? max_bytes = null,
        CancellationToken cancellationToken = default) =>
        _session.RunToolAsync(async () =>
        {
            var maxDocs = McpLimits.RequirePositiveAtMost(max_documents, DefaultMaxDocuments, McpLimits.MaxLimit, "max_documents");
            var maxMism = McpLimits.RequirePositiveAtMost(max_mismatches, StatusHandler.DefaultMaxMismatches, McpLimits.MaxLimit, "max_mismatches");
            var maxBytes = McpLimits.RequirePositiveAtMost(max_bytes, DefaultMaxBytes, McpLimits.MaxStatusBytes, "max_bytes");

            HashSet<string>? projectFilter = null;
            if (projects != null)
            {
                var names = projects.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
                if (names.Length > 0)
                    projectFilter = new HashSet<string>(names, StringComparer.Ordinal);
            }

            var resolvedSections = ResolveSections(detail, sections);
            var includeManifest = resolvedSections.Manifest;
            var includeReferences = resolvedSections.References;
            var includeDocumentsInManifest = resolvedSections.Documents;
            var includeCompleteness = resolvedSections.Completeness;
            var includeMismatches = full == true;

            if (projectFilter != null && !includeManifest)
                throw new McpProtocolException("projects needs a manifest section: use any sections value except freshness.", McpErrorCode.InvalidParams);

            List<string>? normalizedRequested = null;
            if (documents is { Length: > 0 })
            {
                McpLimits.RequireAtMost(documents.Length, McpLimits.MaxLimit, "documents length");
                normalizedRequested = new List<string>(documents.Length);
                foreach (var raw in documents)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        throw new McpProtocolException("documents contains an empty path.", McpErrorCode.InvalidParams);
                    var normalized = HandlerBootstrap.NormalizeDocumentPath(raw);
                    if (string.IsNullOrWhiteSpace(normalized))
                        throw new McpProtocolException("documents contains an empty path.", McpErrorCode.InvalidParams);
                    normalizedRequested.Add(normalized);
                }
            }

            var useDefault = McpSessionContext.IsDefaultSnapshot(snapshot_id);

            string BuildUnindexed(int? schemaVersion)
            {
                var note = _session.NoSnapshotMessage();
                StatusDetailInfo? unindexedDetail = null;
                if (includeManifest)
                {
                    unindexedDetail = new StatusDetailInfo(_session.DbPath, schemaVersion, null, null,
                        projectFilter?.OrderBy(name => name, StringComparer.Ordinal).ToArray(), maxBytes,
                        null, _session.SolutionPath, null, null, note);
                }
                return McpStatusFormatter.FormatUnindexed(VersionConstants.CliMcpContractVersion, note, unindexedDetail);
            }

            if (_session.IsUnindexedWithoutDatabase())
            {
                if (!useDefault)
                    throw new McpProtocolException($"snapshot '{snapshot_id}' not found.", McpErrorCode.InvalidParams);
                return McpToolResult.Success(BuildUnindexed(schemaVersion: null));
            }

            var store = await _session.OpenReadStoreAsync(cancellationToken);
            try
            {
                string snapshotId;
                if (useDefault)
                {
                    var latest = store.GetLatestSnapshotId();
                    if (latest is null)
                        return McpToolResult.Success(BuildUnindexed(store.GetCurrentSchemaVersion()));
                    _session.ObserveDefaultSnapshot(latest, store);
                    snapshotId = latest;
                }
                else
                {
                    McpSessionContext.RequireReadableSnapshot(store, snapshot_id!);
                    snapshotId = snapshot_id!;
                }

                _session.InvalidateFreshnessCache();

                Dictionary<string, object?> freshness;
                FreshnessStamp? cheapStampForDoc = null;
                WorkspaceFreshness.FreshnessResult? fullResultForDoc = null;

                if (full == true && !string.IsNullOrEmpty(_session.SolutionPath) && File.Exists(_session.SolutionPath))
                {
                    try
                    {
                        var result = await CheckFullFreshnessAsync(store, snapshotId, cancellationToken);
                        fullResultForDoc = result;
                        freshness = FreshnessJson.ForStatus(snapshotId, result, DateTime.UtcNow, maxDocs, maxMism, includeMismatches);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IndexDatabaseErrors.IsUnreadable(ex))
                    {
                        HandlerBootstrap.RequireCurrentSchemaVersion(store);
                        var stamp = _session.GetFreshnessBypassingCache(store, snapshotId, cancellationToken);
                        cheapStampForDoc = stamp;
                        freshness = FreshnessJson.ForStatus(stamp, maxDocs);
                        FreshnessJson.SetFullCheckError(freshness, FreshnessJson.DescribeFullCheckFailure(ex));
                    }
                }
                else
                {
                    var stamp = _session.GetFreshnessBypassingCache(store, snapshotId, cancellationToken);
                    cheapStampForDoc = stamp;
                    freshness = FreshnessJson.ForStatus(stamp, maxDocs);
                    if (full == true)
                        FreshnessJson.SetFullCheckError(freshness, FreshnessJson.FullCheckNotRun);
                }

                StatusDetailInfo? detailObj = null;
                JsonNode? manifestNode = null;
                bool? analyzersSkipped = null;
                string[]? filterProjects = projectFilter?.OrderBy(name => name, StringComparer.Ordinal).ToArray();
                if (includeManifest)
                {
                    try
                    {
                        var latestRow = store.LoadSnapshot(snapshotId);
                        analyzersSkipped = latestRow?.AnalyzersSkipped ?? false;
                        if (projectFilter != null && latestRow != null)
                        {
                            var knownProjects = latestRow.Projects.Select(project => project.Name).ToHashSet(StringComparer.Ordinal);
                            foreach (var name in projectFilter)
                            {
                                if (!knownProjects.Contains(name))
                                    throw new McpProtocolException($"projects: unknown project '{name}'. Use the keys of target_frameworks.", McpErrorCode.InvalidParams);
                            }
                        }

                        var schemaVersion = store.GetCurrentSchemaVersion();
                        var dbPath = _session.DbPath;
                        manifestNode = latestRow != null
                            ? SnapshotManifestJson.Render(SnapshotManifestJson.WithBindingCompleteness(store, latestRow, includeCompleteness, projectFilter), includeDocumentsInManifest, includeReferences, "sections=documents", "sections=references")
                            : null;
                        detailObj = new StatusDetailInfo(dbPath, schemaVersion, store.GetLatestSnapshotId(),
                            manifestNode, filterProjects, maxBytes, latestRow?.GitRoot, latestRow?.SolutionPath,
                            null, null, null);
                    }
                    catch (McpProtocolException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IndexDatabaseErrors.IsUnreadable(ex))
                    {
                        HandlerBootstrap.RequireCurrentSchemaVersion(store);
                        detailObj = new StatusDetailInfo(_session.DbPath, null, null,
                            null, filterProjects, maxBytes, null, null, ex.GetType().Name, ex.Message,
                            "detail unavailable due to a store error");
                    }
                }

                var resolvedAnalyzersSkipped = analyzersSkipped ?? (store.LoadSnapshotMetadata(snapshotId)?.AnalyzersSkipped ?? false);

                List<StatusDocumentFreshness>? documentFreshness = null;
                if (normalizedRequested != null && normalizedRequested.Count > 0)
                {
                    documentFreshness = ComputeDocumentFreshness(store, snapshotId, cheapStampForDoc, fullResultForDoc, normalizedRequested);
                }

                var isActive = _session.IsActiveSnapshot(snapshotId);
                var freshnessRoot = JsonSerializer.SerializeToElement(freshness, LurpJsonOptions.Compact);
                string Render(bool truncated) => McpStatusFormatter.FormatIndexed(snapshotId, VersionConstants.CliMcpContractVersion,
                    isActive, resolvedAnalyzersSkipped, truncated, freshnessRoot, detailObj, documentFreshness);

                bool Fits() => PageByteCap.Utf8Bytes(Render(true)) <= maxBytes;

                var omittedNote = $"Parts listed in omitted_fields were summarized or left out to keep this response under {maxBytes} bytes. Pass projects=[...] (keys of target_frameworks) to narrow the manifest, or a larger max_bytes (at most {McpLimits.MaxStatusBytes}). CLI 'status --json --detail=all' has no size cap.";

                var text = Render(false);
                if (PageByteCap.Utf8Bytes(text) > maxBytes
                    && manifestNode is JsonObject manifestObject
                    && SnapshotManifestJson.FitToSize(manifestObject, Fits, omittedNote).Count > 0)
                    text = Render(true);

                return _session.FinalizeReadResult(McpToolResult.Success(text), useDefault ? snapshotId : null, maxBytes: null);
            }
            catch (SqliteException)
            {
                McpSessionContext.DiscardReadStore(store);
                _session.RequireCurrentSchemaVersionAndInvalidateFreshness(store);
                throw;
            }
            catch (OperationCanceledException)
            {
                McpSessionContext.DiscardReadStore(store);
                throw;
            }
            finally
            {
                store.Dispose();
            }
        }, cancellationToken);

    private List<StatusDocumentFreshness> ComputeDocumentFreshness(SqliteIndexStore store, string snapshotId, FreshnessStamp? cheapStamp, WorkspaceFreshness.FreshnessResult? fullResult, List<string> requested)
    {
        var snapshotDocs = store.GetDocumentVersionIdsByPath(snapshotId);
        var snapshotSet = new HashSet<string>(snapshotDocs.Keys, StringComparer.Ordinal);
        HashSet<string> changedSet;
        if (fullResult != null)
        {
            changedSet = new HashSet<string>(
                fullResult.Mismatches
                    .Where(m => m.Document != null)
                    .Select(m => m.Document!.ToString()!),
                StringComparer.Ordinal);
        }
        else if (cheapStamp != null)
        {
            changedSet = new HashSet<string>(cheapStamp.ChangedDocumentsSample, StringComparer.Ordinal);
        }
        else
        {
            var fallback = _session.GetFreshnessBypassingCache(store, snapshotId);
            changedSet = new HashSet<string>(fallback.ChangedDocumentsSample, StringComparer.Ordinal);
        }

        var result = new List<StatusDocumentFreshness>();
        foreach (var norm in requested)
        {
            string state;
            if (!snapshotSet.Contains(norm))
                state = "not_in_snapshot";
            else if (changedSet.Contains(norm))
                state = "stale";
            else
                state = "fresh";
            result.Add(new StatusDocumentFreshness(norm, state));
        }
        return result;
    }

    private static StatusSectionSet ResolveSections(object? detail, string? sections)
    {
        var detailValue = false;
        if (detail != null && !TryParseDetail(detail, out detailValue))
            throw new McpProtocolException("detail: unsupported value. Use true, false, 1 or 0, or use sections.", McpErrorCode.InvalidParams);
        if (!string.IsNullOrWhiteSpace(sections))
        {
            if (!StatusSections.TryParse(sections, allowSurfaceNames: true, out var parsed, out var badValue))
                throw new McpProtocolException($"sections: unknown value '{badValue}'. Use {StatusSections.Vocabulary(true)}.", McpErrorCode.InvalidParams);
            return parsed;
        }
        if (detailValue)
            return new StatusSectionSet(Manifest: true, Documents: false, References: false, Completeness: false);
        return default;
    }

    private async Task<WorkspaceFreshness.FreshnessResult> CheckFullFreshnessAsync(SqliteIndexStore store, string snapshotId, CancellationToken cancellationToken)
    {
        var solutionPath = _session.SolutionPath!;
        var gitRoot = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        using var loader = new WorkspaceLoader(NullOutputSink.Instance);
        var loaded = await loader.LoadAsync(solutionPath, gitRoot, cancellationToken);
        var workspaceInfo = new WorkspaceInfo(loaded.Solution, gitRoot, NullOutputSink.Instance, loaded.UnloadedProjects);
        var metadata = store.LoadSnapshot(snapshotId);
        if (metadata == null)
            return new WorkspaceFreshness.FreshnessResult(false, [new SnapshotMismatch(MismatchKind.VersionChanged, "Snapshot not found.", null, snapshotId)]);

        var manifest = SnapshotManifest.FromStorageManifest(metadata);
        return WorkspaceFreshness.CheckFreshness(workspaceInfo, manifest);
    }

    private static bool TryParseDetail(object? detail, out bool value)
    {
        value = false;
        switch (detail)
        {
            case null:
                return true;
            case bool b:
                value = b;
                return true;
            case string s:
                if (string.IsNullOrWhiteSpace(s))
                    return true;
                return bool.TryParse(s, out value);
            case int i:
                if (i is not (0 or 1))
                    return false;
                value = i == 1;
                return true;
            case JsonElement e:
                switch (e.ValueKind)
                {
                    case JsonValueKind.True:
                        value = true;
                        return true;
                    case JsonValueKind.False:
                        return true;
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                        return true;
                    case JsonValueKind.String:
                        return TryParseDetail(e.GetString(), out value);
                    case JsonValueKind.Number:
                        if (!e.TryGetInt32(out var n) || n is not (0 or 1))
                            return false;
                        value = n == 1;
                        return true;
                    default:
                        return false;
                }
            default:
                return false;
        }
    }
}
