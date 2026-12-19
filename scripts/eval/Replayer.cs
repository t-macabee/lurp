using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Lurp.Parity.Shared;

namespace Lurp.Eval;

internal static class EvalReplayer
{
    internal static async Task<int> RunCommandAsync(string[] args)
    {
        string? run = null, lurp = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--run" when i + 1 < args.Length: run = args[++i]; break;
                case "--lurp" when i + 1 < args.Length: lurp = args[++i]; break;
            }
        }
        if (run is null || lurp is null)
            throw new EvalException("usage: eval replay --run <dir> --lurp <trace dll>");
        var runDirectory = Path.GetFullPath(run);
        var proxyPath = Path.Combine(runDirectory, "proxy.jsonl");
        if (!File.Exists(proxyPath))
            throw new EvalException($"proxy log not found: {proxyPath}");
        var indexDirectory = Path.Combine(runDirectory, "index");
        var calls = ReadToolCalls(proxyPath);
        var traceFile = Path.Combine(runDirectory, "trace-counts.tmp");
        var timeFile = Path.Combine(runDirectory, "time.tmp");
        var totalStatements = 0;
        var totalRows = 0L;
        var peakRss = 0L;
        var errors = 0;
        foreach (var call in calls)
        {
            if (File.Exists(traceFile))
                File.Delete(traceFile);
            if (File.Exists(timeFile))
                File.Delete(timeFile);
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/time",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("__MAXRSS__%M");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(timeFile);
            psi.ArgumentList.Add("dotnet");
            psi.ArgumentList.Add(lurp);
            psi.ArgumentList.Add("--mode=serve");
            psi.ArgumentList.Add($"--output-dir={indexDirectory}");
            psi.Environment["LURP_TRACE_COUNT_FILE"] = traceFile;
            using var process = Process.Start(psi) ?? throw new EvalException("failed to start replay server");
            var stderrTask = process.StandardError.ReadToEndAsync();
            var client = new McpStdioClient(process);
            await client.InitializeAsync("eval-replay");
            var response = await client.SendAsync("tools/call", new { name = call.Name, arguments = call.Arguments }, TimeSpan.FromMinutes(2));
            if (response.TryGetProperty("error", out _) ||
                (response.TryGetProperty("result", out var callResult) && callResult.ValueKind == JsonValueKind.Object &&
                 callResult.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True))
                errors++;
            try { process.StandardInput.Close(); } catch (InvalidOperationException) { } catch (IOException) { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
            if (File.Exists(traceFile))
            {
                var (statements, rows) = ReadTraceCounts(traceFile);
                totalStatements += statements;
                totalRows += rows;
            }
            if (File.Exists(timeFile))
            {
                foreach (var line in File.ReadLines(timeFile))
                {
                    if (line.StartsWith("__MAXRSS__", StringComparison.Ordinal) &&
                        long.TryParse(line["__MAXRSS__".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rss))
                        peakRss = Math.Max(peakRss, rss);
                }
            }
        }
        var result = new
        {
            calls = calls.Count,
            statements = totalStatements,
            rows = totalRows,
            errors,
            peak_rss_kb = peakRss
        };
        EvalSecrets.WriteAllText(Path.Combine(runDirectory, "replay.json"),
            JsonSerializer.Serialize(result, EvalJson.Indented));
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, EvalJson.Compact));
        return 0;
    }

    private static (int Statements, long Rows) ReadTraceCounts(string path)
    {
        var text = File.ReadAllText(path).Trim();
        if (text.Length == 0)
            return (0, 0);
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var statements = 0;
                var rows = 0L;
                foreach (var item in root.EnumerateArray())
                {
                    statements++;
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("rows", out var rowElement) && rowElement.TryGetInt64(out var rowCount))
                        rows += rowCount;
                }
                return (statements, rows);
            }
            var statementCount = root.TryGetProperty("statements", out var s) && s.TryGetInt32(out var sc) ? sc : 0;
            var rowTotal = root.TryGetProperty("rows", out var r) && r.TryGetInt64(out var rc) ? rc : 0;
            return (statementCount, rowTotal);
        }
        catch (JsonException)
        {
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return (lines.Length, 0);
        }
    }

    private static List<(string Name, JsonElement Arguments)> ReadToolCalls(string proxyPath)
    {
        var calls = new List<(string Name, JsonElement Arguments)>();
        foreach (var line in File.ReadLines(proxyPath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("direction", out var direction) || direction.GetString() != "client")
                    continue;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                    continue;
                if (!message.TryGetProperty("method", out var method) || method.GetString() != "tools/call")
                    continue;
                if (!message.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
                    continue;
                var name = parameters.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                if (name is null)
                    continue;
                var arguments = parameters.TryGetProperty("arguments", out var args)
                    ? args.Clone()
                    : JsonDocument.Parse("{}").RootElement.Clone();
                calls.Add((name, arguments));
            }
            catch (JsonException)
            {
            }
        }
        return calls;
    }
}
