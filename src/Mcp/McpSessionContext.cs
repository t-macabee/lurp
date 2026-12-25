using System.Collections.Concurrent;
using Lurp.Handlers;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Mcp;

internal sealed class McpSessionContext : IAsyncDisposable
{
    private const int MaxPooledReadStores = 2;
    private const int SqliteCannotOpen = 14;

    private readonly object _snapshotLock = new();
    private string? _activeSnapshotId;
    private SnapshotTransition? _pendingTransition;
    private readonly SessionFreshnessCache _freshnessCache;
    private readonly SessionDiffCache _diffCache = new();
    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _collidingDocIds = new(StringComparer.Ordinal);

    private readonly object _poolLock = new();
    private readonly SemaphoreSlim _readSlots = new(MaxPooledReadStores, MaxPooledReadStores);
    private readonly CancellationTokenSource _admissionClosed = new();
    private readonly Stack<PooledReadStore> _idleReadStores = new();
    private long _readStoreGeneration;
    private DatabaseStamp? _generationStamp;
    private int _activeReadStores;
    private int _waitingReadStores;
    private bool _disposed;
    private TaskCompletionSource<object?>? _drained;

    public string? ActiveSnapshotId
    {
        get { lock (_snapshotLock) return _activeSnapshotId; }
    }

    internal bool IsActiveSnapshot(string snapshotId) =>
        string.Equals(snapshotId, ActiveSnapshotId, StringComparison.Ordinal);

    public bool AllowUnindexed { get; }
    public string DbPath { get; }
    public string? SolutionPath { get; }

    private McpSessionContext(string? activeSnapshotId, string dbPath, string? solutionPath, bool allowUnindexed, TimeProvider? timeProvider = null)
    {
        _activeSnapshotId = activeSnapshotId;
        DbPath = dbPath;
        SolutionPath = solutionPath;
        AllowUnindexed = allowUnindexed;
        _freshnessCache = new SessionFreshnessCache(timeProvider);
    }

    public static McpSessionContext Create(string[] args, IOutputSink? output = null, TimeProvider? timeProvider = null)
    {
        output ??= StderrOutputSink.Instance;
        var enableWriteTools = args.Contains("--enable-write-tools");
        var outputDir = HandlerBootstrap.ResolveOutputDir(args, output, Environment.GetEnvironmentVariable);
        var dbPath = enableWriteTools ? HandlerBootstrap.IndexDbPath(outputDir) : HandlerBootstrap.ResolveDbPath(outputDir);
        var solutionPath = HandlerBootstrap.GetArgValue(args, "--solution=") ?? Environment.GetEnvironmentVariable("LURP_SOLUTION_PATH");
        if (!string.IsNullOrEmpty(solutionPath))
        {
            try { solutionPath = Path.GetFullPath(solutionPath); } catch { }
        }
        else
        {
            solutionPath = null;
        }

        if (enableWriteTools && !File.Exists(dbPath))
        {
            output.WriteErrorLine($"mcp: unindexed workspace (no database at {dbPath}); call lurp_index to build the initial snapshot");
            return new McpSessionContext(null, dbPath, solutionPath, allowUnindexed: true, timeProvider);
        }

        string? snapshotId;
        string? stalePin;
        FreshnessStamp stamp;
        IReadOnlySet<string>? colliding = null;
        using (var store = new SqliteIndexStore(dbPath))
        {
            store.OpenReadOnly();
            HandlerBootstrap.RequireCurrentSchemaVersion(store);
            try
            {
                var latest = store.GetLatestSnapshotId();
                if (latest == null)
                {
                    if (!enableWriteTools)
                        throw new CliExitException("ERROR: No snapshots found in the database.", 1);

                    store.Close();
                    output.WriteErrorLine($"mcp: unindexed workspace (no complete snapshot in {dbPath}); call lurp_index to build the initial snapshot");
                    return new McpSessionContext(null, dbPath, solutionPath, allowUnindexed: true, timeProvider);
                }

                snapshotId = latest;
                stalePin = store.GetStalePinnedSnapshotId();
                stamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto);
                colliding = store.GetCollidingDocCommentIds(snapshotId);
            }
            finally
            {
                store.Close();
            }
        }

        var shortId = snapshotId.Length > 12 ? snapshotId[..12] : snapshotId;
        var startupNotice = $"mcp: active snapshot {shortId} at {stamp.CheckedAtUtc:O} freshness:{stamp.State}";
        if (stalePin != null)
            startupNotice += Environment.NewLine + HandlerBootstrap.StalePinWarning(stalePin, snapshotId);
        output.WriteErrorLine(startupNotice);

        var session = new McpSessionContext(snapshotId, dbPath, solutionPath, allowUnindexed: enableWriteTools, timeProvider);
        if (colliding != null)
            session._collidingDocIds[snapshotId] = colliding;
        return session;
    }

    /// <summary>
    ///     Rents one of the session's two pooled read-only stores, creating it
    ///     lazily on first use. Disposing the returned store returns it to the
    ///     pool instead of closing it; the session disposes failed, interrupted,
    ///     schema-invalid or superseded stores for real. A call holds its store
    ///     exclusively until its last awaited operation completes and must not
    ///     rent again while holding one.
    /// </summary>
    public SqliteIndexStore OpenReadStore() => OpenReadStore(CancellationToken.None);

    public SqliteIndexStore OpenReadStore(CancellationToken cancellationToken)
    {
        AcquireReadSlot(cancellationToken);
        try
        {
            return RentReadStoreCore();
        }
        catch
        {
            ReleaseReadSlot();
            throw;
        }
    }

    internal async Task<SqliteIndexStore> OpenReadStoreAsync(CancellationToken cancellationToken)
    {
        await AcquireReadSlotAsync(cancellationToken);
        try
        {
            return RentReadStoreCore();
        }
        catch
        {
            ReleaseReadSlot();
            throw;
        }
    }

    internal static void DiscardReadStore(SqliteIndexStore store)
    {
        if (store is PooledReadStore pooled)
            pooled.MarkBroken();
    }

    private void AcquireReadSlot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_poolLock)
        {
            ThrowIfDisposedLocked();
            _waitingReadStores++;
        }

        var acquired = false;
        var countedActive = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _admissionClosed.Token);
            _readSlots.Wait(linked.Token);
            acquired = true;
        }
        finally
        {
            lock (_poolLock)
            {
                _waitingReadStores--;
                if (acquired && !_disposed)
                {
                    _activeReadStores++;
                    countedActive = true;
                }
                SignalDrainedLocked();
            }
        }

        var disposedAfterAcquire = acquired && IsDisposed();
        if (disposedAfterAcquire && countedActive)
            ReleaseReadSlot();
        ObjectDisposedException.ThrowIf(disposedAfterAcquire, nameof(McpSessionContext));
    }

    private async Task AcquireReadSlotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_poolLock)
        {
            ThrowIfDisposedLocked();
            _waitingReadStores++;
        }

        var acquired = false;
        var countedActive = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _admissionClosed.Token);
            await _readSlots.WaitAsync(linked.Token);
            acquired = true;
        }
        finally
        {
            lock (_poolLock)
            {
                _waitingReadStores--;
                if (acquired && !_disposed)
                {
                    _activeReadStores++;
                    countedActive = true;
                }
                SignalDrainedLocked();
            }
        }

        var disposedAfterAcquire = acquired && IsDisposed();
        if (disposedAfterAcquire && countedActive)
            ReleaseReadSlot();
        ObjectDisposedException.ThrowIf(disposedAfterAcquire, nameof(McpSessionContext));
    }

    private void ReleaseReadSlot()
    {
        _readSlots.Release();
        lock (_poolLock)
        {
            _activeReadStores--;
            SignalDrainedLocked();
        }
    }

    private PooledReadStore RentReadStoreCore()
    {
        DisposeRealStores(RetireGenerationIfStampChanged(ReadDatabaseStamp()));

        while (true)
        {
            PooledReadStore candidate;
            long generation;
            bool reused;
            lock (_poolLock)
            {
                ThrowIfDisposedLocked();
                generation = _readStoreGeneration;
                if (_idleReadStores.Count > 0)
                {
                    candidate = _idleReadStores.Pop();
                    reused = true;
                }
                else
                {
                    candidate = new PooledReadStore(this, DbPath);
                    reused = false;
                }
            }

            if (reused)
            {
                if (!candidate.TryRentFromIdle(generation))
                    continue;
            }
            else
            {
                candidate.Attach(generation);
                try
                {
                    candidate.OpenReadOnly();
                }
                catch
                {
                    candidate.DisposeReal();
                    throw;
                }
            }

            try
            {
                HandlerBootstrap.RequireCurrentSchemaVersion(candidate);
                var activeId = ActiveSnapshotId;
                if (activeId != null && !_collidingDocIds.ContainsKey(activeId))
                    _collidingDocIds[activeId] = candidate.GetCollidingDocCommentIds(activeId);
                return candidate;
            }
            catch (CliExitException)
            {
                InvalidateGenerationAfterSchemaFailure(candidate);
                throw;
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                candidate.DisposeReal();
                if (!reused)
                    throw;
            }
        }
    }

    private List<PooledReadStore> RetireGenerationIfStampChanged(DatabaseStamp? stamp)
    {
        List<PooledReadStore> retired;
        lock (_poolLock)
        {
            ThrowIfDisposedLocked();
            if (Equals(_generationStamp, stamp))
                return [];

            var hadStamp = _generationStamp is not null;
            _readStoreGeneration++;
            _generationStamp = stamp;
            retired = new List<PooledReadStore>(_idleReadStores);
            _idleReadStores.Clear();
            if (!hadStamp)
                return retired;
        }

        _freshnessCache.Invalidate();
        _diffCache.Invalidate();
        _collidingDocIds.Clear();
        return retired;
    }

    private void InvalidateGenerationAfterSchemaFailure(PooledReadStore candidate)
    {
        List<PooledReadStore> retired;
        lock (_poolLock)
        {
            _readStoreGeneration++;
            _generationStamp = null;
            retired = [.. _idleReadStores];
            _idleReadStores.Clear();
        }

        _freshnessCache.Invalidate();
        _diffCache.Invalidate();
        _collidingDocIds.Clear();
        candidate.DisposeReal();
        DisposeRealStores(retired);
    }

    private DatabaseStamp? ReadDatabaseStamp()
    {
        try
        {
            var resolvedPath = Path.GetFullPath(DbPath);
            var info = new FileInfo(resolvedPath);
            if (!info.Exists)
                return null;

            return new DatabaseStamp(resolvedPath, info.CreationTimeUtc, info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private void ReturnPooledReadStore(PooledReadStore store)
    {
        var disposeReal = false;
        lock (_poolLock)
        {
            if (!_disposed && !store.Broken && store.Generation == _readStoreGeneration && store.IsReadOnlyOpen
                && _idleReadStores.Count < MaxPooledReadStores)
            {
                _idleReadStores.Push(store);
            }
            else
            {
                disposeReal = true;
            }
        }

        if (disposeReal)
            store.DisposeReal();

        ReleaseReadSlot();
    }

    private static void DisposeRealStores(List<PooledReadStore> stores)
    {
        foreach (var store in stores)
            store.DisposeReal();
    }

    private bool IsDisposed()
    {
        lock (_poolLock)
            return _disposed;
    }

    private void ThrowIfDisposedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(McpSessionContext));
    }

    private void SignalDrainedLocked()
    {
        if (_disposed && _activeReadStores == 0 && _waitingReadStores == 0)
            _drained?.TrySetResult(null);
    }

    private McpProtocolException MapError(Exception ex)
    {
        if (ex is SqliteException { SqliteErrorCode: SqliteCannotOpen } && !File.Exists(DbPath))
            return new McpProtocolException(SchemaVersionMessages.MissingDuringSession(DbPath), McpErrorCode.InternalError);

        return IndexDatabaseErrors.IsUnreadable(ex)
            ? new McpProtocolException(IndexDatabaseErrors.Describe(ex, DbPath), McpErrorCode.InternalError)
            : McpErrorMapper.Map(ex);
    }

    public TResult RunTool<TResult>(Func<TResult> body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return body();
        }
        catch (Exception ex) when (ex is not (McpProtocolException or OperationCanceledException))
        {
            throw MapError(ex);
        }
    }

    public async Task<TResult> RunToolAsync<TResult>(Func<Task<TResult>> body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await body();
        }
        catch (Exception ex) when (ex is not (McpProtocolException or OperationCanceledException))
        {
            throw MapError(ex);
        }
    }

    public TResult RunReadTool<TResult>(string? requestedSnapshotId, Func<SqliteIndexStore, string, TResult> body,
        CancellationToken cancellationToken) =>
        RunTool(() =>
        {
            var useDefault = IsDefaultSnapshot(requestedSnapshotId);
            if (IsUnindexedWithoutDatabase())
                throw new McpProtocolException(
                    useDefault ? NoSnapshotMessage() : $"snapshot '{requestedSnapshotId}' not found.",
                    McpErrorCode.InvalidParams);

            var store = OpenReadStore(cancellationToken);
            try
            {
                var snapshotId = ResolveReadSnapshot(store, requestedSnapshotId, useDefault);
                return body(store, snapshotId);
            }
            catch (SqliteException)
            {
                DiscardReadStore(store);
                RequireCurrentSchemaVersionAndInvalidateFreshness(store);
                throw;
            }
            catch (OperationCanceledException)
            {
                DiscardReadStore(store);
                throw;
            }
            finally
            {
                store.Dispose();
            }
        }, cancellationToken);

    public CallToolResult RunReadTool(
        string? requestedSnapshotId,
        int budget,
        Func<SqliteIndexStore, string, int, CallToolResult> body,
        CancellationToken cancellationToken) =>
        RunReadTool<CallToolResult>(requestedSnapshotId, (store, snapshotId) =>
        {
            var defaultSnapshotId = IsDefaultSnapshot(requestedSnapshotId) ? snapshotId : null;
            var contentBudget = ContentBudgetFor(budget, defaultSnapshotId);
            var result = body(store, snapshotId, contentBudget);
            return FinalizeReadResult(result, defaultSnapshotId, budget);
        }, cancellationToken);

    public async Task<TResult> RunReadToolAsync<TResult>(string? requestedSnapshotId, Func<SqliteIndexStore, string, Task<TResult>> body,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var useDefault = IsDefaultSnapshot(requestedSnapshotId);
            if (IsUnindexedWithoutDatabase())
                throw new McpProtocolException(
                    useDefault ? NoSnapshotMessage() : $"snapshot '{requestedSnapshotId}' not found.",
                    McpErrorCode.InvalidParams);

            var store = await OpenReadStoreAsync(cancellationToken);
            try
            {
                var snapshotId = ResolveReadSnapshot(store, requestedSnapshotId, useDefault);
                return await body(store, snapshotId);
            }
            catch (SqliteException)
            {
                DiscardReadStore(store);
                RequireCurrentSchemaVersionAndInvalidateFreshness(store);
                throw;
            }
            catch (OperationCanceledException)
            {
                DiscardReadStore(store);
                throw;
            }
            finally
            {
                store.Dispose();
            }
        }
        catch (Exception ex) when (ex is not (McpProtocolException or OperationCanceledException))
        {
            throw MapError(ex);
        }
    }

    internal static bool IsLatestAlias(string? snapshotId) =>
        string.Equals(snapshotId, "latest", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDefaultSnapshot(string? snapshotId) =>
        string.IsNullOrEmpty(snapshotId) || IsLatestAlias(snapshotId);

    internal bool IsUnindexedWithoutDatabase() =>
        AllowUnindexed && ActiveSnapshotId is null && !File.Exists(DbPath);

    internal string NoSnapshotMessage() => AllowUnindexed
        ? "No snapshots exist yet in this workspace. Call lurp_index first to build the initial snapshot."
        : "No complete snapshots exist in the database. Run 'lurp --mode=index' to build one.";

    internal static void RequireReadableSnapshot(SqliteIndexStore store, string snapshotId)
    {
        if (store.IsSnapshotReadable(snapshotId, out var status))
            return;
        if (status == null)
            throw new McpProtocolException($"snapshot '{snapshotId}' not found.", McpErrorCode.InvalidParams);
        throw new McpProtocolException($"snapshot '{snapshotId}' has status '{status}'; only complete snapshots can be read.", McpErrorCode.InvalidParams);
    }

    internal string ResolveDefaultSnapshot(SqliteIndexStore store)
    {
        var latest = store.GetLatestSnapshotId()
            ?? throw new McpProtocolException(NoSnapshotMessage(), McpErrorCode.InvalidParams);
        ObserveDefaultSnapshot(latest, store);
        return latest;
    }

    internal void ObserveDefaultSnapshot(string resolvedSnapshotId, SqliteIndexStore? store = null)
    {
        var changed = false;
        lock (_snapshotLock)
        {
            if (!string.Equals(_activeSnapshotId, resolvedSnapshotId, StringComparison.Ordinal))
            {
                var previous = _activeSnapshotId;
                _activeSnapshotId = resolvedSnapshotId;
                if (_pendingTransition is { } existing)
                {
                    _pendingTransition = string.Equals(existing.from, resolvedSnapshotId, StringComparison.Ordinal)
                        ? null
                        : new SnapshotTransition(existing.from, resolvedSnapshotId);
                }
                else
                {
                    _pendingTransition = new SnapshotTransition(previous, resolvedSnapshotId);
                }
                changed = true;
            }
        }

        if (changed)
            InvalidateFreshnessCache();
        if (store != null && !_collidingDocIds.ContainsKey(resolvedSnapshotId))
            _collidingDocIds[resolvedSnapshotId] = store.GetCollidingDocCommentIds(resolvedSnapshotId);
    }

    internal IReadOnlySet<string> GetCollidingDocIds(SqliteIndexStore store, string snapshotId)
    {
        if (_collidingDocIds.TryGetValue(snapshotId, out var cached))
            return cached;
        var computed = store.GetCollidingDocCommentIds(snapshotId);
        return _collidingDocIds.GetOrAdd(snapshotId, computed);
    }

    internal SnapshotTransition? PeekPendingTransition(string servedSnapshotId)
    {
        lock (_snapshotLock)
        {
            return _pendingTransition is { } pending && string.Equals(pending.to, servedSnapshotId, StringComparison.Ordinal)
                ? pending
                : null;
        }
    }

    internal bool TryConsumeTransition(SnapshotTransition expected)
    {
        lock (_snapshotLock)
        {
            if (_pendingTransition != expected)
                return false;
            _pendingTransition = null;
            return true;
        }
    }

    internal int ContentBudgetFor(int budget, string? defaultSnapshotId)
    {
        if (defaultSnapshotId is null)
            return budget;
        var overhead = McpToolResult.TransitionOverheadBytes(PeekPendingTransition(defaultSnapshotId));
        return overhead > 0 ? Math.Max(1, budget - overhead) : budget;
    }

    internal CallToolResult FinalizeReadResult(CallToolResult result, string? defaultSnapshotId, int? maxBytes)
    {
        if (defaultSnapshotId is not null && PeekPendingTransition(defaultSnapshotId) is { } peeked)
        {
            var withNotice = McpToolResult.WithSnapshotTransition(result, peeked);
            if (McpToolResult.ExceedsBudget(withNotice, maxBytes))
            {
                if (PeekPendingTransition(defaultSnapshotId) == peeked)
                    return McpToolResult.EnsureWithinBudget(withNotice, maxBytes);
                return McpToolResult.EnsureWithinBudget(result, maxBytes);
            }
            if (TryConsumeTransition(peeked))
                return withNotice;
        }

        return McpToolResult.EnsureWithinBudget(result, maxBytes);
    }

    private string ResolveReadSnapshot(SqliteIndexStore store, string? requestedSnapshotId, bool useDefault)
    {
        if (useDefault)
            return ResolveDefaultSnapshot(store);

        RequireReadableSnapshot(store, requestedSnapshotId!);
        return requestedSnapshotId!;
    }

    private long? CurrentRentalGeneration(SqliteIndexStore store)
    {
        lock (_poolLock)
            return store is PooledReadStore rental && rental.Generation == _readStoreGeneration && !_disposed
                ? rental.Generation
                : null;
    }

    public FreshnessStamp GetFreshness(SqliteIndexStore store, string snapshotId, CancellationToken cancellationToken = default) =>
        CurrentRentalGeneration(store) is long generation
            ? _freshnessCache.Get(store, snapshotId, generation, cancellationToken)
            : GetFreshnessBypassingCache(store, snapshotId, cancellationToken);

    public FreshnessStamp GetFreshnessBypassingCache(SqliteIndexStore store, string snapshotId, CancellationToken cancellationToken = default)
    {
        return _freshnessCache.GetUncached(store, snapshotId, cancellationToken);
    }

    public void InvalidateFreshnessCache() => _freshnessCache.Invalidate();

    internal void InvalidateDiffCache() => _diffCache.Invalidate();

    internal CachedSemanticDiff GetCompleteDiff(SqliteIndexStore store, string fromSnapshotId, string toSnapshotId, CancellationToken cancellationToken)
    {
        CachedSemanticDiff Compute()
        {
            var (changes, skippedComparisons) =
                new SemanticDiffer(store, store, store).ComputeDiff(fromSnapshotId, toSnapshotId, cancellationToken: cancellationToken);
            return new CachedSemanticDiff(changes.ToArray(), skippedComparisons);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fromStamp = ReadBuildStampOrThrow(store, fromSnapshotId);
            var toStamp = ReadBuildStampOrThrow(store, toSnapshotId);

            bool PairUnchanged() => store.GetSnapshotBuildStamp(fromSnapshotId) == fromStamp
                && store.GetSnapshotBuildStamp(toSnapshotId) == toStamp;

            var result = CurrentRentalGeneration(store) is long generation
                ? _diffCache.GetOrCompute(new DiffCacheKey(fromSnapshotId, toSnapshotId, fromStamp, toStamp, generation),
                    Compute, () => CurrentRentalGeneration(store) == generation && PairUnchanged(), cancellationToken)
                : Compute();

            cancellationToken.ThrowIfCancellationRequested();
            if (PairUnchanged())
                return result;
        }
    }

    private static SnapshotBuildStamp ReadBuildStampOrThrow(SqliteIndexStore store, string snapshotId) =>
        store.GetSnapshotBuildStamp(snapshotId)
        ?? throw new McpProtocolException($"snapshot '{snapshotId}' not found.", McpErrorCode.InvalidParams);

    internal void RequireCurrentSchemaVersionAndInvalidateFreshness(SqliteIndexStore store)
    {
        try
        {
            HandlerBootstrap.RequireCurrentSchemaVersion(store);
        }
        catch (CliExitException)
        {
            InvalidateFreshnessCache();
            _diffCache.Invalidate();
            throw;
        }
    }

    public static TCursor? DecodeCursor<TCursor>(string? rawCursor, Func<string, TCursor?> decoder) where TCursor : class
    {
        if (string.IsNullOrEmpty(rawCursor))
            return null;

        return decoder(rawCursor)
            ?? throw new McpProtocolException("cursor is not a valid continuation token.", McpErrorCode.InvalidParams);
    }

    public async ValueTask DisposeAsync()
    {
        List<PooledReadStore> idle;
        TaskCompletionSource<object?>? drained;
        bool isFirst;
        lock (_poolLock)
        {
            isFirst = !_disposed;
            if (isFirst)
            {
                _disposed = true;
                idle = [.. _idleReadStores];
                _idleReadStores.Clear();
                if (_activeReadStores > 0 || _waitingReadStores > 0)
                    _drained = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                idle = [];
            }

            drained = _drained;
        }

        if (!isFirst)
        {
            if (drained != null)
                await drained.Task;
            return;
        }

        _freshnessCache.Shutdown();
        _diffCache.Shutdown();
        _admissionClosed.Cancel();
        lock (_poolLock)
            SignalDrainedLocked();

        DisposeRealStores(idle);

        if (drained != null)
            await drained.Task;

        _readSlots.Dispose();
        _admissionClosed.Dispose();
    }

    private readonly record struct DatabaseStamp(string ResolvedPath, DateTime CreationTimeUtc, DateTime LastWriteTimeUtc, long Length);

    private sealed class PooledReadStore : SqliteIndexStore
    {
        private const int Created = 0;
        private const int Rented = 1;
        private const int Idle = 2;
        private const int Disposed = 3;

        private readonly McpSessionContext _session;
        private int _state = Created;
        private volatile bool _broken;

        internal PooledReadStore(McpSessionContext session, string dbPath)
            : base(dbPath)
        {
            _session = session;
        }

        internal long Generation { get; private set; }

        internal bool Broken => _broken;

        internal void MarkBroken() => _broken = true;

        internal void Attach(long generation)
        {
            Generation = generation;
            _broken = false;
            Interlocked.Exchange(ref _state, Rented);
        }

        internal bool TryRentFromIdle(long generation)
        {
            if (Interlocked.CompareExchange(ref _state, Rented, Idle) != Idle)
                return false;

            Generation = generation;
            _broken = false;
            return true;
        }

        internal void DisposeReal()
        {
            if (Interlocked.Exchange(ref _state, Disposed) == Disposed)
                return;

            base.Dispose(true);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA2215:Dispose methods should call base class Dispose",
            Justification = "A pooled store returns to the session pool instead of closing; the session calls the real dispose when it discards the store.")]
        protected override void Dispose(bool disposing)
        {
            if (!disposing)
                return;

            if (Interlocked.CompareExchange(ref _state, Idle, Rented) != Rented)
                return;

            _session.ReturnPooledReadStore(this);
        }
    }
}
