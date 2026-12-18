using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lurp.Eval;

internal sealed class EvalRunMetadata
{
    [JsonPropertyName("task_id")] public string TaskId { get; set; } = "";
    [JsonPropertyName("arm")] public string Arm { get; set; } = "";
    [JsonPropertyName("agent")] public string Agent { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("repeat")] public int Repeat { get; set; }
    [JsonPropertyName("run_dir")] public string RunDirectory { get; set; } = "";
    [JsonPropertyName("started_utc")] public string StartedUtc { get; set; } = "";
    [JsonPropertyName("finished_utc")] public string FinishedUtc { get; set; } = "";
    [JsonPropertyName("exit_code")] public int ExitCode { get; set; }
    [JsonPropertyName("stop_reason")] public string StopReason { get; set; } = "";
    [JsonPropertyName("turns")] public int Turns { get; set; }
    [JsonPropertyName("input_tokens")] public long InputTokens { get; set; }
    [JsonPropertyName("cache_creation_input_tokens")] public long CacheCreationInputTokens { get; set; }
    [JsonPropertyName("cache_read_input_tokens")] public long CacheReadInputTokens { get; set; }
    [JsonPropertyName("output_tokens")] public long OutputTokens { get; set; }
    [JsonPropertyName("tool_calls")] public int ToolCalls { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    internal static EvalRunMetadata Read(string runDirectory)
    {
        var path = Path.Combine(runDirectory, "run.json");
        if (!File.Exists(path))
            throw new EvalException($"run metadata not found: {path}");
        return JsonSerializer.Deserialize<EvalRunMetadata>(File.ReadAllText(path), EvalJson.SnakeCase())
               ?? throw new EvalException($"invalid run metadata: {path}");
    }

    internal void Write(string runDirectory) =>
        EvalSecrets.WriteAllText(Path.Combine(runDirectory, "run.json"),
            JsonSerializer.Serialize(this, EvalJson.Indented));
}
