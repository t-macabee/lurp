using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Parity.Shared;

namespace Lurp.Eval;

internal sealed partial class EvalProbeResult
{
    [System.Text.Json.Serialization.JsonPropertyName("arm")] public string Arm { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("anchor_id")] public string AnchorId { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("request")] public string Request { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("compact_bytes")] public int CompactBytes { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("tokens")] public long Tokens { get; set; } = -1;
    [System.Text.Json.Serialization.JsonPropertyName("coverage_fields_present")] public bool CoverageFieldsPresent { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("coverage_fields")] public List<string> CoverageFields { get; set; } = [];
    [System.Text.Json.Serialization.JsonPropertyName("small_request")] public string SmallRequest { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("small_is_error")] public bool SmallIsError { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("small_error_message")] public string SmallErrorMessage { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("actual_bytes")] public int ActualBytes { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("allowed_bytes")] public int AllowedBytes { get; set; }
}

internal sealed partial class EvalProbeOutput
{
    [System.Text.Json.Serialization.JsonPropertyName("arms")] public List<EvalProbeResult> Arms { get; set; } = [];
}

internal static partial class EvalProber
{
    [GeneratedRegex(@"is (\d+) UTF-8 bytes, over the (\d+)-byte ceiling")]
    private static partial Regex MaxBytesPattern();

    [GeneratedRegex(@"content_budget[^\d]*(\d+)[^\d]*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ContentBudgetPattern();

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        string? tasks = null, lurp = null, index = null, output = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tasks" when i + 1 < args.Length: tasks = args[++i]; break;
                case "--lurp" when i + 1 < args.Length: lurp = args[++i]; break;
                case "--index" when i + 1 < args.Length: index = args[++i]; break;
                case "--out" when i + 1 < args.Length: output = args[++i]; break;
            }
        }
        if (tasks is null || lurp is null || index is null || output is null)
            throw new EvalException("usage: eval probe --tasks <file> --lurp <dll> --index <dir> --out <dir>");
        var outputDirectory = Path.GetFullPath(output);
        Directory.CreateDirectory(outputDirectory);
        var taskFile = EvalTaskFile.Load(tasks);
        var probe = taskFile.Probes.FirstOrDefault(p => p.Kind == "large_group_table");
        var anchor = probe?.AnchorIds.FirstOrDefault()
                     ?? taskFile.Tasks.FirstOrDefault(t => t.Kind == "large_group_table")?.AnchorIds.FirstOrDefault();
        if (string.IsNullOrEmpty(anchor))
            throw new EvalException("probe anchor not found in task file");
        var result = new EvalProbeOutput();
        foreach (var arm in new[] { EvalArm.A, EvalArm.B, EvalArm.C })
        {
            var (name, defaultArgs) = DefaultRequest(arm, anchor);
            var defaultResponse = await CallAsync(lurp, index, name, defaultArgs);
            var compactText = ExtractText(defaultResponse) ?? "";
            var payload = ExtractPayload(defaultResponse);
            var parsedPayload = payload;
            var coverage = CoverageFields(arm, parsedPayload);
            var probeResult = new EvalProbeResult
            {
                Arm = EvalArms.Name(arm),
                AnchorId = anchor,
                Request = name + " " + JsonSerializer.Serialize(defaultArgs, EvalJson.Compact),
                CompactBytes = (int)EvalJson.Utf8Bytes(compactText),
                Tokens = CountTokens(compactText),
                CoverageFieldsPresent = coverage.Count > 0 && ExpectedCoverage(arm).All(coverage.Contains),
                CoverageFields = coverage
            };
            var (smallName, smallArgs) = SmallBudgetRequest(arm, anchor);
            var smallResponse = await CallAsync(lurp, index, smallName, smallArgs);
            probeResult.SmallRequest = smallName + " " + JsonSerializer.Serialize(smallArgs, EvalJson.Compact);
            string? errorMessage = null;
            if (smallResponse.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                errorMessage = message.GetString();
            else if (smallResponse.TryGetProperty("result", out var smallResult) && smallResult.ValueKind == JsonValueKind.Object &&
                     smallResult.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
                errorMessage = ExtractText(smallResponse);
            if (errorMessage is not null)
            {
                probeResult.SmallIsError = true;
                probeResult.SmallErrorMessage = errorMessage;
                var match = MaxBytesPattern().Match(probeResult.SmallErrorMessage);
                if (match.Success)
                {
                    probeResult.ActualBytes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    probeResult.AllowedBytes = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                }
                else
                {
                    var budgetMatch = ContentBudgetPattern().Match(probeResult.SmallErrorMessage);
                    if (budgetMatch.Success)
                    {
                        probeResult.ActualBytes = int.Parse(budgetMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                        probeResult.AllowedBytes = int.Parse(budgetMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                    }
                }
            }
            result.Arms.Add(probeResult);
            EvalSecrets.WriteAllText(Path.Combine(outputDirectory, $"{EvalArms.Name(arm)}-default.json"),
                defaultResponse.GetRawText());
            EvalSecrets.WriteAllText(Path.Combine(outputDirectory, $"{EvalArms.Name(arm)}-small.json"),
                smallResponse.GetRawText());
        }
        EvalSecrets.WriteAllText(Path.Combine(outputDirectory, "probe.json"),
            JsonSerializer.Serialize(result, EvalJson.Indented));
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, EvalJson.Compact));
        return 0;
    }

    private static (string Name, Dictionary<string, object?> Args) DefaultRequest(EvalArm arm, string anchor) => arm switch
    {
        EvalArm.A => ("lurp_context", new Dictionary<string, object?> { ["symbol"] = anchor }),
        EvalArm.B => ("lurp_impact", new Dictionary<string, object?> { ["symbol"] = anchor, ["direction"] = "upstream", ["max_depth"] = 1 }),
        EvalArm.C => ("lurp_query", new Dictionary<string, object?> { ["symbol"] = anchor, ["direction"] = "incoming", ["group_by"] = new[] { "project" } }),
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };

    private static (string Name, Dictionary<string, object?> Args) SmallBudgetRequest(EvalArm arm, string anchor) => arm switch
    {
        EvalArm.A => ("lurp_context", new Dictionary<string, object?> { ["symbol"] = anchor, ["content_budget"] = 1, ["max_bytes"] = 1 }),
        EvalArm.B => ("lurp_impact", new Dictionary<string, object?> { ["symbol"] = anchor, ["direction"] = "upstream", ["max_depth"] = 1, ["max_bytes"] = 1 }),
        EvalArm.C => ("lurp_query", new Dictionary<string, object?> { ["symbol"] = anchor, ["direction"] = "incoming", ["group_by"] = new[] { "project" }, ["max_bytes"] = 1 }),
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };

    private static async Task<JsonElement> CallAsync(string lurp, string index, string tool, Dictionary<string, object?> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(lurp);
        psi.ArgumentList.Add("--mode=serve");
        psi.ArgumentList.Add($"--output-dir={index}");
        using var process = Process.Start(psi) ?? throw new EvalException("failed to start lurp serve");
        var stderr = process.StandardError.ReadToEndAsync();
        _ = stderr;
        var client = new McpStdioClient(process);
        await client.InitializeAsync("eval-probe");
        var response = await client.SendAsync("tools/call", new { name = tool, arguments }, TimeSpan.FromMinutes(2));
        try
        {
            process.StandardInput.Close();
        }
        catch (InvalidOperationException)
        {
        }
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        return response;
    }

    private static string? ExtractText(JsonElement response)
    {
        if (!response.TryGetProperty("result", out var result))
            return null;
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
                if (block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    return text.GetString();
        }
        return null;
    }

    private static JsonElement? ExtractPayload(JsonElement response)
    {
        var text = ExtractText(response);
        if (text is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> CoverageFields(EvalArm arm, JsonElement? payload)
    {
        var fields = new List<string>();
        if (payload is null || payload.Value.ValueKind != JsonValueKind.Object)
            return fields;
        foreach (var property in payload.Value.EnumerateObject())
            fields.Add(property.Name);
        if (arm == EvalArm.A && payload.Value.TryGetProperty("capsule", out var capsule) && capsule.ValueKind == JsonValueKind.Object)
            foreach (var property in capsule.EnumerateObject())
                fields.Add("capsule." + property.Name);
        return fields;
    }

    private static string[] ExpectedCoverage(EvalArm arm) => arm switch
    {
        EvalArm.A => ["capsule.anchor", "capsule.budget", "capsule.completeness"],
        EvalArm.B => ["groups", "page"],
        EvalArm.C => ["groups", "counts"],
        _ => []
    };

    private static long CountTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        const string script = "import sys\ntry:\n import tiktoken\nexcept Exception:\n sys.exit(3)\nenc=tiktoken.get_encoding('o200k_base')\nprint(len(enc.encode(sys.stdin.read())))";
        var candidates = new[]
        {
            new[] { "python3", "-c", script },
            new[] { "uv", "run", "--no-project", "--with", "tiktoken==0.12.0", "python", "-c", script }
        };
        foreach (var candidate in candidates)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = candidate[0],
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                foreach (var argument in candidate.Skip(1))
                    psi.ArgumentList.Add(argument);
                using var process = Process.Start(psi);
                if (process is null)
                    continue;
                process.StandardInput.Write(text);
                process.StandardInput.Close();
                var outputTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    continue;
                }
                var output = outputTask.GetAwaiter().GetResult();
                _ = errorTask.GetAwaiter().GetResult();
                if (process.ExitCode == 0 && long.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
                    return count;
            }
            catch (Exception)
            {
            }
        }
        return -1;
    }
}
