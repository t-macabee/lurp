using Lurp.PerfHarness;

namespace Lurp.Tests;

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
        Assert.True(outcome.WallMs < 3000);
        Assert.Equal("before", outcome.Stdout);
    }

    [Fact]
    public void ChildExitingAtDeadline_IsNotReportedAsTimeout()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // The child writes 128 KiB and exits near the deadline. A drain wait of zero
        // milliseconds must not mark this run as timed out with a truncated stream.
        var failures = new List<string>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            for (var timeoutMs = 50; timeoutMs <= 65; timeoutMs++)
            {
                var outcome = ProcessRunner.Run(
                    ["sh", "-c", "sleep 0.05; head -c 131072 /dev/zero | tr '\\0' 'A'"],
                    timeoutMs);
                if (outcome.ExitCode != 0)
                    continue;
                if (outcome.TimedOut || outcome.Stdout.Length != 131072)
                    failures.Add($"attempt={attempt} timeoutMs={timeoutMs} timedOut={outcome.TimedOut} stdout={outcome.Stdout.Length}");
            }
        }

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
