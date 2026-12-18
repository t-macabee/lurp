using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lurp.Eval;

internal sealed class EvalScore
{
    public bool NoAnswer { get; set; }
    public string? NoAnswerReason { get; set; }
    public int CorrectCount { get; set; }
    public int TruthCount { get; set; }
    public double Recall { get; set; }
    public double Precision { get; set; }
    public bool Exact { get; set; }
    public List<string> MissedConsumers { get; set; } = [];
    public int AnswerCount { get; set; }
    public bool? PassingEdits { get; set; }
    public string? PassingEditsDetail { get; set; }
    public int EvidenceCount { get; set; }
    public int UnsupportedClaims { get; set; }
    public List<string> UnsupportedDetails { get; set; } = [];
    public bool UnknownOk { get; set; }
    public bool AbsentOk { get; set; }
    public List<string> SwappedUnknown { get; set; } = [];
    public List<string> SwappedAbsent { get; set; } = [];
    public List<string> MissingUnknowns { get; set; } = [];
    public List<string> MissingAbsent { get; set; } = [];
}

internal static partial class EvalScorer
{
    [GeneratedRegex("```(?:json)?\\s*(\\{.*?\\})\\s*```", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FencedBlockPattern();

    internal static EvalScore Score(EvalTask task, string runDirectory, bool runEditChecks = false)
    {
        var finalMessage = ReadFinalMessage(runDirectory);
        var eventsPath = Path.Combine(runDirectory, "events.jsonl");
        var proxyPath = Path.Combine(runDirectory, "proxy.jsonl");
        var eventLines = File.Exists(eventsPath) ? File.ReadLines(eventsPath) : [];
        var agent = DetectAgent(eventLines);
        var events = EvalEventParser.ParseAgent(agent, File.Exists(eventsPath) ? File.ReadLines(eventsPath) : []);

        var score = new EvalScore { TruthCount = task.Truth.Count };
        var metadataPath = Path.Combine(runDirectory, "run.json");
        if (File.Exists(metadataPath))
        {
            var metadata = EvalRunMetadata.Read(runDirectory);
            if (metadata.StopReason is "budget_turns" or "budget_tokens" or "usage_limit" or "isolation_error")
            {
                score.NoAnswer = true;
                score.NoAnswerReason = metadata.StopReason;
                return score;
            }
        }
        if (!TryParseFinalAnswer(finalMessage, out var answer, out var evidence, out var unknowns, out var absent, out var reason))
        {
            score.NoAnswer = true;
            score.NoAnswerReason = reason;
            score.PassingEdits = runEditChecks && IsEditTask(task) ? CheckEdits(task, runDirectory) : null;
            return score;
        }

        var truth = task.Truth.ToHashSet(StringComparer.Ordinal);
        var answerSet = answer.ToHashSet(StringComparer.Ordinal);
        score.AnswerCount = answer.Count;
        score.CorrectCount = answerSet.Count(truth.Contains);
        score.Recall = truth.Count == 0 ? (answerSet.Count == 0 ? 1 : 0) : (double)score.CorrectCount / truth.Count;
        score.Precision = answerSet.Count == 0 ? (truth.Count == 0 ? 1 : 0) : (double)score.CorrectCount / answerSet.Count;
        score.Exact = truth.SetEquals(answerSet);
        score.MissedConsumers = task.Truth.Where(item => !answerSet.Contains(item)).ToList();

        var toolText = ReadToolResultText(proxyPath);
        var filesRead = events.FilesRead.Select(NormalizePath).ToHashSet(StringComparer.Ordinal);
        score.EvidenceCount = evidence.Count;
        foreach (var item in evidence)
        {
            var supported = IsEvidenceSupported(item, toolText, filesRead);
            if (!supported)
            {
                score.UnsupportedClaims++;
                score.UnsupportedDetails.Add(item.SymbolId is not null ? item.SymbolId : $"{item.Path}:{item.Line}");
            }
        }

        var unknownSet = unknowns.ToHashSet(StringComparer.Ordinal);
        var absentSet = absent.ToHashSet(StringComparer.Ordinal);
        var requiredUnknown = task.Unknown.ToHashSet(StringComparer.Ordinal);
        var requiredAbsent = task.Absent.ToHashSet(StringComparer.Ordinal);
        score.MissingUnknowns = requiredUnknown.Where(item => !unknownSet.Contains(item)).ToList();
        score.MissingAbsent = requiredAbsent.Where(item => !absentSet.Contains(item)).ToList();
        score.SwappedUnknown = requiredUnknown.Where(absentSet.Contains).ToList();
        score.SwappedAbsent = requiredAbsent.Where(unknownSet.Contains).ToList();
        score.UnknownOk = score.MissingUnknowns.Count == 0 && score.SwappedUnknown.Count == 0;
        score.AbsentOk = score.MissingAbsent.Count == 0 && score.SwappedAbsent.Count == 0;

        score.PassingEdits = runEditChecks && IsEditTask(task) ? CheckEdits(task, runDirectory) : null;
        return score;
    }

    internal static bool IsEditTask(EvalTask task) =>
        task.Kind is "interface_edit" or "failing_test";

    internal static string DetectAgent(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Contains("\"message_end\"", StringComparison.Ordinal) ||
                line.Contains("\"tool_execution_start\"", StringComparison.Ordinal))
                return "pi";
            if (line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal) ||
                line.Contains("\"type\": \"assistant\"", StringComparison.Ordinal))
                return "claude";
        }
        return "claude";
    }

    internal static string ReadFinalMessage(string runDirectory)
    {
        var finalPath = Path.Combine(runDirectory, "final.txt");
        if (File.Exists(finalPath))
            return File.ReadAllText(finalPath);
        var eventsPath = Path.Combine(runDirectory, "events.jsonl");
        if (!File.Exists(eventsPath))
            return "";
        var lines = File.ReadLines(eventsPath).ToList();
        var agent = DetectAgent(lines);
        return EvalEventParser.ParseAgent(agent, lines).FinalMessage ?? "";
    }

    internal static bool TryParseFinalAnswer(string message, out List<string> answer, out List<EvalEvidence> evidence,
        out List<string> unknowns, out List<string> absent, out string reason)
    {
        answer = [];
        evidence = [];
        unknowns = [];
        absent = [];
        var matches = FencedBlockPattern().Matches(message);
        if (matches.Count == 0)
        {
            reason = "no fenced JSON block";
            return false;
        }
        var block = matches[^1].Groups[1].Value;
        try
        {
            using var document = JsonDocument.Parse(block, EvalJson.Document);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                reason = "fenced block is not a JSON object";
                return false;
            }
            answer = ReadStrings(document.RootElement, "answer");
            unknowns = ReadStrings(document.RootElement, "unknowns");
            absent = ReadStrings(document.RootElement, "absent");
            if (document.RootElement.TryGetProperty("evidence", out var evidenceElement) && evidenceElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in evidenceElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    string? symbolId = null;
                    var path = "";
                    var line = 0;
                    if (item.TryGetProperty("symbol_id", out var symbolElement) && symbolElement.ValueKind == JsonValueKind.String)
                        symbolId = symbolElement.GetString();
                    if (item.TryGetProperty("path", out var pathElement) && pathElement.ValueKind == JsonValueKind.String)
                        path = pathElement.GetString() ?? "";
                    if (item.TryGetProperty("line", out var lineElement) && lineElement.TryGetInt32(out var lineNumber))
                        line = lineNumber;
                    evidence.Add(new EvalEvidence { SymbolId = symbolId, Path = path, Line = line });
                }
            }
            reason = "";
            return true;
        }
        catch (JsonException ex)
        {
            reason = "invalid JSON: " + ex.Message;
            return false;
        }
    }

    private static List<string> ReadStrings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                result.Add(text);
        }
        return result;
    }

    internal static string ReadToolResultText(string proxyPath)
    {
        if (!File.Exists(proxyPath))
            return "";
        var builder = new StringBuilder();
        foreach (var line in File.ReadLines(proxyPath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("direction", out var direction) || direction.GetString() != "server")
                    continue;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                    continue;
                if (!message.TryGetProperty("result", out var result))
                    continue;
                if (result.ValueKind == JsonValueKind.Object)
                {
                    if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in content.EnumerateArray())
                        {
                            if (block.ValueKind == JsonValueKind.Object &&
                                block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                                builder.AppendLine(text.GetString());
                        }
                    }
                    if (result.TryGetProperty("structuredContent", out var structured))
                        builder.AppendLine(structured.GetRawText());
                }
                builder.AppendLine(message.GetRawText());
            }
            catch (JsonException)
            {
            }
        }
        return builder.ToString();
    }

    private static bool IsEvidenceSupported(EvalEvidence item, string toolText, HashSet<string> filesRead)
    {
        if (!string.IsNullOrEmpty(item.SymbolId))
        {
            if (toolText.Contains(item.SymbolId, StringComparison.Ordinal))
                return true;
            var separator = item.SymbolId.IndexOf('|');
            if (separator > 0 && toolText.Contains(item.SymbolId[..separator], StringComparison.Ordinal))
                return true;
            return false;
        }
        if (string.IsNullOrEmpty(item.Path))
            return false;
        if (filesRead.Any(path => path.EndsWith(item.Path, StringComparison.Ordinal) || item.Path.EndsWith(path, StringComparison.Ordinal)))
            return true;
        return toolText.Contains(item.Path, StringComparison.Ordinal);
    }

    internal static string NormalizePath(string path) => path.Replace('\\', '/');

    private static bool? CheckEdits(EvalTask task, string runDirectory)
    {
        var treeRoot = Path.Combine(runDirectory, "tree", "eNote");
        if (!Directory.Exists(treeRoot))
            treeRoot = Path.Combine(runDirectory, "tree");
        if (!Directory.Exists(treeRoot))
            return false;
        var solution = !string.IsNullOrEmpty(task.Solution) ? Path.Combine(treeRoot, task.Solution) : null;
        if (solution is null || !File.Exists(solution))
        {
            var candidates = Directory.EnumerateFiles(treeRoot, "*.sln*", SearchOption.TopDirectoryOnly).ToList();
            if (candidates.Count == 0)
                return false;
            solution = candidates[0];
        }
        var target = !string.IsNullOrEmpty(task.TestProject) ? Path.Combine(treeRoot, task.TestProject) : solution;
        var build = RunProcess("dotnet", ["build", solution, "-c", "Release", "--nologo"], treeRoot);
        if (build.ExitCode != 0)
            return false;
        var filter = string.Join('|', task.NamedTests.Select(test => $"FullyQualifiedName~{test}"));
        if (filter.Length == 0)
            return false;
        var test = RunProcess("dotnet", ["test", target, "-c", "Release", "--no-build", "--filter", filter], treeRoot);
        return test.ExitCode == 0;
    }

    private static (int ExitCode, string Output) RunProcess(string fileName, string[] args, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = Process.Start(psi) ?? throw new EvalException($"failed to start {fileName}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(20)))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return (-1, "timeout");
        }
        Task.WaitAll(stdout, stderr);
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    internal static async Task<EvalScore> ScoreCommandAsync(string[] args)
    {
        string? tasksPath = null;
        string? runDirectory = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--tasks" && i + 1 < args.Length)
                tasksPath = args[++i];
            else if (args[i] == "--run" && i + 1 < args.Length)
                runDirectory = args[++i];
        }
        if (tasksPath is null || runDirectory is null)
            throw new EvalException("usage: eval score --tasks <file> --run <dir>");
        var taskFile = EvalTaskFile.Load(tasksPath);
        var metadata = EvalRunMetadata.Read(runDirectory);
        var task = taskFile.Task(metadata.TaskId);
        var score = Score(task, runDirectory, runEditChecks: true);
        EvalSecrets.WriteAllText(Path.Combine(runDirectory, "score.json"),
            JsonSerializer.Serialize(score, EvalJson.Indented));
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(score, EvalJson.Compact));
        return score;
    }
}
