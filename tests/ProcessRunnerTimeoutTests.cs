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
