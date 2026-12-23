using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lurp.Eval;
using Lurp.Parity.Shared;

namespace Lurp.Tests;

public sealed class EvalHarnessProcessTests : IntegrationTestBase
{
    [Fact]
    public async Task ProxyFiltersAndLogs()
    {
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        var lurpDll = Path.Combine(root, "src", "bin", "Release", "net10.0", "Lurp.dll");
        Assert.True(File.Exists(lurpDll), $"missing {lurpDll}");

        await IndexFullAsync("ProxyFixture", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace ProxyFixture; public static class Anchor { public static void Go() { } }\n"
        });
        var logPath = Path.Combine(TestDir, "proxy.jsonl");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(evalDll);
        psi.ArgumentList.Add("proxy");
        psi.ArgumentList.Add("--log");
        psi.ArgumentList.Add(logPath);
        psi.ArgumentList.Add("--arm");
        psi.ArgumentList.Add("C");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("dotnet");
        psi.ArgumentList.Add(lurpDll);
        psi.ArgumentList.Add("--mode=serve");
        psi.ArgumentList.Add($"--output-dir={TestDir}");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start proxy");
        var stderr = process.StandardError.ReadToEndAsync();
        var received = new List<string>();
        var sent = new List<string>();
        var client = new McpStdioClient(process, line =>
        {
            lock (received)
                received.Add(line);
        });

        async Task<string> SendAndWaitAsync(string line, int id)
        {
            lock (sent)
                sent.Add(line);
            await client.SendLineAsync(line);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                lock (received)
                {
                    foreach (var response in received)
                    {
                        using var document = JsonDocument.Parse(response);
                        if (document.RootElement.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var responseId) && responseId == id)
                            return response;
                    }
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"no response for id {id}");
        }

        var initLine = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "eval-process-test", version = "1.0" } }
        });
        var initResponse = await SendAndWaitAsync(initLine, 1);
        Assert.Contains("\"result\"", initResponse);
        var initialized = JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } });
        lock (sent)
            sent.Add(initialized);
        await client.SendLineAsync(initialized);
        var listResponse = await SendAndWaitAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/list",
            @params = new { }
        }), 2);
        var contextResponse = await SendAndWaitAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new { name = "lurp_context", arguments = new { } }
        }), 3);

        using (var listDocument = JsonDocument.Parse(listResponse))
        {
            var tools = listDocument.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString()).OrderBy(name => name, StringComparer.Ordinal).ToList();
            Assert.Equal(["lurp_query", "lurp_refresh", "lurp_status"], tools);
        }
        using (var contextDocument = JsonDocument.Parse(contextResponse))
        {
            Assert.True(contextDocument.RootElement.TryGetProperty("error", out var error));
            Assert.Contains("not available in arm C", error.GetRawText());
        }
        Assert.Equal(4, sent.Count);

        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        _ = stderr;
        Assert.True(File.Exists(logPath));
        var logEntries = File.ReadAllLines(logPath)
            .Where(line => line.Length > 0)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(entry => entry.GetProperty("direction").GetString() != "stderr")
            .ToList();
        var expectedBytes = new List<long>();
        lock (sent)
            expectedBytes.AddRange(sent.Select(line => (long)Encoding.UTF8.GetByteCount(line)));
        lock (received)
            expectedBytes.AddRange(received.Select(line => (long)Encoding.UTF8.GetByteCount(line)));
        Assert.Equal(expectedBytes.Count, logEntries.Count);
        var loggedBytes = logEntries.Select(entry => entry.GetProperty("raw_bytes").GetInt64()).OrderBy(value => value).ToList();
        expectedBytes.Sort();
        Assert.Equal(expectedBytes, loggedBytes);
    }

    [Fact]
    public async Task ServeExitsOnStdinEofWithOpenSubscription()
    {
        await IndexFullAsync("ServeSubscriptions", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace ServeSubscriptions; public static class Anchor { public static void Go() { } }\n"
        });
        var lurpDll = typeof(Lurp.Program).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { lurpDll, "--mode=serve", $"--output-dir={TestDir}" })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start lurp serve");
        var stderr = process.StandardError.ReadToEndAsync();
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdout = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Contains("subscriptions/acknowledged", StringComparison.Ordinal))
                    acknowledged.TrySetResult();
                else if (line.Contains("\"id\":\"listen:0\"", StringComparison.Ordinal))
                    reply.TrySetResult(line);
            }
        });
        try
        {
            var clientInfo = new Dictionary<string, object?>
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new { name = "claude-code", version = "2.1.353" },
                ["io.modelcontextprotocol/clientCapabilities"] = new { }
            };
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "discover:0",
                method = "server/discover",
                @params = new { _meta = clientInfo }
            }));
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "listen:0",
                method = "subscriptions/listen",
                @params = new { _meta = clientInfo, notifications = new { toolsListChanged = true } }
            }));
            await process.StandardInput.FlushAsync();
            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            process.StandardInput.Close();
            var replyLine = await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using (var document = JsonDocument.Parse(replyLine))
            {
                Assert.Equal("listen:0", document.RootElement.GetProperty("id").GetString());
                Assert.True(document.RootElement.TryGetProperty("result", out _), replyLine);
                Assert.False(document.RootElement.TryGetProperty("error", out _), replyLine);
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, process.ExitCode);
            var stderrText = await stderr.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("OperationCanceledException", stderrText, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            try { await stdout.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
        }
    }

    [Fact]
    public async Task ServeCompletesPipelinedRequestsBeforeStdinEof()
    {
        await IndexFullAsync("ServePipelined", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace ServePipelined; public static class Anchor { public static void Go() { } }\n"
        });
        var lurpDll = typeof(Lurp.Program).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { lurpDll, "--mode=serve", $"--output-dir={TestDir}" })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start lurp serve");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            foreach (var line in new[]
                     {
                         "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{},\"clientInfo\":{\"name\":\"p\",\"version\":\"1\"}}}",
                         "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\",\"params\":{}}",
                         "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}",
                         "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"lurp_status\",\"arguments\":{}}}"
                     })
                await process.StandardInput.WriteLineAsync(line);
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}; stderr: {stderr}");
            Assert.DoesNotContain("ERROR:", stderr, StringComparison.Ordinal);
            var ids = new HashSet<int>();
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out var id))
                    continue;
                ids.Add(id);
                if (id == 3)
                    Assert.True(root.TryGetProperty("result", out _), line);
            }
            Assert.Equal([1, 2, 3], ids.Order().ToArray());
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
        }
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    public async Task ServeExitsOnStdinEofAfterMalformedLine(string line)
    {
        await IndexFullAsync("ServeMalformed", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace ServeMalformed; public static class Anchor { public static void Go() { } }\n"
        });
        var lurpDll = typeof(Lurp.Program).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { lurpDll, "--mode=serve", $"--output-dir={TestDir}" })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start lurp serve");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteLineAsync(line);
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var stderr = await stderrTask;
            _ = stdoutTask;
            Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}; stderr: {stderr}");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
        }
    }

    [SkippableFact]
    public async Task ProxyKillsHungChildAfterStdinEof()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
        var pidFile = Path.Combine(TestDir, "proxy-eof-child.pid");
        using var proxy = StartProxyWithSleepingChild(pidFile);
        await WaitForFileAsync(pidFile, TimeSpan.FromSeconds(10));
        var sleepPid = ReadPid(pidFile);
        try
        {
            proxy.StandardInput.Close();
            await proxy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await WaitForDeadAsync(sleepPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            KillIfAlive(sleepPid);
            if (!proxy.HasExited)
            {
                try { proxy.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
        }
    }

    [SkippableFact]
    public async Task ProxySigtermKillsChildTree()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash and SIGTERM.");
        var pidFile = Path.Combine(TestDir, "proxy-term-child.pid");
        using var proxy = StartProxyWithSleepingChild(pidFile);
        await WaitForFileAsync(pidFile, TimeSpan.FromSeconds(10));
        var sleepPid = ReadPid(pidFile);
        try
        {
            var kill = TestProcess.Run("kill", ["-TERM", proxy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(10));
            Assert.True(kill.ExitCode == 0, $"kill failed: {kill.Stdout}\n{kill.Stderr}");
            await proxy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(143, proxy.ExitCode);
            await WaitForDeadAsync(sleepPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            KillIfAlive(sleepPid);
            if (!proxy.HasExited)
            {
                try { proxy.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
        }
    }

    [SkippableFact]
    public async Task AgentRunnerReapsDescendantsOnNormalExit()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
        var script = Path.Combine(TestDir, "spawn-sleep.sh");
        File.WriteAllText(script, "sleep 300 &\necho $! > \"$1\"\nexit 0\n");
        var pidFile = Path.Combine(TestDir, "agent-child.pid");
        var root = TestRepoRoot.Find();
        var outDirectory = Path.Combine(TestDir, "agent-out");
        Directory.CreateDirectory(outDirectory);
        var sleepPid = 0;
        try
        {
            await EvalAgentRunner.RunAsync(new EvalRunRequest
            {
                TasksPath = Path.Combine(root, "tests", "Fixtures", "Eval", "task.json"),
                TaskId = "T-SCORE",
                Arm = EvalArm.A,
                Agent = "claude",
                Model = "fake",
                Repeat = 1,
                OutPath = outDirectory
            }, new EvalAgentLaunch
            {
                FileName = "/bin/bash",
                Arguments = [script, pidFile],
                WorkingDirectory = TestDir
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(File.Exists(pidFile), "fake agent did not write the child pid");
            sleepPid = ReadPid(pidFile);
            await WaitForDeadAsync(sleepPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (sleepPid == 0 && File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var recordedPid))
                sleepPid = recordedPid;
            KillIfAlive(sleepPid);
        }
    }

    [SkippableTheory]
    [InlineData("TERM")]
    [InlineData("INT")]
    public async Task AgentRunnerSignalReapsDescendants(string signal)
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh and POSIX signals.");
        var bin = Path.Combine(TestDir, "bin");
        Directory.CreateDirectory(bin);
        var pidFile = Path.Combine(TestDir, "agent-signal-child.pid");
        var shim = Path.Combine(bin, "claude");
        File.WriteAllText(shim, "#!/bin/sh\nsleep 300 &\necho $! > \"$EVAL_CHILD_PID_FILE\"\nwait\n");
        Assert.Equal(0, TestProcess.Run("chmod", ["755", shim], TimeSpan.FromSeconds(10)).ExitCode);
        var input = Path.Combine(TestDir, "input");
        Directory.CreateDirectory(input);
        var index = Path.Combine(TestDir, "index");
        Directory.CreateDirectory(index);
        var outDirectory = Path.Combine(TestDir, "agent-signal-out");
        Directory.CreateDirectory(outDirectory);
        var root = TestRepoRoot.Find();
        var evalDll = typeof(EvalAgentRunner).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[]
                 {
                     evalDll, "run", "--tasks", Path.Combine(root, "tests", "Fixtures", "Eval", "task.json"),
                     "--task", "T-SCORE", "--arm", "A", "--agent", "claude", "--model", "fake", "--repeat", "1",
                     "--lurp", typeof(Lurp.Program).Assembly.Location, "--input", input, "--index", index, "--out", outDirectory
                 })
            psi.ArgumentList.Add(arg);
        psi.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["EVAL_CHILD_PID_FILE"] = pidFile;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start eval run");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var sleepPid = 0;
        try
        {
            await WaitForFileAsync(pidFile, TimeSpan.FromSeconds(15));
            sleepPid = ReadPid(pidFile);
            var kill = TestProcess.Run("kill", [$"-{signal}", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(10));
            Assert.True(kill.ExitCode == 0, $"kill failed: {kill.Stdout}\n{kill.Stderr}");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForDeadAsync(sleepPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (sleepPid == 0 && File.Exists(pidFile) &&
                int.TryParse(File.ReadAllText(pidFile).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var recordedPid))
                sleepPid = recordedPid;
            KillIfAlive(sleepPid);
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
        }
    }

    private Process StartProxyWithSleepingChild(string pidFile)
    {
        var script = Path.Combine(TestDir, "proxy-sleep.sh");
        File.WriteAllText(script, "sleep 300 &\necho $! > \"$1\"\nwait\n");
        var evalDll = typeof(EvalScorer).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[]
                 {
                     evalDll, "proxy", "--log", Path.Combine(TestDir, "proxy-sleep.jsonl"), "--arm", "C",
                     "--", "/bin/bash", script, pidFile
                 })
            psi.ArgumentList.Add(arg);
        return Process.Start(psi) ?? throw new InvalidOperationException("failed to start proxy");
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"file was not written: {path}");
    }

    private static int ReadPid(string path)
    {
        var text = File.ReadAllText(path).Trim();
        return int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task WaitForDeadAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsAlive(pid))
                return;
            await Task.Delay(50);
        }
        Assert.False(IsAlive(pid), $"process {pid} is still alive");
    }

    private static bool IsAlive(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void KillIfAlive(int pid)
    {
        if (!IsAlive(pid))
            return;
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
        }
    }
}
