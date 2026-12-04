using Lurp.PerfHarness;

namespace Lurp.Tests;

[CollectionDefinition("ProcessRunner timeout tests", DisableParallelization = true)]
public sealed class ProcessRunnerTimeoutTestGroup
{
}

[Collection("ProcessRunner timeout tests")]
public sealed class ProcessRunnerTimeoutTests
{
    [Fact]
    public void CompletedProcess_ReturnsBothStreams()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var outcome = ProcessRunner.Run(["sh", "-c", "printf out; printf err >&2; exit 7"], 3000);
        Assert.False(outcome.TimedOut);
        Assert.Equal(7, outcome.ExitCode);
        Assert.Equal("out", outcome.Stdout);
        Assert.Equal("err", outcome.Stderr);
    }

    [Fact]
    public void RunningProcess_StopsAtTimeoutAndReturnsOutput()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var outcome = ProcessRunner.Run(["sh", "-c", "printf before; exec sleep 30"], 500);
        Assert.True(outcome.TimedOut);
        Assert.Equal(-1, outcome.ExitCode);
        Assert.True(outcome.WallMs < 3000);
        Assert.Equal("before", outcome.Stdout);
    }

    [Fact]
    public void RunningProcess_KeepsOutputWhenThreadPoolIsStarved()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // The readers used to run as async work queued to the ThreadPool. With the
        // pool constrained to one worker, that read could not run before the deadline,
        // so the timeout path returned an empty stdout even though the child wrote it.
        ThreadPool.GetMinThreads(out var oldMinWorkers, out var oldMinIo);
        ThreadPool.GetMaxThreads(out var oldMaxWorkers, out var oldMaxIo);
        using var release = new ManualResetEventSlim(false);
        using var finished = new ManualResetEventSlim(false);
        var blockerQueued = false;
        try
        {
            Assert.True(ThreadPool.SetMinThreads(1, oldMinIo), "could not lower the minimum ThreadPool worker count");
            Assert.True(ThreadPool.SetMaxThreads(1, oldMaxIo), "could not constrain the ThreadPool to one worker");
            blockerQueued = ThreadPool.QueueUserWorkItem(_ =>
            {
                release.Wait();
                finished.Set();
            });
            Assert.True(blockerQueued, "could not queue the ThreadPool blocker");

            // The child must write after the first read has started, otherwise the
            // StreamReader can complete that read synchronously on the calling thread
            // and the regression stays hidden.
            var outcome = ProcessRunner.Run(["sh", "-c", "sleep 0.2; printf before; exec sleep 30"], 1000);
            Assert.True(outcome.TimedOut);
            Assert.Equal("before", outcome.Stdout);
        }
        finally
        {
            // Restore the limits before waiting for the blocker: when this test itself
            // runs on a pool worker, only the restored limit lets the blocker start.
            release.Set();
            ThreadPool.SetMaxThreads(oldMaxWorkers, oldMaxIo);
            ThreadPool.SetMinThreads(oldMinWorkers, oldMinIo);
            if (blockerQueued)
                Assert.True(finished.Wait(TimeSpan.FromSeconds(10)), "the ThreadPool blocker did not finish");
        }
    }

    [Fact]
    public void ChildOutlivingDeadline_DoesNotReportExitCode()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // The child exits well after the deadline. The run must report the timeout at
        // the deadline instead of extending the wait and reporting the child's exit.
        var outcome = ProcessRunner.Run(["sh", "-c", "sleep 0.2"], 100);
        Assert.True(outcome.TimedOut);
        Assert.Equal(-1, outcome.ExitCode);
        Assert.True(outcome.WallMs < 1000, $"the run took {outcome.WallMs} ms for a 100 ms timeout");
    }

    [Fact]
    public void ChildExitingNearDeadline_IsReportedConsistently()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // The child writes 128 KiB and exits near the deadline, so a run can either
        // finish or time out. A completed run must carry the whole stream, and a timed
        // out run must never report the child's exit code.
        var argv = new[] { "sh", "-c", "sleep 0.05; head -c 131072 /dev/zero | tr '\\0' 'A'" };

        // Calibrate against this host. A fixed 50-65 ms window can miss the child
        // entirely on a loaded machine, which would let the sweep pass without a
        // single completed run.
        var baseline = ProcessRunner.Run(argv, 5000);
        Assert.False(baseline.TimedOut, "the baseline run timed out");
        Assert.Equal(0, baseline.ExitCode);
        Assert.Equal(131072, baseline.Stdout.Length);

        var baselineMs = (int)Math.Max(1, baseline.WallMs);
        var spread = Math.Max(20, baselineMs / 4);
        var firstTimeoutMs = Math.Max(1, baselineMs - spread);
        var lastTimeoutMs = baselineMs + spread;
        var step = Math.Max(1, (lastTimeoutMs - firstTimeoutMs) / 20);
        var failures = new List<string>();
        var completed = 0;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            for (var timeoutMs = firstTimeoutMs; timeoutMs <= lastTimeoutMs; timeoutMs += step)
            {
                var outcome = ProcessRunner.Run(argv, Math.Max(1, timeoutMs));
                if (outcome.TimedOut)
                {
                    if (outcome.ExitCode != -1)
                        failures.Add($"attempt={attempt} timeoutMs={timeoutMs} timedOut with exit code {outcome.ExitCode}");
                    continue;
                }

                completed++;
                if (outcome.ExitCode != 0 || outcome.Stdout.Length != 131072)
                    failures.Add($"attempt={attempt} timeoutMs={timeoutMs} exitCode={outcome.ExitCode} stdout={outcome.Stdout.Length}");
            }
        }

        if (completed == 0)
            failures.Add($"every run timed out in a sweep around the {baselineMs} ms baseline");
        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    [Fact]
    public async Task DescendantHoldingPipes_StopsAtTimeoutAndReturnsOutput()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var run = Task.Run(() => ProcessRunner.Run(["sh", "-c", "printf before; printf error >&2; sleep 30 & exit 0"], 500));
        var completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(run, completed);
        var outcome = await run;
        Assert.True(outcome.TimedOut);
        Assert.Equal("before", outcome.Stdout);
        Assert.Equal("error", outcome.Stderr);
    }
}
