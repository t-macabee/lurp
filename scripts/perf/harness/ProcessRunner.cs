using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Lurp.PerfHarness;

internal sealed record RunOutcome(
    long WallMs,
    long PeakWorkingSetBytes,
    int ExitCode,
    bool TimedOut,
    string Stdout,
    string Stderr);

internal static class ProcessRunner
{
    internal const int PollIntervalMs = 50;

    // An exited child can still hold buffered output in the pipes. Wait at least
    // this long for the readers to drain after the child exits.
    internal const int PostExitDrainGraceMs = 250;

    public static RunOutcome Run(IReadOnlyList<string> argv, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = argv[0],
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        for (var i = 1; i < argv.Count; i++)
            psi.ArgumentList.Add(argv[i]);

        var stopwatch = Stopwatch.StartNew();
        using var process = Start(psi);
        using var cancellation = new CancellationTokenSource();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutTask = ReadOutput(process.StandardOutput, stdout, cancellation.Token);
        var stderrTask = ReadOutput(process.StandardError, stderr, cancellation.Token);
        var peakBytes = SamplePeak(process);
        var timedOut = false;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!process.WaitForExit((int)Math.Clamp(deadline - Environment.TickCount64, 0, PollIntervalMs)))
        {
            peakBytes = Math.Max(peakBytes, SamplePeak(process));
            if (Environment.TickCount64 < deadline)
                continue;

            // The child can exit just after the deadline. Wait a short grace before
            // the run counts as a timeout and the harness kills the process tree.
            if (process.WaitForExit(PostExitDrainGraceMs))
                break;

            timedOut = true;
            break;
        }

        var remainingMs = (int)Math.Clamp(deadline - Environment.TickCount64, 0, int.MaxValue);
        if (!timedOut && !Task.WhenAll(stdoutTask, stderrTask).Wait(Math.Max(remainingMs, PostExitDrainGraceMs)))
            timedOut = true;
        if (timedOut)
        {
            cancellation.Cancel();
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        var exitCode = process.HasExited ? process.ExitCode : -1;
        stopwatch.Stop();
        return new RunOutcome(stopwatch.ElapsedMilliseconds, peakBytes, exitCode, timedOut, Snapshot(stdout), Snapshot(stderr));
    }

    private static async Task ReadOutput(StreamReader reader, StringBuilder output, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                lock (output)
                    output.Append(buffer, 0, count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static string Snapshot(StringBuilder output)
    {
        lock (output)
            return output.ToString();
    }

    private static Process Start(ProcessStartInfo info)
    {
        try
        {
            return Process.Start(info) ?? throw new HarnessError($"could not start '{info.FileName}'.");
        }
        catch (Win32Exception ex)
        {
            throw new HarnessError($"could not start '{info.FileName}': {ex.Message}", ex);
        }
    }

    internal static long SamplePeak(Process process)
    {
        try
        {
            process.Refresh();
            return process.PeakWorkingSet64;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
        catch (PlatformNotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>
    ///     Splits a command line on whitespace, honoring double quotes. Throws
    ///     <see cref="HarnessError" /> for an unterminated quote or an empty command.
    /// </summary>
    internal static string[] SplitCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            hasToken = true;
            current.Append(c);
        }

        if (inQuotes)
            throw new HarnessError("--lurp-cmd has an unterminated double quote.");
        if (hasToken)
            tokens.Add(current.ToString());
        if (tokens.Count == 0)
            throw new HarnessError("--lurp-cmd is empty.");
        return [.. tokens];
    }
}
