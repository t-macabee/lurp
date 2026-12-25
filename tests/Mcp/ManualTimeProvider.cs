namespace Lurp.Tests.Mcp;

internal sealed class ManualTimeProvider : TimeProvider
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly object _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private long _nowTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_lock)
            return _nowTicks;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
            return Epoch + TimeSpan.FromTicks(_nowTicks);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
            timer.SetDueLocked(dueTime, period);
        }
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);
        List<(TimerCallback Callback, object? State)> due = [];
        lock (_lock)
        {
            _nowTicks += delta.Ticks;
            foreach (var timer in _timers)
            {
                if (!timer.Disposed && timer.DueTicks != long.MaxValue && timer.DueTicks <= _nowTicks)
                {
                    timer.AdvanceLocked(_nowTicks);
                    due.Add((timer.Callback, timer.State));
                }
            }
        }
        foreach (var (callback, state) in due)
            callback(state);
    }

    public void FireArmedTimersEarly()
    {
        List<(TimerCallback Callback, object? State)> due = [];
        lock (_lock)
        {
            foreach (var timer in _timers)
            {
                if (!timer.Disposed && timer.DueTicks != long.MaxValue && timer.PeriodTicks == long.MaxValue)
                {
                    timer.DueTicks = long.MaxValue;
                    due.Add((timer.Callback, timer.State));
                }
            }
        }
        foreach (var (callback, state) in due)
            callback(state);
    }

    private void ChangeTimer(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        lock (_lock)
            timer.SetDueLocked(dueTime, period);
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _provider;
        internal readonly TimerCallback Callback;
        internal readonly object? State;
        internal long DueTicks = long.MaxValue;
        internal long PeriodTicks = long.MaxValue;
        internal bool Disposed;

        internal ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state)
        {
            _provider = provider;
            Callback = callback;
            State = state;
        }

        internal void SetDueLocked(TimeSpan dueTime, TimeSpan period)
        {
            var now = _provider._nowTicks;
            DueTicks = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : now + Math.Max(0, dueTime.Ticks);
            PeriodTicks = period == Timeout.InfiniteTimeSpan ? long.MaxValue : Math.Max(1, period.Ticks);
        }

        internal void AdvanceLocked(long nowTicks)
        {
            DueTicks = PeriodTicks == long.MaxValue ? long.MaxValue : nowTicks + PeriodTicks;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _provider.ChangeTimer(this, dueTime, period);
            return true;
        }

        public void Dispose()
        {
            lock (_provider._lock)
                Disposed = true;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
