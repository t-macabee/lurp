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

    [GeneratedRegex(@"/\*.*?\*/|//[^\r\n]*", RegexOptions.Singleline)]
    private static partial Regex CSharpCommentPattern();

    internal static EvalScore Score(EvalTask task, string runDirectory, bool runEditChecks = false)
    {
        runDirectory = Path.GetFullPath(runDirectory);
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
            ApplyEditCheck(task, runDirectory, runEditChecks, score);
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

        ApplyEditCheck(task, runDirectory, runEditChecks, score);
        return score;
    }

    private static void ApplyEditCheck(EvalTask task, string runDirectory, bool runEditChecks, EvalScore score)
    {
        if (!runEditChecks || !IsEditTask(task))
            return;
        var (passed, detail) = CheckEdits(task, runDirectory);
        score.PassingEdits = passed;
        score.PassingEditsDetail = passed ? null : detail;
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
        if (string.IsNullOrEmpty(item.Path) || item.Line <= 0)
            return false;
        var evidencePath = NormalizePath(item.Path).TrimStart('/');
        if (toolText.Split('\n').Any(line =>
                ContainsPathToken(line, evidencePath) &&
                Regex.IsMatch(line, $"(?<![0-9.]){item.Line}(?![0-9.])")))
            return true;
        return filesRead.Any(path => PathsMatch(NormalizePath(path).TrimStart('/'), evidencePath));
    }

    private static bool ContainsPathToken(string text, string path)
    {
        var index = 0;
        while ((index = text.IndexOf(path, index, StringComparison.Ordinal)) >= 0)
        {
            var before = index == 0 || !IsPathWord(text[index - 1]);
            var after = index + path.Length == text.Length || !IsPathWord(text[index + path.Length]);
            if (before && after)
                return true;
            index++;
        }
        return false;
    }

    private static bool IsPathWord(char value) => char.IsLetterOrDigit(value) || value is '_' or '-' or '.';

    private static bool PathsMatch(string left, string right) =>
        left.Equals(right, StringComparison.Ordinal) ||
        left.EndsWith("/" + right, StringComparison.Ordinal) ||
        right.EndsWith("/" + left, StringComparison.Ordinal);

    internal static string NormalizePath(string path) => path.Replace('\\', '/');

    private static (bool Passed, string? Detail) CheckEdits(EvalTask task, string runDirectory)
    {
        runDirectory = Path.GetFullPath(runDirectory);
        var treeRoot = Path.Combine(runDirectory, "tree", "eNote");
        if (!Directory.Exists(treeRoot))
            treeRoot = Path.Combine(runDirectory, "tree");
        if (!Directory.Exists(treeRoot))
            return (false, $"tree directory not found under {runDirectory}");
        var solution = !string.IsNullOrEmpty(task.Solution) ? Path.Combine(treeRoot, task.Solution) : null;
        if (solution is null || !File.Exists(solution))
        {
            var candidates = Directory.EnumerateFiles(treeRoot, "*.sln*", SearchOption.TopDirectoryOnly).ToList();
            if (candidates.Count == 0)
                return (false, $"solution not found under {treeRoot}");
            solution = candidates[0];
        }
        var target = !string.IsNullOrEmpty(task.TestProject) ? Path.Combine(treeRoot, task.TestProject) : solution;
        var build = RunProcess("dotnet", ["build", solution, "-c", "Release", "--nologo"], treeRoot);
        if (build.ExitCode != 0)
            return (false, "build failed" + Environment.NewLine + build.Output);
        if (task.Kind == "interface_edit")
        {
            var interfaceFailure = CheckInterfaceEdit(task, treeRoot);
            if (interfaceFailure is not null)
                return (false, interfaceFailure);
        }
        var filter = string.Join('|', task.NamedTests.Select(test => $"FullyQualifiedName~{test}"));
        if (filter.Length == 0)
            return (false, "named_tests is empty");
        var test = RunProcess("dotnet", ["test", target, "-c", "Release", "--no-build", "--filter", filter], treeRoot);
        if (IsNoTestMatched(test.Output))
            return (false, "no test matched the filter" + Environment.NewLine + test.Output);
        if (test.ExitCode != 0)
            return (false, "test failed" + Environment.NewLine + test.Output);
        return (true, null);
    }

    private static bool IsNoTestMatched(string output) =>
        output.Contains("No test matches the given testcase filter", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("No tests matched", StringComparison.OrdinalIgnoreCase);

    private static string? CheckInterfaceEdit(EvalTask task, string treeRoot)
    {
        if (task.ReferenceFix is null || task.ReferenceFix.Edits.Count == 0)
            return "reference_fix is missing";
        var edit = task.ReferenceFix.Edits[0];
        var parameterNames = AddedParameterNames(edit);
        if (parameterNames.Count == 0)
            return "reference_fix does not add a named parameter";
        var targetPath = Path.Combine(treeRoot, edit.Path);
        if (!File.Exists(targetPath))
            return $"edited target not found: {edit.Path}";
        var text = CSharpCommentPattern().Replace(File.ReadAllText(targetPath), " ");
        if (edit.Find is not null && text.Contains(edit.Find, StringComparison.Ordinal))
            return $"interface declaration was not changed in {edit.Path}";
        foreach (var name in parameterNames)
        {
            if (!Regex.IsMatch(text, $@"\b{Regex.Escape(name)}\s*(?:=|,|\))"))
                return $"parameter {name} was not added in {edit.Path}";
        }
        return null;
    }

    private static List<string> AddedParameterNames(EvalEdit edit)
    {
        var names = new List<string>();
        if (edit.Find is null || edit.Replace is null)
            return names;
        var prefix = 0;
        while (prefix < edit.Find.Length && prefix < edit.Replace.Length &&
               edit.Find[prefix] == edit.Replace[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < edit.Find.Length - prefix && suffix < edit.Replace.Length - prefix &&
               edit.Find[edit.Find.Length - 1 - suffix] == edit.Replace[edit.Replace.Length - 1 - suffix])
            suffix++;
        var inserted = edit.Replace.Substring(prefix, edit.Replace.Length - prefix - suffix);
        foreach (Match match in Regex.Matches(inserted, @"\b([A-Za-z_]\w*)\s*="))
            names.Add(match.Groups[1].Value);
        if (names.Count == 0)
            foreach (Match match in Regex.Matches(inserted, @"\b([A-Za-z_]\w*)\b(?=\s*(?:,|\)|$))"))
                names.Add(match.Groups[1].Value);
        return names.Distinct(StringComparer.Ordinal).ToList();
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
        runDirectory = Path.GetFullPath(runDirectory);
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
