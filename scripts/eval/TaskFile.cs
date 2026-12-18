using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lurp.Eval;

internal sealed class EvalTaskFile
{
    [JsonPropertyName("pin")] public string Pin { get; set; } = "";
    [JsonPropertyName("tasks")] public List<EvalTask> Tasks { get; set; } = [];
    [JsonPropertyName("probes")] public List<EvalProbe> Probes { get; set; } = [];

    internal static EvalTaskFile Load(string path)
    {
        if (!File.Exists(path))
            throw new EvalException($"task file not found: {path}");
        try
        {
            var file = JsonSerializer.Deserialize<EvalTaskFile>(File.ReadAllText(path), EvalJson.SnakeCase())
                       ?? throw new EvalException($"task file is empty: {path}");
            return file;
        }
        catch (JsonException ex)
        {
            throw new EvalException($"invalid task file {path}: {ex.Message}");
        }
    }

    internal EvalTask Task(string id) =>
        Tasks.FirstOrDefault(task => task.Id == id)
        ?? throw new EvalException($"task not found: {id}");
}

internal sealed class EvalTask
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("anchor_ids")] public List<string> AnchorIds { get; set; } = [];
    [JsonPropertyName("anchor_sql")] public string AnchorSql { get; set; } = "";
    [JsonPropertyName("anchor_sql_result")] public JsonElement AnchorSqlResult { get; set; }
    [JsonPropertyName("truth")] public List<string> Truth { get; set; } = [];
    [JsonPropertyName("evidence")] public List<EvalEvidence> Evidence { get; set; } = [];
    [JsonPropertyName("unknown")] public List<string> Unknown { get; set; } = [];
    [JsonPropertyName("absent")] public List<string> Absent { get; set; } = [];
    [JsonPropertyName("setup")] public EvalSetup Setup { get; set; } = new();
    [JsonPropertyName("named_tests")] public List<string> NamedTests { get; set; } = [];
    [JsonPropertyName("reference_fix")] public EvalSetup? ReferenceFix { get; set; }
    [JsonPropertyName("solution")] public string Solution { get; set; } = "";
    [JsonPropertyName("test_project")] public string TestProject { get; set; } = "";
    [JsonPropertyName("hub")] public bool Hub { get; set; }
}

internal sealed class EvalProbe
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("anchor_ids")] public List<string> AnchorIds { get; set; } = [];
    [JsonPropertyName("evidence")] public List<EvalEvidence> Evidence { get; set; } = [];
}

internal sealed class EvalEvidence
{
    [JsonPropertyName("symbol_id")] public string? SymbolId { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
}

internal sealed class EvalSetup
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "none";
    [JsonPropertyName("edits")] public List<EvalEdit> Edits { get; set; } = [];
}

internal sealed class EvalEdit
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("find")] public string? Find { get; set; }
    [JsonPropertyName("replace")] public string? Replace { get; set; }
    [JsonPropertyName("append")] public string? Append { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
}
