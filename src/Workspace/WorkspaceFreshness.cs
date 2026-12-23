using System.Collections.Immutable;

namespace Lurp.Workspace;

public enum FreshnessMode
{
    Auto,
    Hash,
    Off
}

public sealed record FreshnessStamp(
    string State,
    string Method,
    int ChangedDocumentCount,
    IReadOnlyList<string> ChangedDocumentsSample,
    DateTime CheckedAtUtc,
    string SnapshotId,
    string Scope); // "documents_only" (cheap read stamp) or "full" (freshness check against the loaded workspace)

/// <summary>
///     Compares a current workspace against a stored snapshot manifest to detect
///     staleness. Three entry points share the private Check* comparators:
///     <list type="bullet">
///         <item><see cref="CheckFreshnessCheap" /> — Roslyn-free read stamp; stat/hash file I/O.</item>
///         <item><see cref="CheckFreshness(WorkspaceInfo,SnapshotManifest?)" /> — full read check; includes <c>CheckDocuments</c>.</item>
///         <item><see cref="GetFullRebuildMismatches" /> — write-side rebuild gate; omits <c>CheckDocuments</c> (incremental index handles per-document changes itself).</item>
///     </list>
/// </summary>
public static class WorkspaceFreshness
{
    /// <summary>
    ///     Cheap read-path freshness check: no Roslyn workspace load. Compares each
    ///     document's on-disk last-write time against the snapshot's selection time
    ///     (<see cref="SnapshotRow.SelectedAtUtc" />); in <see cref="FreshnessMode.Hash" />
    ///     mode, every tracked document is re-hashed and compared with the stored content
    ///     hash (a touched but unchanged file stays fresh; an edit that kept an old
    ///     timestamp is caught). Both <see cref="FreshnessMode.Auto" /> and
    ///     <see cref="FreshnessMode.Hash" /> also walk the repository for new source
    ///     files and build inputs (<see cref="RecordedBuildInputs" />) newer than <see cref="SnapshotRow.SelectedAtUtc" /> (or in a
    ///     directory modified after it).
    /// </summary>
    public static FreshnessStamp CheckFreshnessCheap(SqliteIndexStore store, string snapshotId, FreshnessMode mode,
        SnapshotRow? snapshotMetadata = null)
    {
        var checkedAt = DateTime.UtcNow;

        if (mode == FreshnessMode.Off)
            return new FreshnessStamp("unknown", "skipped", 0, [], checkedAt, snapshotId, "documents_only");

        var metadata = snapshotMetadata ?? store.LoadSnapshotMetadata(snapshotId);
        if (metadata == null)
            return new FreshnessStamp("unknown", "skipped", 0, [], checkedAt, snapshotId, "documents_only");

        try
        {
            return CheckFreshnessCheapCore(store, metadata, mode, gitRootOverride: null, checkedAt,
                store.LoadBuildInputs(snapshotId), isPrecheck: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return new FreshnessStamp("unknown", "skipped", 0, [], checkedAt, snapshotId, "documents_only");
        }
    }

    private static FreshnessStamp CheckFreshnessCheapCore(
        SqliteIndexStore store,
        SnapshotRow metadata,
        FreshnessMode mode,
        string? gitRootOverride,
        DateTime checkedAt,
        IReadOnlyDictionary<string, string> storedBuildInputs,
        bool isPrecheck)
    {
        var snapshotId = metadata.SnapshotId;
        var gitRoot = gitRootOverride ?? metadata.GitRoot;
        var selectedAtUtc = metadata.SelectedAtUtc;
        var versionsByPath = store.GetSourceDocumentVersionIdsByPath(snapshotId);

        var changed = new List<string>();
        foreach (var (relativePath, storedVersionId) in versionsByPath)
        {
            // An MSBuild-written intermediate item has a virtual ~generated id and no file in
            // the repository. Only a workspace load can read it (CheckDocuments).
            if (GeneratedDocumentIdentity.IsGeneratedPath(relativePath))
                continue;

            var fullPath = Path.GetFullPath(Path.Combine(gitRoot, relativePath));

            if (!File.Exists(fullPath))
            {
                changed.Add(relativePath);
                continue;
            }

            var lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
            if (mode == FreshnessMode.Auto)
            {
                if (lastWriteUtc <= selectedAtUtc)
                    continue;
                changed.Add(relativePath);
                continue;
            }

            var rawBytes = File.ReadAllBytes(fullPath);
            if (!WorkspaceInfo.TryNormalizeSourceBytesForFreshnessCheck(rawBytes, out var normalized))
            {
                // File is no longer valid UTF-8/UTF-16 text (e.g. replaced with
                // binary, or re-saved in a different encoding) since it was
                // indexed. That is a genuine content change, not a crash.
                changed.Add(relativePath);
                continue;
            }

            var currentHash = DocumentVersionId.Compute(new DocumentId(relativePath), normalized).Hash;
            // document_version_id is persisted as "{documentId}:{contentHash}"
            // (Migration_016); the hash is always the substring after the
            // final colon, since content_hash itself never contains one.
            var storedHash = storedVersionId[(storedVersionId.LastIndexOf(':') + 1)..];
            if (!string.Equals(currentHash, storedHash, StringComparison.Ordinal))
                changed.Add(relativePath);
        }

        changed.AddRange(WalkUntrackedFiles(gitRoot, versionsByPath.Keys, selectedAtUtc, storedBuildInputs, mode, isPrecheck));
        changed.Sort(StringComparer.Ordinal);

        var method = mode == FreshnessMode.Hash ? "stat+hash" : "stat";
        var state = changed.Count == 0 ? "fresh" : "stale";
        return new FreshnessStamp(state, method, changed.Count, changed, checkedAt, snapshotId, "documents_only");
    }

    public static FreshnessResult CheckFreshness(WorkspaceInfo current, SqliteIndexStore store)
    {
        var storageManifest = store.LoadLatestSnapshot(current.Id.Value);

        if (storageManifest == null)
            return new FreshnessResult(false, [
                    new SnapshotMismatch(MismatchKind.VersionChanged, "Workspace has never been indexed : no snapshot manifest found.", null, null)
                ]);

        var richManifest = SnapshotManifest.FromStorageManifest(storageManifest);
        return CheckFreshness(current, richManifest);
    }

    public static FreshnessResult CheckFreshness(WorkspaceInfo current, SnapshotManifest? stored)
    {
        if (stored == null)
            return new FreshnessResult(false, [
                    new SnapshotMismatch(MismatchKind.VersionChanged, "Workspace has never been indexed : no snapshot manifest found.", null, null)
                ]);

        var mismatches = new List<SnapshotMismatch>();
        mismatches.AddRange(CheckWorkspaceIdentity(current, stored));
        mismatches.AddRange(CheckDocuments(current, stored));
        mismatches.AddRange(CheckSdkAndCompiler(current, stored));
        mismatches.AddRange(CheckTargetFrameworks(current, stored));
        mismatches.AddRange(CheckAssemblyNames(current, stored));
        mismatches.AddRange(CheckInternalsVisibleTo(current, stored));
        mismatches.AddRange(CheckProjectGraph(current, stored));
        mismatches.AddRange(CheckUnloadedProjects(current, stored));
        mismatches.AddRange(CheckMetadataReferences(current, stored));
        mismatches.AddRange(CheckCompilationOptions(current, stored));
        mismatches.AddRange(CheckProjectDocumentMembership(current, stored));
        mismatches.AddRange(CheckExtractorVersion(current, stored));
        mismatches.AddRange(CheckFactGeneration(stored));

        AddConfigurationMismatch(current, stored, stored.Completeness?.SkippedAdapters.ToHashSet(StringComparer.Ordinal), stored.Completeness?.AnalyzersSkipped ?? false, mismatches);
        return new FreshnessResult(mismatches.Count == 0, mismatches.AsReadOnly());
    }

    internal static readonly SnapshotMismatch MissingGeneratedInventory =
        new(MismatchKind.VersionChanged, "The snapshot lacks generated document inventory.", null, null);

    public static IReadOnlyList<SnapshotMismatch> GetFullRebuildMismatches(WorkspaceInfo current, SnapshotManifest stored, IReadOnlySet<string>? skipAdapters = null, bool skipAnalyzers = false)
    {
        if (stored.Completeness?.GeneratedTreesIncluded != true)
            return [MissingGeneratedInventory, .. CheckFactGeneration(stored)];

        var membershipMismatches = CheckProjectDocumentMembership(current, stored).ToList();
        if (stored.ConfigurationHash != null && stored.ExcludedDocumentsFingerprints.Values.All(x => x != null) && current.ExcludedDocumentsFingerprints.Values.All(x => x != null) &&
            string.Equals(stored.ConfigurationHash, SnapshotIdentity.CreateConfigurationHash(current, skipAdapters, skipAnalyzers), StringComparison.Ordinal))
        {
            membershipMismatches.AddRange(CheckExtractorVersion(current, stored));
            membershipMismatches.AddRange(CheckFactGeneration(stored));
            return membershipMismatches;
        }

        var mismatches = new List<SnapshotMismatch>();
        mismatches.AddRange(CheckWorkspaceIdentity(current, stored));
        mismatches.AddRange(CheckSdkAndCompiler(current, stored));
        mismatches.AddRange(CheckTargetFrameworks(current, stored));
        mismatches.AddRange(CheckAssemblyNames(current, stored));
        mismatches.AddRange(CheckInternalsVisibleTo(current, stored));
        mismatches.AddRange(CheckProjectGraph(current, stored));
        mismatches.AddRange(CheckUnloadedProjects(current, stored));
        mismatches.AddRange(CheckMetadataReferences(current, stored));
        mismatches.AddRange(CheckCompilationOptions(current, stored));
        mismatches.AddRange(membershipMismatches);
        mismatches.AddRange(CheckExtractorVersion(current, stored));
        mismatches.AddRange(CheckFactGeneration(stored));
        AddConfigurationMismatch(current, stored, skipAdapters, skipAnalyzers, mismatches);
        return mismatches;
    }

    private static void AddConfigurationMismatch(WorkspaceInfo current, SnapshotManifest stored, IReadOnlySet<string>? skipAdapters, bool skipAnalyzers, List<SnapshotMismatch> mismatches)
    {
        if (stored.ConfigurationHash == null || stored.ExcludedDocumentsFingerprints.Values.Any(x => x == null) || current.ExcludedDocumentsFingerprints.Values.Any(x => x == null) ||
            !string.Equals(stored.ConfigurationHash, SnapshotIdentity.CreateConfigurationHash(current, skipAdapters, skipAnalyzers), StringComparison.Ordinal))
        {
            if (mismatches.Count == 0)
                mismatches.Add(new SnapshotMismatch(MismatchKind.VersionChanged, "Configuration inputs changed.", null, null));
        }
    }

    /// <summary>
    /// Checks whether an incremental index run can be safely skipped without loading the workspace.
    /// Compares build-input content and uses the read-path hash check for documents.
    /// </summary>
    public static SnapshotRow? CanSkipIncrementalIndex(SqliteIndexStore store, WorkspaceId workspaceId, string gitRoot, IOutputSink? output = null, bool skipAnalyzers = false, IReadOnlySet<string>? skipAdapters = null)
    {
        var built = store.LoadSelectedLatestSnapshot(workspaceId.Value);
        if (built is null)
            return null;

        var buildInputs = new WorkspaceBuildInputs(gitRoot, built, CancellationToken.None);
        return CanSkipIncrementalIndex(store, built, gitRoot, buildInputs, output, skipAnalyzers, skipAdapters);
    }

    internal static SnapshotRow? CanSkipIncrementalIndex(SqliteIndexStore store, SnapshotRow built, string gitRoot,
        WorkspaceBuildInputs buildInputs, IOutputSink? output, bool skipAnalyzers = false, IReadOnlySet<string>? skipAdapters = null)
    {
        try
        {
            if (!built.GeneratedTreesIncluded || built.ConfigurationHash == null || built.AnalyzersSkipped != skipAnalyzers ||
                built.DatabaseSchemaVersion < VersionConstants.MinimumFactGeneration ||
                !built.SkippedAdapters.ToHashSet(StringComparer.Ordinal).SetEquals(skipAdapters ?? new HashSet<string>(StringComparer.Ordinal)))
                return null;

            var excluded = store.GetBindingIncompleteness(built.SnapshotId)
                .Where(x => x.Reason == BindingIncompletenessReason.ExcludedDocument && x.DocumentPath != null)
                .GroupBy(x => x.ProjectName, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.DocumentPath!).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            foreach (var project in built.Projects.GroupBy(x => x.Name, StringComparer.Ordinal))
            {
                var storedFingerprint = project.First().ExcludedDocumentsFingerprint;
                var currentFingerprint = WorkspaceInfo.FingerprintExcludedDocuments(excluded.GetValueOrDefault(project.Key) ?? [], gitRoot);
                if (storedFingerprint == null || currentFingerprint == null || storedFingerprint != currentFingerprint)
                    return null;
            }

            var storedBuildInputs = store.LoadBuildInputs(built.SnapshotId);
            if (!buildInputs.Matches(storedBuildInputs))
                return null;

            var stamp = CheckFreshnessCheapCore(store, built, FreshnessMode.Hash, gitRoot, DateTime.UtcNow, storedBuildInputs, isPrecheck: true);
            if (stamp.State != "fresh")
                return null;

            if (!string.Equals(built.ExtractorVersion, VersionConstants.ExtractorVersion, StringComparison.Ordinal))
                return null;

            if (!string.Equals(built.CompilerVersion, WorkspaceInfo.CurrentCompilerVersion.ToString(), StringComparison.Ordinal))
                return null;

            if (!string.Equals(built.SdkVersion, WorkspaceInfo.QuerySdkVersion(output), StringComparison.Ordinal))
                return null;

            if (store.HasStaleExtractorVersions(built.SnapshotId, ExtractorRegistry.AllVersions))
                return null;

            return built;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static IEnumerable<string> WalkUntrackedFiles(
        string gitRoot,
        IEnumerable<string> knownDocumentPaths,
        DateTime selectedAtUtc,
        IReadOnlyDictionary<string, string> storedBuildInputs,
        FreshnessMode mode,
        bool isPrecheck)
    {
        var normalizedRoot = PathNormalizer.NormalizeRoot(gitRoot);
        var recordedInputs = new RecordedBuildInputs(storedBuildInputs, normalizedRoot);
        var knownDocuments = new HashSet<string>(knownDocumentPaths, PathNormalizer.PathComparer);
        foreach (var (currentDir, _) in WalkInputDirectories(normalizedRoot, includeObj: false))
        {
            var dirLastWriteUtc = Directory.GetLastWriteTimeUtc(currentDir);
            foreach (var fullPath in Directory.EnumerateFiles(currentDir, "*", WalkEnumerationOptions))
            {
                if (!recordedInputs.IsSnapshotInput(fullPath) &&
                    !(isPrecheck && RecordedBuildInputs.IsPrecheckOnlyInput(fullPath)))
                    continue;

                var relativePath = PathNormalizer.ToGitRelativeFromNormalizedRoot(fullPath, normalizedRoot);
                if (knownDocuments.Contains(relativePath))
                    continue;

                var isNewer = File.GetLastWriteTimeUtc(fullPath) > selectedAtUtc;
                var isChanged = recordedInputs.TryGetHash(relativePath, out var storedHash)
                    ? isNewer && (mode != FreshnessMode.Hash ||
                                  !string.Equals(WorkspaceBuildInputs.TryHashFile(fullPath), storedHash, StringComparison.Ordinal))
                    : isNewer || dirLastWriteUtc > selectedAtUtc;
                if (isChanged)
                    yield return relativePath;
            }
        }
    }

    internal static readonly EnumerationOptions WalkEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static IEnumerable<(string Path, bool IsObj)> WalkInputDirectories(string normalizedRoot, bool includeObj)
    {
        var dirs = new Stack<string>();
        dirs.Push(normalizedRoot + Path.DirectorySeparatorChar);
        while (dirs.Count > 0)
        {
            var currentDir = dirs.Pop();
            yield return (currentDir, false);

            foreach (var subDir in Directory.EnumerateDirectories(currentDir, "*", WalkEnumerationOptions))
            {
                var relSubDir = PathNormalizer.ToGitRelativeFromNormalizedRoot(subDir, normalizedRoot);
                if (relSubDir.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    relSubDir.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (BuildOutputPaths.IsBuildOutputPath(relSubDir + "/"))
                {
                    if (includeObj && Path.GetFileName(subDir).Equals("obj", StringComparison.OrdinalIgnoreCase))
                        yield return (subDir, true);
                    continue;
                }

                dirs.Push(subDir);
            }
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckWorkspaceIdentity(WorkspaceInfo current, SnapshotManifest stored)
    {
        if (current.Id.Value != stored.WorkspaceId.Value)
            yield return new SnapshotMismatch(MismatchKind.SdkChanged, $"Workspace identity mismatch: current '{current.Id.Value}' vs stored '{stored.WorkspaceId.Value}'.", null, $"{current.Id.Value} → {stored.WorkspaceId.Value}");
    }

    /// <summary>
    ///     Compares every compile item of the loaded workspace with the stored snapshot.
    ///     Source-generator output is skipped: a workspace that did not run the generators
    ///     has none of it. Generated-looking source files and MSBuild-written intermediate
    ///     items are compile items, so they are compared.
    /// </summary>
    private static IEnumerable<SnapshotMismatch> CheckDocuments(WorkspaceInfo current, SnapshotManifest stored)
    {
        var currentDocs = current.Documents;
        var storedDocs = stored.DocumentVersions;
        var currentGenerator = current.GeneratorOriginDocuments;
        var storedGenerator = stored.GeneratorOriginDocuments;

        foreach (var (docId, _) in storedDocs)
        {
            if (currentGenerator.Contains(docId) || storedGenerator.Contains(docId))
                continue;
            if (!currentDocs.ContainsKey(docId)) yield return new SnapshotMismatch(MismatchKind.DocumentRemoved, $"Document removed: '{docId}'.", docId, null);
        }

        foreach (var (docId, currentHash) in currentDocs)
        {
            if (currentGenerator.Contains(docId) || storedGenerator.Contains(docId))
                continue;
            if (!storedDocs.TryGetValue(docId, out var storedHash))
                yield return new SnapshotMismatch(MismatchKind.DocumentAdded, $"Document added: '{docId}'.", docId, $"hash (new) = {currentHash}");
            else if (currentHash != storedHash) yield return new SnapshotMismatch(MismatchKind.DocumentModified, $"Document content changed: '{docId}'.", docId, $"hash {storedHash} → {currentHash}");
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckSdkAndCompiler(WorkspaceInfo current, SnapshotManifest stored)
    {
        if (!string.Equals(current.SdkVersion, stored.SdkVersion, StringComparison.Ordinal)) yield return new SnapshotMismatch(MismatchKind.SdkChanged, ".NET SDK version changed.", null, $"{stored.SdkVersion} → {current.SdkVersion}");

        var currentCompiler = current.CompilerVersion.ToString();
        if (!string.Equals(currentCompiler, stored.CompilerVersion, StringComparison.Ordinal)) yield return new SnapshotMismatch(MismatchKind.CompilerChanged, "Roslyn compiler version changed.", null, $"{stored.CompilerVersion} → {currentCompiler}");
    }

    private static IEnumerable<SnapshotMismatch> CheckTargetFrameworks(WorkspaceInfo current, SnapshotManifest stored)
    {
        var currentTfms = current.TargetFrameworks;
        var storedTfms = stored.TargetFrameworks;

        foreach (var (projName, _) in storedTfms)
            if (!currentTfms.ContainsKey(projName))
                yield return new SnapshotMismatch(MismatchKind.ProjectRemoved, $"Project removed: '{projName}'.", null, projName);

        foreach (var (projName, currentTfm) in currentTfms)
            if (!storedTfms.TryGetValue(projName, out var storedTfm))
                yield return new SnapshotMismatch(MismatchKind.ProjectAdded, $"Project added: '{projName}'.", null, projName);
            else if (!string.Equals(currentTfm, storedTfm, StringComparison.Ordinal)) yield return new SnapshotMismatch(MismatchKind.TargetFrameworkChanged, $"Target framework changed for project '{projName}'.", null, $"{storedTfm} → {currentTfm}");
    }

    private static IEnumerable<SnapshotMismatch> CheckAssemblyNames(WorkspaceInfo current, SnapshotManifest stored)
    {
        var currentNames = current.AssemblyNames;
        var storedNames = stored.AssemblyNames;

        // Only projects present in both sides are compared. A project absent
        // from the stored map means its value was null (pre-034 snapshot:
        // unknown, not different) or the project itself is gone — project
        // removal is reported by CheckTargetFrameworks.
        foreach (var (projName, currentName) in currentNames)
        {
            if (!storedNames.TryGetValue(projName, out var storedName))
                continue;

            if (!string.Equals(currentName, storedName, StringComparison.Ordinal)) yield return new SnapshotMismatch(MismatchKind.AssemblyNameChanged, $"Assembly name changed for project '{projName}'.", null, $"{storedName} → {currentName}");
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckInternalsVisibleTo(WorkspaceInfo current, SnapshotManifest stored)
    {
        foreach (var projName in current.TargetFrameworks.Keys)
        {
            if (!stored.TargetFrameworks.ContainsKey(projName))
                continue;

            var currentSet = current.InternalsVisibleTo.TryGetValue(projName, out var c)
                ? c.ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var storedSet = stored.InternalsVisibleTo.TryGetValue(projName, out var s)
                ? s.ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            if (currentSet.SetEquals(storedSet))
                continue;

            var added = currentSet.Except(storedSet).OrderBy(t => t, StringComparer.Ordinal).ToList();
            var removed = storedSet.Except(currentSet).OrderBy(t => t, StringComparer.Ordinal).ToList();
            yield return new SnapshotMismatch(
                MismatchKind.InternalsVisibleToChanged,
                $"InternalsVisibleTo targets changed for project '{projName}'.",
                null,
                FormatSetDifference(added, removed));
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckProjectGraph(WorkspaceInfo current, SnapshotManifest stored)
    {
        var currentGraph = current.ProjectGraph;
        var storedGraph = stored.ProjectGraph;

        var allProjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in currentGraph.Keys) allProjects.Add(k);
        foreach (var k in storedGraph.Keys) allProjects.Add(k);

        foreach (var projName in allProjects)
        {
            var currentRefs = currentGraph.TryGetValue(projName, out var c)
                ? c
                : ImmutableHashSet<string>.Empty;
            var storedRefs = storedGraph.TryGetValue(projName, out var s)
                ? s
                : [];

            if (!currentRefs.SetEquals(storedRefs))
            {
                var added = currentRefs.Except(storedRefs).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var removed = storedRefs.Except(currentRefs).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var detail = FormatSetDifference(added, removed);
                yield return new SnapshotMismatch(MismatchKind.ProjectReferenceChanged, $"Project references changed for '{projName}'.", null, detail);
            }
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckUnloadedProjects(WorkspaceInfo current, SnapshotManifest stored)
    {
        var added = current.UnloadedProjects
            .Except(stored.UnloadedProjects, PathNormalizer.PathComparer).Order(StringComparer.Ordinal).ToList();
        var removed = stored.UnloadedProjects
            .Except(current.UnloadedProjects, PathNormalizer.PathComparer).Order(StringComparer.Ordinal).ToList();
        if (added.Count > 0 || removed.Count > 0)
            yield return new SnapshotMismatch(
                MismatchKind.UnloadedProjectsChanged, "The set of unloaded C# projects changed.", null, FormatSetDifference(added, removed));
    }

    private static string FormatSetDifference(IReadOnlyList<string> added, IReadOnlyList<string> removed, int limit = 20)
    {
        static string FormatList(IReadOnlyList<string> items, int lim)
        {
            if (items.Count == 0) return "[]";
            var shown = items.Take(lim).ToList();
            var suffix = items.Count > lim ? $", … +{items.Count - lim} more" : "";
            return $"[{string.Join(", ", shown)}{suffix}]";
        }
        return $"added={FormatList(added, limit)} removed={FormatList(removed, limit)}";
    }

    private static IEnumerable<SnapshotMismatch> CheckMetadataReferences(WorkspaceInfo current, SnapshotManifest stored)
    {
        var currentRefs = current.MetadataReferenceIdentities;
        var storedRefs = stored.MetadataReferenceIdentities;

        // Only projects present in both sides are compared. A project absent
        // from the stored map means its value was null (pre-027 snapshot:
        // unknown, not different) or the project itself is gone — project
        // removal is reported by CheckTargetFrameworks.
        foreach (var (projName, currentIds) in currentRefs)
        {
            if (!storedRefs.TryGetValue(projName, out var storedIds))
                continue;

            var currentSet = currentIds.ToHashSet(StringComparer.Ordinal);
            var storedSet = storedIds.ToHashSet(StringComparer.Ordinal);
            if (!currentSet.SetEquals(storedSet))
            {
                var added = currentSet.Except(storedSet).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var removed = storedSet.Except(currentSet).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var detail = FormatSetDifference(added, removed);
                yield return new SnapshotMismatch(MismatchKind.MetadataReferencesChanged, $"Metadata references changed for '{projName}'.", null, detail);
            }
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckCompilationOptions(WorkspaceInfo current, SnapshotManifest stored)
    {
        var currentOpts = current.CompilationOptionsFingerprints;
        var storedOpts = stored.CompilationOptionsFingerprints;

        // Same unknown-not-different semantics as CheckMetadataReferences: a
        // project absent from the stored map is skipped, not reported.
        foreach (var (projName, currentFingerprint) in currentOpts)
        {
            if (!storedOpts.TryGetValue(projName, out var storedFingerprint))
                continue;

            if (!string.Equals(currentFingerprint, storedFingerprint, StringComparison.Ordinal))
                yield return new SnapshotMismatch(MismatchKind.CompilationOptionsChanged, $"Compilation options changed for project '{projName}'.", null, $"{storedFingerprint} → {currentFingerprint}");
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckProjectDocumentMembership(WorkspaceInfo current, SnapshotManifest stored)
    {
        var storedDocumentPaths = new HashSet<string>(stored.DocumentVersions.Keys.Select(d => d.RelativePath), StringComparer.Ordinal);
        var currentDocumentPaths = new HashSet<string>(current.Documents.Keys.Select(d => d.RelativePath), StringComparer.Ordinal);

        // Only a path present in both snapshots can be a membership change: an
        // added file is absent from the stored set and a deleted file from the
        // current one, and both stay on the incremental document path.
        foreach (var (projName, currentPaths) in current.ProjectDocuments)
        {
            if (!stored.ProjectDocuments.TryGetValue(projName, out var storedPaths))
                continue;

            var currentSet = currentPaths.ToHashSet(StringComparer.Ordinal);
            var storedSet = storedPaths.ToHashSet(StringComparer.Ordinal);
            if (currentSet.SetEquals(storedSet))
                continue;

            var added = currentSet.Except(storedSet)
                .Where(path => storedDocumentPaths.Contains(path) && currentDocumentPaths.Contains(path))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
            var removed = storedSet.Except(currentSet)
                .Where(path => storedDocumentPaths.Contains(path) && currentDocumentPaths.Contains(path))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();

            if (added.Count == 0 && removed.Count == 0)
                continue;

            yield return new SnapshotMismatch(MismatchKind.ProjectDocumentsChanged, $"Document membership changed for project '{projName}'.", null, FormatSetDifference(added, removed));
        }
    }

    private static IEnumerable<SnapshotMismatch> CheckExtractorVersion(WorkspaceInfo current, SnapshotManifest stored)
    {
        if (!string.Equals(current.ExtractorVersion, stored.ExtractorVersion, StringComparison.Ordinal))
            yield return new SnapshotMismatch(MismatchKind.VersionChanged, "Extractor version changed.", null, $"{stored.ExtractorVersion} → {current.ExtractorVersion}");
    }

    private static IEnumerable<SnapshotMismatch> CheckFactGeneration(SnapshotManifest stored)
    {
        if (stored.DatabaseSchemaVersion < VersionConstants.MinimumFactGeneration)
            yield return new SnapshotMismatch(MismatchKind.VersionChanged, "Snapshot was built before the minimum extraction fact generation.", null,
                $"schema v{stored.DatabaseSchemaVersion} → v{VersionConstants.MinimumFactGeneration}");
    }

    public sealed record FreshnessResult(bool IsFresh, IReadOnlyList<SnapshotMismatch> Mismatches);
}
