using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Workspace;

internal sealed class WarmWorkspaceCache : IDisposable
{
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idleTimeout;
    private readonly Func<IOutputSink, WorkspaceLoader>? _loaderFactory;
    private WarmWorkspaceEntry? _idleEntry;
    private WarmWorkspaceLease? _activeLease;
    private ITimer? _idleTimer;
    private long _idleSinceTimestamp;
    private bool _disposed;

    internal WarmWorkspaceCache(TimeProvider? timeProvider = null, TimeSpan? idleTimeout = null, Func<IOutputSink, WorkspaceLoader>? loaderFactory = null)
    {
        if (idleTimeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _loaderFactory = loaderFactory;
        _idleTimer = _timeProvider.CreateTimer(OnIdleTimerFired, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal bool HasCachedWorkspace
    {
        get
        {
            lock (_gate)
                return _idleEntry is not null;
        }
    }

    internal bool HasActiveLease
    {
        get
        {
            lock (_gate)
                return _activeLease is not null;
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    internal WorkspaceLoader? CreateLoaderOrNull(IOutputSink sink) => _loaderFactory?.Invoke(sink);

    internal void TouchIfCached(string canonicalSolutionPath, bool skipAnalyzers)
    {
        lock (_gate)
        {
            if (_disposed || _activeLease is not null || _idleEntry is null || !_idleEntry.MatchesKey(canonicalSolutionPath, skipAnalyzers))
                return;
            _idleSinceTimestamp = _timeProvider.GetTimestamp();
            _idleTimer?.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    internal WarmWorkspaceLease AcquireLease(string canonicalSolutionPath, bool skipAnalyzers, bool bypassCache)
    {
        WarmWorkspaceEntry? toDispose = null;
        WarmWorkspaceLease lease;
        lock (_gate)
        {
            if (_disposed || _activeLease is not null)
                return WarmWorkspaceLease.Detached();

            _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var existing = _idleEntry;
            _idleEntry = null;
            if (!bypassCache && existing is not null && existing.MatchesKey(canonicalSolutionPath, skipAnalyzers))
            {
                lease = new WarmWorkspaceLease(this, existing);
            }
            else
            {
                toDispose = existing;
                lease = new WarmWorkspaceLease(this, entry: null);
            }
            _activeLease = lease;
        }
        toDispose?.Loader.Dispose();
        return lease;
    }

    internal void ReleaseLease(WarmWorkspaceLease lease)
    {
        WarmWorkspaceEntry? toDispose = null;
        lock (_gate)
        {
            if (ReferenceEquals(_activeLease, lease))
                _activeLease = null;

            if (_disposed)
            {
                toDispose = lease.DetachEntry();
            }
            else if (lease.IsCommitted && lease.Entry is { } committed)
            {
                _idleEntry = committed;
                lease.ClearEntryReference();
                _idleSinceTimestamp = _timeProvider.GetTimestamp();
                _idleTimer?.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
            }
            else
            {
                toDispose = lease.DetachEntry();
            }
        }
        toDispose?.Loader.Dispose();
    }

    private static void OnIdleTimerFired(object? state)
    {
        var cache = (WarmWorkspaceCache)state!;
        WarmWorkspaceEntry? toDispose = null;
        lock (cache._gate)
        {
            if (cache._disposed || cache._activeLease is not null || cache._idleEntry is null)
                return;
            var elapsed = cache._timeProvider.GetElapsedTime(cache._idleSinceTimestamp);
            if (elapsed < cache._idleTimeout)
            {
                var remaining = cache._idleTimeout - elapsed;
                cache._idleTimer?.Change(remaining >= TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
                return;
            }
            toDispose = cache._idleEntry;
            cache._idleEntry = null;
        }
        if (toDispose is not null)
        {
            try
            {
                toDispose.Loader.Dispose();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        WarmWorkspaceEntry? toDispose;
        ITimer? timer;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            toDispose = _idleEntry;
            _idleEntry = null;
            timer = _idleTimer;
            _idleTimer = null;
        }
        timer?.Dispose();
        toDispose?.Loader.Dispose();
    }
}

internal sealed class WarmWorkspaceLease : IDisposable
{
    private readonly WarmWorkspaceCache? _cache;
    private WarmWorkspaceEntry? _entry;
    private bool _committed;
    private bool _disposed;

    internal WarmWorkspaceLease(WarmWorkspaceCache cache, WarmWorkspaceEntry? entry)
    {
        _cache = cache;
        _entry = entry;
    }

    private WarmWorkspaceLease()
    {
    }

    internal static WarmWorkspaceLease Detached() => new();

    internal WarmWorkspaceEntry? Entry => _entry;

    internal bool IsCommitted => _committed;

    internal bool CanCache => _cache is not null;

    internal void EvictBorrowed()
    {
        var entry = _entry;
        _entry = null;
        _committed = false;
        entry?.Loader.Dispose();
    }

    internal void CommitWarmUpdate(Solution updatedSolution, IReadOnlyList<(string FullPath, string ContentHash)> updatedFiles)
    {
        if (_cache is null || _entry is null)
            return;
        _entry.ApplyWarmUpdate(updatedSolution, updatedFiles);
        _committed = true;
    }

    internal void CommitNewEntry(WarmWorkspaceEntry newEntry)
    {
        if (_cache is null)
        {
            newEntry.Loader.Dispose();
            return;
        }
        if (_entry is not null && !ReferenceEquals(_entry, newEntry))
            _entry.Loader.Dispose();
        _entry = newEntry;
        _committed = true;
    }

    internal WarmWorkspaceEntry? DetachEntry()
    {
        var entry = _entry;
        _entry = null;
        _committed = false;
        return entry;
    }

    internal void ClearEntryReference()
    {
        _entry = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_cache is not null)
            _cache.ReleaseLease(this);
        else
            DetachEntry()?.Loader.Dispose();
    }
}

internal sealed class WarmWorkspaceEntry
{
    internal sealed record TrackedDocumentState(string FullPath, ImmutableArray<RoslynDocumentId> DocumentIds, string ContentHash);

    internal readonly record struct MetadataFileStamp(long Length, DateTime LastWriteTimeUtc);

    internal sealed record WarmReuseResult(Solution UpdatedSolution, IReadOnlyList<(string FullPath, string ContentHash)> UpdatedFiles);

    private WarmWorkspaceEntry(
        WorkspaceLoader loader,
        string canonicalSolutionPath,
        string gitRoot,
        string normalizedRoot,
        bool skipAnalyzers,
        string sdkVersion,
        Solution solution,
        IReadOnlyDictionary<string, string> buildInputs,
        RecordedBuildInputs recordedInputs,
        IReadOnlyDictionary<string, int> analyzerLoadFailures,
        IReadOnlyList<string> analyzerLoadWarnings,
        IReadOnlyDictionary<string, ImmutableArray<string>> metadataReferenceIdentities,
        IReadOnlyDictionary<string, ImmutableArray<string>> analyzerReferenceIdentities,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> analyzerConfigHashes,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> additionalFileHashes,
        IReadOnlyDictionary<string, MetadataFileStamp> metadataReferenceFileStamps,
        IReadOnlyList<string> walkRoots,
        HashSet<string> knownDiskCsFiles,
        Dictionary<string, string> trackedNonCsInputHashes,
        Dictionary<string, string> externalBuildInputHashes,
        Dictionary<string, string> excludedDocumentHashes,
        Dictionary<string, string> intermediateDocumentHashes,
        Dictionary<string, TrackedDocumentState> trackedSourceFiles)
    {
        Loader = loader;
        CanonicalSolutionPath = canonicalSolutionPath;
        GitRoot = gitRoot;
        NormalizedRoot = normalizedRoot;
        SkipAnalyzers = skipAnalyzers;
        SdkVersion = sdkVersion;
        Solution = solution;
        BuildInputs = buildInputs;
        RecordedInputs = recordedInputs;
        AnalyzerLoadFailures = analyzerLoadFailures;
        AnalyzerLoadWarnings = analyzerLoadWarnings;
        MetadataReferenceIdentities = metadataReferenceIdentities;
        AnalyzerReferenceIdentities = analyzerReferenceIdentities;
        AnalyzerConfigHashes = analyzerConfigHashes;
        AdditionalFileHashes = additionalFileHashes;
        MetadataReferenceFileStamps = metadataReferenceFileStamps;
        WalkRoots = walkRoots;
        KnownDiskCsFiles = knownDiskCsFiles;
        TrackedNonCsInputHashes = trackedNonCsInputHashes;
        ExternalBuildInputHashes = externalBuildInputHashes;
        ExcludedDocumentHashes = excludedDocumentHashes;
        IntermediateDocumentHashes = intermediateDocumentHashes;
        TrackedSourceFiles = trackedSourceFiles;
    }

    internal WorkspaceLoader Loader { get; }

    internal string CanonicalSolutionPath { get; }

    internal string GitRoot { get; }

    internal string NormalizedRoot { get; }

    internal bool SkipAnalyzers { get; }

    internal string SdkVersion { get; }

    internal Solution Solution { get; private set; }

    internal IReadOnlyDictionary<string, string> BuildInputs { get; }

    internal RecordedBuildInputs RecordedInputs { get; }

    internal IReadOnlyDictionary<string, int> AnalyzerLoadFailures { get; }

    internal IReadOnlyList<string> AnalyzerLoadWarnings { get; }

    internal IReadOnlyDictionary<string, ImmutableArray<string>> MetadataReferenceIdentities { get; }

    internal IReadOnlyDictionary<string, ImmutableArray<string>> AnalyzerReferenceIdentities { get; }

    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> AnalyzerConfigHashes { get; }

    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> AdditionalFileHashes { get; }

    internal IReadOnlyDictionary<string, MetadataFileStamp> MetadataReferenceFileStamps { get; }

    internal IReadOnlyList<string> WalkRoots { get; }

    internal HashSet<string> KnownDiskCsFiles { get; }

    internal Dictionary<string, string> TrackedNonCsInputHashes { get; }

    internal Dictionary<string, string> ExternalBuildInputHashes { get; }

    internal Dictionary<string, string> ExcludedDocumentHashes { get; }

    internal Dictionary<string, string> IntermediateDocumentHashes { get; }

    internal Dictionary<string, TrackedDocumentState> TrackedSourceFiles { get; }

    internal bool MatchesKey(string canonicalSolutionPath, bool skipAnalyzers) =>
        string.Equals(CanonicalSolutionPath, canonicalSolutionPath, StringComparison.Ordinal) && SkipAnalyzers == skipAnalyzers;

    internal void ApplyWarmUpdate(Solution updatedSolution, IReadOnlyList<(string FullPath, string ContentHash)> updatedFiles)
    {
        Solution = updatedSolution;
        foreach (var (fullPath, contentHash) in updatedFiles)
            TrackedSourceFiles[fullPath] = TrackedSourceFiles[fullPath] with { ContentHash = contentHash };
    }

    internal static bool HasUnresolvedAnalyzerReferences(Solution solution) =>
        solution.Projects.SelectMany(static p => p.AnalyzerReferences).Any(static r => r is UnresolvedAnalyzerReference);

    internal static WarmWorkspaceEntry? TryCreate(
        WorkspaceLoader loader,
        string canonicalSolutionPath,
        string gitRoot,
        bool skipAnalyzers,
        Solution solution,
        WorkspaceInfo workspaceInfo,
        IReadOnlyDictionary<string, string> buildInputs,
        IReadOnlyDictionary<string, int> analyzerLoadFailures,
        IReadOnlyList<string> analyzerLoadWarnings,
        CancellationToken cancellationToken)
    {
        try
        {
            var fullGitRoot = Path.GetFullPath(gitRoot);
            var normalizedRoot = PathNormalizer.NormalizeRoot(fullGitRoot);
            var buildInputsCopy = new Dictionary<string, string>(buildInputs, PathNormalizer.PathComparer);
            var recordedInputs = new RecordedBuildInputs(buildInputsCopy, normalizedRoot);

            var walkRoots = new List<string> { normalizedRoot };
            foreach (var project in solution.Projects)
            {
                if (string.IsNullOrEmpty(project.FilePath))
                    continue;
                var projectDir = Path.GetDirectoryName(Path.GetFullPath(project.FilePath));
                if (projectDir is null || PathNormalizer.TryGetRelativePathInside(projectDir, normalizedRoot) is not null)
                    continue;
                var normalizedProjectDir = PathNormalizer.NormalizeRoot(projectDir);
                if (walkRoots.Any(existing =>
                        PathNormalizer.PathComparer.Equals(existing, normalizedProjectDir) ||
                        PathNormalizer.TryGetRelativePathInside(normalizedProjectDir, existing) is not null))
                    continue;
                walkRoots.RemoveAll(existing =>
                    PathNormalizer.TryGetRelativePathInside(existing, normalizedProjectDir) is not null);
                walkRoots.Add(normalizedProjectDir);
            }

            var knownDiskCsFiles = new HashSet<string>(PathNormalizer.PathComparer);
            var trackedNonCsInputHashes = new Dictionary<string, string>(PathNormalizer.PathComparer);
            var externalBuildInputHashes = new Dictionary<string, string>(PathNormalizer.PathComparer);

            foreach (var root in walkRoots)
            {
                var isExternalRoot = !PathNormalizer.PathComparer.Equals(root, normalizedRoot);
                foreach (var (currentDir, isObj) in WorkspaceFreshness.WalkInputDirectories(root, includeObj: isExternalRoot))
                {
                    if (isObj)
                    {
                        foreach (var fullPath in Directory.EnumerateFiles(currentDir, "project.assets.json", WorkspaceBuildInputs.ObjAssetsEnumerationOptions))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!Path.GetFileName(fullPath).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var normalizedFull = Path.GetFullPath(fullPath);
                            var hash = WorkspaceBuildInputs.TryHashFile(normalizedFull);
                            if (hash is null)
                                return null;
                            externalBuildInputHashes[normalizedFull] = hash;
                        }
                        continue;
                    }

                    foreach (var fullPath in Directory.EnumerateFiles(currentDir, "*", WorkspaceFreshness.WalkEnumerationOptions))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var normalizedFull = Path.GetFullPath(fullPath);
                        if (isExternalRoot && WorkspaceBuildInputs.IsBuildInputPath(normalizedFull))
                        {
                            var hash = WorkspaceBuildInputs.TryHashFile(normalizedFull);
                            if (hash is null)
                                return null;
                            externalBuildInputHashes[normalizedFull] = hash;
                        }
                        if (Path.GetExtension(normalizedFull).Equals(".cs", StringComparison.OrdinalIgnoreCase))
                        {
                            knownDiskCsFiles.Add(normalizedFull);
                        }
                        else if (RecordedBuildInputs.IsPrecheckOnlyInput(normalizedFull) || recordedInputs.IsSnapshotInput(normalizedFull))
                        {
                            var hash = WorkspaceBuildInputs.TryHashFile(normalizedFull);
                            if (hash is null)
                                return null;
                            trackedNonCsInputHashes[normalizedFull] = hash;
                        }
                    }
                }
            }

            var docIdsByFullPath = new Dictionary<string, List<RoslynDocumentId>>(PathNormalizer.PathComparer);
            var intermediateDocumentHashes = new Dictionary<string, string>(PathNormalizer.PathComparer);
            foreach (var project in solution.Projects)
            {
                var intermediateDirectory = project.CompilationOutputInfo.AssemblyPath is { Length: > 0 } assemblyPath
                    ? Path.GetDirectoryName(Path.GetFullPath(assemblyPath))
                    : null;
                foreach (var document in project.Documents)
                {
                    if (string.IsNullOrEmpty(document.FilePath))
                        continue;
                    var fullPath = Path.GetFullPath(document.FilePath);
                    if (WorkspaceInfo.IntermediateRelativePath(fullPath, intermediateDirectory) is not null)
                    {
                        if (!intermediateDocumentHashes.ContainsKey(fullPath))
                        {
                            var hash = WorkspaceBuildInputs.TryHashFile(fullPath);
                            if (hash is null)
                                return null;
                            intermediateDocumentHashes[fullPath] = hash;
                        }
                        continue;
                    }
                    var relPath = DocumentId.FromSourcePath(document.FilePath, normalizedRoot).RelativePath;
                    if (BuildOutputPaths.IsBuildOutputPath(relPath))
                        continue;
                    if (!docIdsByFullPath.TryGetValue(fullPath, out var docIds))
                        docIdsByFullPath[fullPath] = docIds = [];
                    if (!docIds.Contains(document.Id))
                        docIds.Add(document.Id);
                }
            }

            var trackedSourceFiles = new Dictionary<string, TrackedDocumentState>(PathNormalizer.PathComparer);
            foreach (var (fullPath, docIds) in docIdsByFullPath)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hash = WorkspaceBuildInputs.TryHashFile(fullPath);
                if (hash is null)
                    return null;
                trackedSourceFiles[fullPath] = new TrackedDocumentState(fullPath, [.. docIds], hash);
            }

            var excludedDocumentHashes = new Dictionary<string, string>(PathNormalizer.PathComparer);
            foreach (var relPath in workspaceInfo.ExcludedDocuments.Values.SelectMany(static paths => paths).Distinct(PathNormalizer.PathComparer))
            {
                var fullPath = Path.GetFullPath(Path.Combine(fullGitRoot, relPath));
                var hash = WorkspaceBuildInputs.TryHashFile(fullPath);
                if (hash is null)
                    return null;
                excludedDocumentHashes[fullPath] = hash;
            }

            var metadataReferenceFileStamps = new Dictionary<string, MetadataFileStamp>(PathNormalizer.PathComparer);
            foreach (var pe in solution.Projects.SelectMany(static p => p.MetadataReferences).OfType<PortableExecutableReference>())
            {
                if (string.IsNullOrEmpty(pe.FilePath))
                    continue;
                var fullPath = Path.GetFullPath(pe.FilePath);
                if (metadataReferenceFileStamps.ContainsKey(fullPath))
                    continue;
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                    return null;
                metadataReferenceFileStamps[fullPath] = new MetadataFileStamp(info.Length, info.LastWriteTimeUtc);
            }

            return new WarmWorkspaceEntry(
                loader,
                canonicalSolutionPath,
                gitRoot,
                normalizedRoot,
                skipAnalyzers,
                workspaceInfo.SdkVersion,
                solution,
                buildInputsCopy,
                recordedInputs,
                analyzerLoadFailures.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.Ordinal),
                [.. analyzerLoadWarnings],
                workspaceInfo.MetadataReferenceIdentities.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.Ordinal),
                workspaceInfo.AnalyzerReferenceIdentities.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.Ordinal),
                workspaceInfo.AnalyzerConfigHashes.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.Ordinal),
                workspaceInfo.AdditionalFileHashes.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.Ordinal),
                metadataReferenceFileStamps,
                walkRoots,
                knownDiskCsFiles,
                trackedNonCsInputHashes,
                externalBuildInputHashes,
                excludedDocumentHashes,
                intermediateDocumentHashes,
                trackedSourceFiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal async Task<WarmReuseResult?> TryReuseAsync(WorkspaceBuildInputs capturedBuildInputs, IOutputSink sink, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.Equals(WorkspaceInfo.QuerySdkVersion(sink), SdkVersion, StringComparison.Ordinal))
                return null;
            if (!capturedBuildInputs.Matches(BuildInputs))
                return null;

            foreach (var (fullPath, expectedHash) in ExcludedDocumentHashes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentHash = WorkspaceBuildInputs.TryHashFile(fullPath);
                if (!string.Equals(currentHash, expectedHash, StringComparison.Ordinal))
                    return null;
            }
            foreach (var (fullPath, expectedHash) in IntermediateDocumentHashes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentHash = WorkspaceBuildInputs.TryHashFile(fullPath);
                if (!string.Equals(currentHash, expectedHash, StringComparison.Ordinal))
                    return null;
            }
            foreach (var (fullPath, expectedStamp) in MetadataReferenceFileStamps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new FileInfo(fullPath);
                if (!info.Exists || info.Length != expectedStamp.Length || info.LastWriteTimeUtc != expectedStamp.LastWriteTimeUtc)
                    return null;
            }

            var seenCsFiles = new HashSet<string>(PathNormalizer.PathComparer);
            var seenNonCsFiles = new HashSet<string>(PathNormalizer.PathComparer);
            var seenExternalBuildInputs = new HashSet<string>(PathNormalizer.PathComparer);
            foreach (var root in WalkRoots)
            {
                var isExternalRoot = !PathNormalizer.PathComparer.Equals(root, NormalizedRoot);
                foreach (var (currentDir, isObj) in WorkspaceFreshness.WalkInputDirectories(root, includeObj: isExternalRoot))
                {
                    if (isObj)
                    {
                        foreach (var fullPath in Directory.EnumerateFiles(currentDir, "project.assets.json", WorkspaceBuildInputs.ObjAssetsEnumerationOptions))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!Path.GetFileName(fullPath).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var normalizedFull = Path.GetFullPath(fullPath);
                            if (!ExternalBuildInputHashes.TryGetValue(normalizedFull, out var expectedHash))
                                return null;
                            var currentHash = WorkspaceBuildInputs.TryHashFile(normalizedFull);
                            if (!string.Equals(currentHash, expectedHash, StringComparison.Ordinal))
                                return null;
                            seenExternalBuildInputs.Add(normalizedFull);
                        }
                        continue;
                    }

                    foreach (var fullPath in Directory.EnumerateFiles(currentDir, "*", WorkspaceFreshness.WalkEnumerationOptions))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var normalizedFull = Path.GetFullPath(fullPath);
                        if (isExternalRoot && WorkspaceBuildInputs.IsBuildInputPath(normalizedFull))
                        {
                            if (!ExternalBuildInputHashes.TryGetValue(normalizedFull, out var expectedExtHash))
                                return null;
                            var currentExtHash = WorkspaceBuildInputs.TryHashFile(normalizedFull);
                            if (!string.Equals(currentExtHash, expectedExtHash, StringComparison.Ordinal))
                                return null;
                            seenExternalBuildInputs.Add(normalizedFull);
                        }
                        if (Path.GetExtension(normalizedFull).Equals(".cs", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!KnownDiskCsFiles.Contains(normalizedFull))
                                return null;
                            seenCsFiles.Add(normalizedFull);
                        }
                        else if (RecordedBuildInputs.IsPrecheckOnlyInput(normalizedFull) || RecordedInputs.IsSnapshotInput(normalizedFull))
                        {
                            if (!TrackedNonCsInputHashes.TryGetValue(normalizedFull, out var expectedHash))
                                return null;
                            var currentHash = WorkspaceBuildInputs.TryHashFile(normalizedFull);
                            if (!string.Equals(currentHash, expectedHash, StringComparison.Ordinal))
                                return null;
                            seenNonCsFiles.Add(normalizedFull);
                        }
                    }
                }
            }

            if (seenCsFiles.Count != KnownDiskCsFiles.Count ||
                seenNonCsFiles.Count != TrackedNonCsInputHashes.Count ||
                seenExternalBuildInputs.Count != ExternalBuildInputHashes.Count)
                return null;

            var modified = new List<(string FullPath, TrackedDocumentState Tracked, byte[] RawBytes, string CurrentHash)>();
            foreach (var (fullPath, tracked) in TrackedSourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(fullPath))
                    return null;
                var rawBytes = File.ReadAllBytes(fullPath);
                var currentHash = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
                if (string.Equals(currentHash, tracked.ContentHash, StringComparison.Ordinal))
                    continue;
                if (!Path.GetExtension(fullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!WorkspaceInfo.TryNormalizeSourceBytesForFreshnessCheck(rawBytes, out _))
                    return null;
                modified.Add((fullPath, tracked, rawBytes, currentHash));
            }

            var updatedSolution = Solution;
            var updatedFiles = new List<(string FullPath, string ContentHash)>(modified.Count);
            foreach (var (fullPath, tracked, rawBytes, currentHash) in modified)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var docId in tracked.DocumentIds)
                {
                    var existingDoc = updatedSolution.GetDocument(docId);
                    if (existingDoc is null)
                        return null;
                    var existingText = await existingDoc.GetTextAsync(cancellationToken);
                    using var stream = new MemoryStream(rawBytes, writable: false);
                    var sourceText = SourceText.From(stream, encoding: null, checksumAlgorithm: existingText.ChecksumAlgorithm);
                    updatedSolution = updatedSolution.WithDocumentText(docId, sourceText);
                }
                updatedFiles.Add((fullPath, currentHash));
            }

            return new WarmReuseResult(updatedSolution, updatedFiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool MatchesWorkspaceConfiguration(WorkspaceInfo candidate) =>
        ProjectIdentitiesEqual(MetadataReferenceIdentities, candidate.MetadataReferenceIdentities) &&
        ProjectIdentitiesEqual(AnalyzerReferenceIdentities, candidate.AnalyzerReferenceIdentities) &&
        ProjectFileHashesEqual(AnalyzerConfigHashes, candidate.AnalyzerConfigHashes) &&
        ProjectFileHashesEqual(AdditionalFileHashes, candidate.AdditionalFileHashes);

    internal static bool ProjectIdentitiesEqual(
        IReadOnlyDictionary<string, ImmutableArray<string>> left,
        IReadOnlyDictionary<string, ImmutableArray<string>> right)
    {
        if (left.Count != right.Count)
            return false;
        foreach (var (projectName, leftIds) in left)
        {
            if (!right.TryGetValue(projectName, out var rightIds) ||
                !leftIds.SequenceEqual(rightIds, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    internal static bool ProjectFileHashesEqual(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> left,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> right)
    {
        if (left.Count != right.Count)
            return false;
        foreach (var (projectName, leftMap) in left)
        {
            if (!right.TryGetValue(projectName, out var rightMap) || leftMap.Count != rightMap.Count)
                return false;
            foreach (var (key, value) in leftMap)
            {
                if (!rightMap.TryGetValue(key, out var rightValue) || !string.Equals(value, rightValue, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }
}
