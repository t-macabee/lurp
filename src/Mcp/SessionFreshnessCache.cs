using Lurp.Workspace;

namespace Lurp.Mcp;

internal sealed class SessionFreshnessCache
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(1);

    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly Func<SqliteIndexStore, string, FreshnessStamp> _check;

    private CachedFreshness? _entry;
    private InFlightCheck? _inFlight;
    private long _epoch;
    private bool _closed;

    internal SessionFreshnessCache(TimeProvider timeProvider, Func<SqliteIndexStore, string, FreshnessStamp> check)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _check = check ?? throw new ArgumentNullException(nameof(check));
    }

    internal SessionFreshnessCache(TimeProvider? timeProvider = null)
        : this(timeProvider ?? TimeProvider.System,
            static (store, snapshotId) => WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto))
    {
    }

    internal FreshnessStamp Get(SqliteIndexStore store, string snapshotId, long generation, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            InFlightCheck? waitingFor = null;
            InFlightCheck? mine = null;
            long epoch = 0;
            long startedTimestamp = 0;
            var joinedStaleCheck = false;

            lock (_lock)
            {
                if (!_closed && _entry is { } entry
                    && string.Equals(entry.SnapshotId, snapshotId, StringComparison.Ordinal)
                    && entry.Generation == generation
                    && _timeProvider.GetElapsedTime(entry.StartedTimestamp, _timeProvider.GetTimestamp()) < MaxAge)
                {
                    return entry.Stamp;
                }

                if (_inFlight is { } existing
                    && string.Equals(existing.SnapshotId, snapshotId, StringComparison.Ordinal)
                    && existing.Generation == generation)
                {
                    waitingFor = existing;
                    joinedStaleCheck = existing.Epoch != _epoch || _closed;
                }
                else if (_inFlight == null)
                {
                    mine = new InFlightCheck(snapshotId, generation, _epoch);
                    _inFlight = mine;
                    epoch = _epoch;
                    startedTimestamp = _timeProvider.GetTimestamp();
                }
                else
                {
                    waitingFor = _inFlight;
                    joinedStaleCheck = true;
                }
            }

            if (waitingFor is not null)
            {
                try
                {
                    waitingFor.Completion.Task.Wait(cancellationToken);
                    if (joinedStaleCheck)
                        continue;
                    return waitingFor.Completion.Task.Result;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (AggregateException ex) when (!cancellationToken.IsCancellationRequested
                    && ex.InnerException is OperationCanceledException)
                {
                    continue;
                }
                catch (AggregateException ex)
                {
                    if (joinedStaleCheck)
                        continue;
                    throw ex.InnerException ?? ex;
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stamp = _check(store, snapshotId);
                cancellationToken.ThrowIfCancellationRequested();

                lock (_lock)
                {
                    if (ReferenceEquals(_inFlight, mine))
                        _inFlight = null;

                    if (!_closed && epoch == _epoch && stamp.State != "unknown")
                        _entry = new CachedFreshness(stamp, snapshotId, generation, startedTimestamp);
                }

                mine!.Completion.TrySetResult(stamp);
                return stamp;
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_inFlight, mine))
                        _inFlight = null;
                }

                if (ex is OperationCanceledException)
                    mine!.Completion.TrySetCanceled(cancellationToken);
                else
                    mine!.Completion.TrySetException(ex);

                throw;
            }
        }
    }

    internal FreshnessStamp GetUncached(SqliteIndexStore store, string snapshotId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _check(store, snapshotId);
    }

    internal void Invalidate()
    {
        lock (_lock)
        {
            _entry = null;
            _epoch++;
        }
    }

    internal void Shutdown()
    {
        lock (_lock)
        {
            _entry = null;
            _epoch++;
            _closed = true;
        }
    }

    private sealed record CachedFreshness(FreshnessStamp Stamp, string SnapshotId, long Generation, long StartedTimestamp);

    private sealed class InFlightCheck(string snapshotId, long generation, long epoch)
    {
        internal string SnapshotId { get; } = snapshotId;

        internal long Generation { get; } = generation;

        internal long Epoch { get; } = epoch;

        internal TaskCompletionSource<FreshnessStamp> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
