using System.Text;
using System.Text.Json;

namespace Lurp.Eval;

internal sealed record EvalTokenUsage(long Input, long CacheCreation, long CacheRead, long Output)
{
    internal long InputTotal => Input + CacheCreation + CacheRead;

    internal static EvalTokenUsage Add(EvalTokenUsage left, EvalTokenUsage right) =>
        new(left.Input + right.Input, left.CacheCreation + right.CacheCreation,
            left.CacheRead + right.CacheRead, left.Output + right.Output);
}

internal sealed class EvalEventSummary
{
    public int Turns { get; set; }
    public EvalTokenUsage Usage { get; set; } = new(0, 0, 0, 0);
    public List<string> ToolCalls { get; } = [];
    public List<string> FilesRead { get; } = [];
    public string? FinalMessage { get; set; }

    internal long TotalOutput => Usage.Output;
}

internal sealed class EvalPiToolEvent
{
    public List<string> Added { get; } = [];
    public List<string> Removed { get; } = [];
    public string? Called { get; set; }
    public bool AssistantStart { get; set; }
}

internal sealed class EvalEventAccumulator
{
    private readonly bool _claude;
    private readonly EvalEventSummary _summary = new();
    private readonly Dictionary<string, EvalTokenUsage> _claudeUsageById = new(StringComparer.Ordinal);
    private EvalTokenUsage _claudeUnnamedUsage = new(0, 0, 0, 0);
    private int _claudeUnnamedTurns;
    private EvalTokenUsage? _resultUsage;
    private int? _resultTurns;

    internal EvalEventAccumulator(string agent) => _claude = agent == "claude";

    internal EvalEventSummary Summary
    {
        get
        {
            if (!_claude)
                return _summary;
            _summary.Turns = _resultTurns ?? (_claudeUnnamedTurns + _claudeUsageById.Count);
            if (_resultUsage is not null)
            {
                _summary.Usage = _resultUsage;
            }
            else
            {
                var usage = _claudeUnnamedUsage;
                foreach (var entry in _claudeUsageById.Values)
                    usage = EvalTokenUsage.Add(usage, entry);
                _summary.Usage = usage;
            }
            return _summary;
        }
    }

    internal void AddLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        using var document = EvalEventParser.ParseLine(line);
        if (document is null)
            return;
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var typeElement))
            return;
        var type = typeElement.GetString();
        if (_claude)
            AddClaudeLine(root, type);
        else
            AddPiLine(root, type);
    }

    private void AddClaudeLine(JsonElement root, string? type)
    {
        if (type == "assistant")
        {
            var message = root.TryGetProperty("message", out var messageElement) ? messageElement : root;
            var usage = message.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object
                ? EvalEventParser.ReadClaudeUsage(usageElement)
                : (EvalTokenUsage?)null;
            var messageId = message.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            if (!string.IsNullOrEmpty(messageId))
            {
                if (usage is not null)
                    _claudeUsageById[messageId] = usage;
                else
                    _claudeUsageById.TryAdd(messageId, new EvalTokenUsage(0, 0, 0, 0));
            }
            else
            {
                _claudeUnnamedTurns++;
                if (usage is not null)
                    _claudeUnnamedUsage = EvalTokenUsage.Add(_claudeUnnamedUsage, usage);
            }
            if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                EvalEventParser.ReadContentBlocks(content, _summary, "Read");
            _summary.FinalMessage = EvalEventParser.ExtractClaudeText(message) ?? _summary.FinalMessage;
        }
        else if (type == "result")
        {
            if (root.TryGetProperty("usage", out var resultUsage) && resultUsage.ValueKind == JsonValueKind.Object)
                _resultUsage = EvalEventParser.ReadClaudeUsage(resultUsage);
            if (root.TryGetProperty("num_turns", out var numTurns) && numTurns.TryGetInt32(out var turns))
                _resultTurns = turns;
            if (root.TryGetProperty("result", out var resultElement) && resultElement.ValueKind == JsonValueKind.String)
                _summary.FinalMessage = resultElement.GetString();
        }
    }

    private void AddPiLine(JsonElement root, string? type)
    {
        if (type == "message_end" && root.TryGetProperty("message", out var message))
        {
            var role = message.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : null;
            if (role == "assistant")
            {
                _summary.Turns++;
                if (message.TryGetProperty("usage", out var usage))
                    _summary.Usage = EvalTokenUsage.Add(_summary.Usage, EvalEventParser.ReadPiUsage(usage));
                var text = EvalEventParser.ExtractPiText(message);
                if (text is not null)
                    _summary.FinalMessage = text;
            }
        }
        else if (type == "tool_execution_start" && root.TryGetProperty("toolName", out var toolNameElement))
        {
            var toolName = toolNameElement.GetString();
            if (toolName is not null)
            {
                _summary.ToolCalls.Add(toolName);
                if (root.TryGetProperty("args", out var args))
                    EvalEventParser.ReadFileArg(args, _summary);
            }
        }
    }
}

internal static class EvalEventParser
{
    internal static EvalEventSummary ParseClaude(IEnumerable<string> lines)
    {
        var tracker = new EvalEventAccumulator("claude");
        foreach (var line in lines)
            tracker.AddLine(line);
        return tracker.Summary;
    }

    internal static EvalEventSummary ParsePi(IEnumerable<string> lines)
    {
        var tracker = new EvalEventAccumulator("pi");
        foreach (var line in lines)
            tracker.AddLine(line);
        return tracker.Summary;
    }

    internal static EvalEventSummary ParseAgent(string agent, IEnumerable<string> lines) =>
        agent == "pi" ? ParsePi(lines) : ParseClaude(lines);

    internal static (List<string> Tools, List<string> Servers)? ReadClaudeInit(string line)
    {
        using var document = ParseLine(line);
        if (document is null)
            return null;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var type) || type.GetString() != "system" ||
            !root.TryGetProperty("subtype", out var subtype) || subtype.GetString() != "init")
            return null;
        var tools = new List<string>();
        if (root.TryGetProperty("tools", out var toolsElement) && toolsElement.ValueKind == JsonValueKind.Array)
            tools.AddRange(toolsElement.EnumerateArray().Select(static t => t.GetString() ?? ""));
        var servers = new List<string>();
        if (root.TryGetProperty("mcp_servers", out var serversElement) && serversElement.ValueKind == JsonValueKind.Array)
            foreach (var server in serversElement.EnumerateArray())
                servers.Add(server.ValueKind == JsonValueKind.Object && server.TryGetProperty("name", out var name)
                    ? name.GetString() ?? ""
                    : server.GetString() ?? "");
        return (tools, servers);
    }

    internal static EvalPiToolEvent ReadPiToolEvent(string line)
    {
        var result = new EvalPiToolEvent();
        using var document = ParseLine(line);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
            return result;
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var typeElement))
            return result;
        var type = typeElement.GetString();
        if (type == "tool_execution_start" && root.TryGetProperty("toolName", out var toolName) &&
            toolName.ValueKind == JsonValueKind.String)
        {
            result.Called = toolName.GetString();
            return result;
        }
        if (type != "message_start" || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            return result;
        var role = message.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : null;
        if (role == "assistant")
        {
            result.AssistantStart = true;
            return result;
        }
        if (role != "system")
            return result;
        ReadToolNames(message, "toolsAdded", result.Added);
        ReadToolNames(message, "toolsRemoved", result.Removed);
        return result;
    }

    private static void ReadToolNames(JsonElement message, string property, List<string> names)
    {
        if (!message.TryGetProperty(property, out var tools) || tools.ValueKind != JsonValueKind.Array)
            return;
        foreach (var tool in tools.EnumerateArray())
            if (tool.ValueKind == JsonValueKind.Object && tool.TryGetProperty("name", out var name) &&
                name.ValueKind == JsonValueKind.String)
                names.Add(name.GetString()!);
    }

    internal static bool IsUsageLimit(string agent, string line)
    {
        if (agent != "claude")
            return false;
        using var document = ParseLine(line);
        if (document is null)
            return false;
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("type", out var eventType) && eventType.GetString() == "rate_limit_event" &&
            root.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object &&
            info.TryGetProperty("status", out var status) && status.GetString() == "rejected")
            return true;
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty("type", out var type) && type.GetString() == "result" &&
               root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True &&
               root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String &&
               result.GetString()!.Contains("limit", StringComparison.OrdinalIgnoreCase);
    }

    internal static JsonDocument? ParseLine(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static EvalTokenUsage ReadClaudeUsage(JsonElement usage)
    {
        var input = Long(usage, "input_tokens");
        var cacheCreation = Long(usage, "cache_creation_input_tokens");
        var cacheRead = Long(usage, "cache_read_input_tokens");
        var output = Long(usage, "output_tokens");
        return new(input, cacheCreation, cacheRead, output);
    }

    internal static EvalTokenUsage ReadPiUsage(JsonElement usage)
    {
        var input = Long(usage, "input");
        if (input == 0)
            input = Long(usage, "input_tokens");
        var cacheCreation = Long(usage, "cacheWrite");
        if (cacheCreation == 0)
            cacheCreation = Long(usage, "cache_creation_input_tokens");
        var cacheRead = Long(usage, "cacheRead");
        if (cacheRead == 0)
            cacheRead = Long(usage, "cache_read_input_tokens");
        var output = Long(usage, "output");
        if (output == 0)
            output = Long(usage, "output_tokens");
        return new(input, cacheCreation, cacheRead, output);
    }

    private static long Long(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        return 0;
    }

    internal static void ReadContentBlocks(JsonElement content, EvalEventSummary summary, string readToolName)
    {
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
                continue;
            if (block.TryGetProperty("type", out var blockType) && blockType.GetString() == "tool_use" &&
                block.TryGetProperty("name", out var nameElement))
            {
                var name = nameElement.GetString();
                if (name is not null)
                    summary.ToolCalls.Add(name);
                if (block.TryGetProperty("input", out var input))
                {
                    if (stringsEqual(name, readToolName) || stringsEqual(name, "read"))
                        ReadFileArg(input, summary);
                }
            }
        }
    }

    private static bool stringsEqual(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static void ReadFileArg(JsonElement input, EvalEventSummary summary)
    {
        try
        {
            var node = input.ValueKind == JsonValueKind.String ? JsonDocument.Parse(input.GetString() ?? "{}").RootElement : input;
            if (node.ValueKind != JsonValueKind.Object)
                return;
            foreach (var name in new[] { "file_path", "path", "filePath" })
            {
                if (node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var path = value.GetString();
                    if (!string.IsNullOrEmpty(path))
                        summary.FilesRead.Add(path);
                    return;
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    internal static string? ExtractClaudeText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
            return null;
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString();
        if (content.ValueKind != JsonValueKind.Array)
            return null;
        var builder = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object &&
                block.TryGetProperty("type", out var type) && type.GetString() == "text" &&
                block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                builder.Append(text.GetString());
        }
        return builder.Length == 0 ? null : builder.ToString();
    }

    internal static string? ExtractPiText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
            return null;
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString();
        if (content.ValueKind != JsonValueKind.Array)
            return null;
        var builder = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object &&
                block.TryGetProperty("type", out var type) && type.GetString() == "text" &&
                block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                builder.Append(text.GetString());
        }
        return builder.Length == 0 ? null : builder.ToString();
    }
}
