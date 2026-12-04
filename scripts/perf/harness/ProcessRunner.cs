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
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutReader = StartReader(process.StandardOutput, stdout, "stdout");
        var stderrReader = StartReader(process.StandardError, stderr, "stderr");
        var peakBytes = SamplePeak(process);
        var timedOut = false;
        var deadlineExpired = false;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!process.WaitForExit((int)Math.Clamp(deadline - Environment.TickCount64, 0, PollIntervalMs)))
        {
            peakBytes = Math.Max(peakBytes, SamplePeak(process));
            if (Environment.TickCount64 < deadline)
                continue;

            timedOut = true;
            deadlineExpired = true;
            break;
        }

        var remainingMs = (int)Math.Clamp(deadline - Environment.TickCount64, 0, int.MaxValue);
        if (!timedOut && !JoinReaders(stdoutReader, stderrReader, Math.Max(remainingMs, PostExitDrainGraceMs)))
            timedOut = true;
        if (timedOut)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }

            // The child wrote its output before the deadline killed it. Wait for the
            // reader threads to drain the pipe now that the write ends are closed. If
            // the deadline found an already exited child, a descendant may still hold
            // the pipes open; the pre-timeout drain window above already ran, so do not
            // wait again for output that cannot arrive.
            if (deadlineExpired)
                JoinReaders(stdoutReader, stderrReader, PostExitDrainGraceMs);
        }

        // A timed-out run reports no exit code even when the child won the race with
        // the kill and exited on its own after the deadline.
        var exitCode = timedOut ? -1 : (process.HasExited ? process.ExitCode : -1);
        stopwatch.Stop();
        return new RunOutcome(stopwatch.ElapsedMilliseconds, peakBytes, exitCode, timedOut, Snapshot(stdout), Snapshot(stderr));
    }

    private static Thread StartReader(StreamReader reader, StringBuilder output, string stream)
    {
        var thread = new Thread(() =>
        {
            var buffer = new char[4096];
            try
            {
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    lock (output)
                        output.Append(buffer, 0, count);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        })
        {
            IsBackground = true,
            Name = $"lurp-process-{stream}-reader"
        };
        thread.Start();
        return thread;
    }

    private static bool JoinReaders(Thread stdoutReader, Thread stderrReader, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        var stdoutDone = JoinReader(stdoutReader, deadline);
        var stderrDone = JoinReader(stderrReader, deadline);
        return stdoutDone && stderrDone;
    }

    private static bool JoinReader(Thread reader, long deadline)
    {
        var remainingMs = deadline - Environment.TickCount64;
        if (remainingMs <= 0)
            return !reader.IsAlive;
        return reader.Join((int)Math.Min(remainingMs, int.MaxValue));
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
