using Lurp.Storage;

namespace Lurp.Mcp;

internal sealed record DiffCacheKey(
    string FromSnapshotId,
    string ToSnapshotId,
    SnapshotBuildStamp FromStamp,
    SnapshotBuildStamp ToStamp,
    long Generation);

internal sealed record CachedSemanticDiff(IReadOnlyList<SemanticChange> Changes, int SkippedComparisons);

internal sealed class SessionDiffCache
{
    private readonly object _lock = new();

    private CachedDiffEntry? _entry;
    private InFlightFill? _inFlight;
    private long _epoch;
    private bool _closed;

    internal CachedSemanticDiff GetOrCompute(
        DiffCacheKey key,
        Func<CachedSemanticDiff> compute,
        CancellationToken cancellationToken = default) =>
        GetOrCompute(key, compute, null, cancellationToken);

    internal CachedSemanticDiff GetOrCompute(
        DiffCacheKey key,
        Func<CachedSemanticDiff> compute,
        Func<bool>? canPublish,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(compute);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            InFlightFill? waitingFor = null;
            InFlightFill? mine = null;
            long epoch = 0;
            long joinedEpoch = 0;
            var joinedStaleFill = false;

            lock (_lock)
            {
                if (!_closed && _entry is { } entry && entry.Key == key)
                    return entry.Result;

                if (_inFlight is { } existing && existing.Key == key)
                {
                    waitingFor = existing;
                    joinedEpoch = existing.Epoch;
                    joinedStaleFill = existing.Epoch != _epoch || _closed;
                }
                else if (_inFlight == null)
                {
                    mine = new InFlightFill(key, _epoch);
                    _inFlight = mine;
                    epoch = _epoch;
                }
                else
                {
                    waitingFor = _inFlight;
                    joinedStaleFill = true;
                }
            }

            if (waitingFor is not null)
            {
                try
                {
                    waitingFor.Completion.Task.Wait(cancellationToken);
                    long currentEpoch;
                    bool closed;
                    lock (_lock)
                    {
                        currentEpoch = _epoch;
                        closed = _closed;
                    }
                    if (joinedStaleFill || joinedEpoch != currentEpoch || closed)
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
                    if (joinedStaleFill)
                        continue;
                    throw ex.InnerException ?? ex;
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = compute();
                ArgumentNullException.ThrowIfNull(result);
                var publish = canPublish?.Invoke() ?? true;
                cancellationToken.ThrowIfCancellationRequested();

                lock (_lock)
                {
                    if (ReferenceEquals(_inFlight, mine))
                        _inFlight = null;

                    if (publish && !_closed && epoch == _epoch)
                        _entry = new CachedDiffEntry(key, result);
                }

                mine!.Completion.TrySetResult(result);
                return result;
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

    private sealed record CachedDiffEntry(DiffCacheKey Key, CachedSemanticDiff Result);

    private sealed class InFlightFill(DiffCacheKey key, long epoch)
    {
        internal DiffCacheKey Key { get; } = key;

        internal long Epoch { get; } = epoch;

        internal TaskCompletionSource<CachedSemanticDiff> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
