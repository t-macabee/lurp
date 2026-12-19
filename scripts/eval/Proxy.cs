using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurp.Eval;

internal static class EvalProxy
{
    internal static async Task<int> RunAsync(string[] args)
    {
        string? logPath = null;
        EvalArm? arm = null;
        var commandStart = -1;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--log" && i + 1 < args.Length)
                logPath = args[++i];
            else if (args[i] == "--arm" && i + 1 < args.Length)
                arm = EvalArms.Parse(args[++i]);
            else if (args[i] == "--")
            {
                commandStart = i + 1;
                break;
            }
        }
        if (logPath is null || arm is null || commandStart < 0 || commandStart >= args.Length)
            throw new EvalException("usage: eval proxy --log <file> --arm <A|B|C> -- <command...>");

        var command = args[commandStart];
        var commandArgs = args[(commandStart + 1)..];
        var selectedArm = arm.Value;
        var allowed = EvalArms.ToolNames(selectedArm).ToHashSet(StringComparer.Ordinal);

        var directory = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        await using var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        var logLock = new object();
        var consoleOut = new SemaphoreSlim(1, 1);
        var stopwatch = Stopwatch.StartNew();

        double Timestamp() => stopwatch.Elapsed.TotalMilliseconds;

        async Task WriteConsoleOutAsync(string line)
        {
            await consoleOut.WaitAsync();
            try
            {
                await Console.Out.WriteLineAsync(line);
                await Console.Out.FlushAsync();
            }
            finally
            {
                consoleOut.Release();
            }
        }

        void WriteLog(string direction, string rawLine, double timestamp, bool hasResult = false, int? contentTextBytes = null, int? structuredBytes = null, string? text = null)
        {
            var entry = new Dictionary<string, object?>
            {
                ["direction"] = direction,
                ["timestamp_ms"] = Math.Round(timestamp, 3),
                ["raw_bytes"] = EvalJson.Utf8Bytes(rawLine)
            };
            if (hasResult)
            {
                entry["content_text_bytes"] = contentTextBytes ?? 0;
                entry["structured_content_bytes"] = structuredBytes ?? 0;
            }
            if (text is not null)
            {
                entry["text"] = text;
                entry.Remove("raw_bytes");
                entry["raw_bytes"] = EvalJson.Utf8Bytes(text);
            }
            else
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawLine);
                    entry["message"] = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    entry["message"] = rawLine;
                }
            }
            var line = EvalSecrets.Redact(JsonSerializer.Serialize(entry, EvalJson.Compact));
            lock (logLock)
                log.WriteLine(line);
        }

        var psi = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in commandArgs)
            psi.ArgumentList.Add(arg);
        using var child = Process.Start(psi) ?? throw new EvalException($"failed to start {command}");
        var signal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrations = new List<PosixSignalRegistration>();
        if (!OperatingSystem.IsWindows())
        {
            void OnSignal(PosixSignalContext context)
            {
                context.Cancel = true;
                signal.TrySetResult(SignalNumber(context.Signal));
            }
            registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal));
            registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal));
        }

        var pending = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var childStdout = Task.Run(async () =>
        {
            while (await child.StandardOutput.ReadLineAsync() is { } line)
            {
                var timestamp = Timestamp();
                var outgoing = line;
                var hasResult = false;
                var contentTextBytes = -1;
                var structuredBytes = -1;
                var method = (string?)null;
                try
                {
                    var node = JsonNode.Parse(line);
                    if (node is JsonObject obj)
                    {
                        if (obj["id"] is JsonValue idValue)
                            pending.TryRemove(idValue.ToJsonString(), out method);
                        if (method == "tools/list" && obj["result"] is JsonObject result && result["tools"] is JsonArray tools)
                        {
                            var filtered = new JsonArray();
                            foreach (var tool in tools)
                            {
                                var name = tool?["name"]?.GetValue<string>();
                                if (name is not null && allowed.Contains(name))
                                    filtered.Add(tool!.DeepClone());
                            }
                            result["tools"] = filtered;
                            outgoing = obj.ToJsonString(EvalJson.Compact);
                        }
                        if (method == "tools/call" && obj["result"] is JsonObject callResult)
                        {
                            hasResult = true;
                            contentTextBytes = 0;
                            if (callResult["content"] is JsonArray content)
                            {
                                foreach (var item in content)
                                {
                                    var text = item?["text"]?.GetValue<string>();
                                    if (text is not null)
                                        contentTextBytes += (int)EvalJson.Utf8Bytes(text);
                                }
                            }
                            structuredBytes = callResult["structuredContent"] is { } structured
                                ? (int)EvalJson.Utf8Bytes(structured.ToJsonString(EvalJson.Compact))
                                : 0;
                        }
                    }
                }
                catch (JsonException)
                {
                }

                if (hasResult)
                    WriteLog("server", outgoing, timestamp, true, contentTextBytes, structuredBytes);
                else
                    WriteLog("server", outgoing, timestamp);
                await WriteConsoleOutAsync(outgoing);
            }
        });

        var childStderr = Task.Run(async () =>
        {
            while (await child.StandardError.ReadLineAsync() is { } line)
                WriteLog("stderr", line, Timestamp(), text: line);
        });

        var stdinTask = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is { } line)
            {
                var timestamp = Timestamp();
                WriteLog("client", line, timestamp);
                JsonNode? requestId = null;
                string? method = null;
                string? toolName = null;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var idElement) &&
                        idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        requestId = JsonNode.Parse(idElement.GetRawText());
                    if (root.TryGetProperty("method", out var methodElement))
                        method = methodElement.GetString();
                    if (method == "tools/call" &&
                        root.TryGetProperty("params", out var parameters) &&
                        parameters.TryGetProperty("name", out var nameElement))
                        toolName = nameElement.GetString();
                }
                catch (JsonException)
                {
                }

                if (method == "tools/call" && toolName is not null && !allowed.Contains(toolName))
                {
                    var response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = requestId?.DeepClone(),
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32601,
                            ["message"] = $"Tool '{toolName}' is not available in arm {EvalArms.Name(selectedArm)}."
                        }
                    }.ToJsonString(EvalJson.Compact);
                    WriteLog("server", response, Timestamp());
                    await WriteConsoleOutAsync(response);
                    continue;
                }

                if (requestId is not null && method is not null)
                    pending[requestId.ToJsonString()] = method;
                try
                {
                    await child.StandardInput.WriteLineAsync(line);
                    await child.StandardInput.FlushAsync();
                }
                catch (IOException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
            try
            {
                child.StandardInput.Close();
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });

        try
        {
            await Task.WhenAny(stdinTask, signal.Task);
            if (signal.Task.IsCompleted)
            {
                var signalNumber = await signal.Task;
                KillChild(child);
                await WaitForChildOutputAsync(child, childStdout, childStderr);
                return 128 + signalNumber;
            }
            await stdinTask;
            var exitTask = child.WaitForExitAsync();
            var finished = await Task.WhenAny(exitTask, signal.Task, Task.Delay(ChildExitGrace));
            if (finished != exitTask)
            {
                var signalNumber = signal.Task.IsCompleted ? await signal.Task : 0;
                KillChild(child);
                try { await exitTask.WaitAsync(ChildExitGrace); } catch (TimeoutException) { }
                await WaitForChildOutputAsync(child, childStdout, childStderr);
                return signalNumber != 0 ? 128 + signalNumber : SafeExitCode(child);
            }
            await childStdout;
            await childStderr;
            return SafeExitCode(child);
        }
        finally
        {
            foreach (var registration in registrations)
                registration.Dispose();
            KillChild(child);
        }
    }

    private static readonly TimeSpan ChildExitGrace = TimeSpan.FromSeconds(3);

    private static int SignalNumber(PosixSignal signal) => signal switch
    {
        PosixSignal.SIGTERM => 15,
        PosixSignal.SIGINT => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(signal))
    };

    private static int SafeExitCode(Process child)
    {
        try
        {
            return child.HasExited ? child.ExitCode : 1;
        }
        catch (InvalidOperationException)
        {
            return 1;
        }
    }

    private static void KillChild(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static async Task WaitForChildOutputAsync(Process child, Task stdout, Task stderr)
    {
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
    }
}
