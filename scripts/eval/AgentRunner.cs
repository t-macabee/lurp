using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Shared;
using Microsoft.Data.Sqlite;

namespace Lurp.Eval;

internal sealed class EvalRunRequest
{
    internal string TasksPath { get; init; } = "";
    internal string TaskId { get; init; } = "";
    internal EvalArm Arm { get; init; }
    internal string Agent { get; init; } = "claude";
    internal string Model { get; init; } = "";
    internal int Repeat { get; init; } = 1;
    internal string LurpPath { get; init; } = "";
    internal string InputPath { get; init; } = "";
    internal string IndexPath { get; init; } = "";
    internal string OutPath { get; init; } = "";
}

internal sealed class EvalAgentLaunch
{
    internal string FileName { get; init; } = "";
    internal List<string> Arguments { get; init; } = [];
    internal Dictionary<string, string> Environment { get; init; } = new(StringComparer.Ordinal);
    internal string WorkingDirectory { get; init; } = "";
}

internal static class EvalAgentRunner
{
    internal const int MaxTurns = 40;
    internal const long MaxInputTokens = 2_000_000;
    internal const int McpToolTimeoutSeconds = 600;
    internal const string SystemPrompt =
        "You answer questions about the C# repository in the current directory. Use only the tools provided. " +
        "Investigate the code and return a final fenced JSON block with exactly these keys: " +
        "answer (array of strings), evidence (array of objects with symbol_id, or path and line), " +
        "unknowns (array of strings), and absent (array of strings). The final block must be the last fenced JSON block in your response.";

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        string? tasks = null, taskId = null, arm = null, agent = null, model = null, lurp = null, input = null, index = null, output = null;
        var repeat = 1;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--tasks" when value is not null: tasks = value; i++; break;
                case "--task" when value is not null: taskId = value; i++; break;
                case "--arm" when value is not null: arm = value; i++; break;
                case "--agent" when value is not null: agent = value; i++; break;
                case "--model" when value is not null: model = value; i++; break;
                case "--repeat" when value is not null: repeat = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); i++; break;
                case "--lurp" when value is not null: lurp = value; i++; break;
                case "--input" when value is not null: input = value; i++; break;
                case "--index" when value is not null: index = value; i++; break;
                case "--out" when value is not null: output = value; i++; break;
            }
        }
        if (tasks is null || taskId is null || arm is null || agent is null || model is null ||
            lurp is null || input is null || index is null || output is null)
            throw new EvalException("usage: eval run --tasks <file> --task <id> --arm <A|B|C> --agent <claude|pi> --model <id> --repeat <n> --lurp <dll> --input <tree> --index <dir> --out <dir>");
        if (agent is not ("claude" or "pi"))
            throw new EvalException($"unknown agent: {agent}");
        var request = new EvalRunRequest
        {
            TasksPath = tasks,
            TaskId = taskId,
            Arm = EvalArms.Parse(arm),
            Agent = agent,
            Model = model,
            Repeat = repeat,
            LurpPath = Path.GetFullPath(lurp),
            InputPath = Path.GetFullPath(input),
            IndexPath = Path.GetFullPath(index),
            OutPath = Path.GetFullPath(output)
        };
        var metadata = await RunAsync(request);
        return metadata.StopReason is "agent_error" or "proxy_error" or "usage_limit" or "isolation_error" ? 1 : 0;
    }

    internal static async Task<EvalRunMetadata> RunAsync(EvalRunRequest request, EvalAgentLaunch? launchOverride = null)
    {
        var taskFile = EvalTaskFile.Load(request.TasksPath);
        var task = taskFile.Task(request.TaskId);
        var runName = $"{Sanitize(task.Id)}-{EvalArms.Name(request.Arm)}-{request.Agent}-{Sanitize(request.Model)}-r{request.Repeat}";
        var runDirectory = Path.Combine(request.OutPath, runName);
        Directory.CreateDirectory(runDirectory);

        var metadata = new EvalRunMetadata
        {
            TaskId = task.Id,
            Arm = EvalArms.Name(request.Arm),
            Agent = request.Agent,
            Model = request.Model,
            Repeat = request.Repeat,
            RunDirectory = runDirectory,
            StartedUtc = DateTime.UtcNow.ToString("O")
        };

        var treeDirectory = Path.Combine(runDirectory, "tree");
        var indexDirectory = Path.Combine(runDirectory, "index");
        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
        if (launchOverride is null)
        {
            credentials = EvalSecrets.AgentCredentials(request.Agent, request.Model);
            CopyDirectory(request.InputPath, treeDirectory);
            CopyDirectory(request.IndexPath, indexDirectory);
            ApplySetup(treeDirectory, task.Setup, task);
        }
        else
        {
            Directory.CreateDirectory(treeDirectory);
            Directory.CreateDirectory(indexDirectory);
        }

        var solutionPath = FindSolution(treeDirectory, task);
        if (launchOverride is null)
            RebindIndexWorkspace(indexDirectory, treeDirectory, solutionPath);
        var workingDirectory = solutionPath is not null
            ? Path.GetDirectoryName(solutionPath) ?? treeDirectory
            : treeDirectory;
        if (launchOverride is not null && !string.IsNullOrEmpty(launchOverride.WorkingDirectory))
            workingDirectory = launchOverride.WorkingDirectory;

        var proxyLog = Path.Combine(runDirectory, "proxy.jsonl");
        var mcpConfig = Path.Combine(runDirectory, "mcp-config.json");
        var launch = launchOverride ?? BuildLaunch(request, task, runDirectory, indexDirectory, solutionPath, workingDirectory, proxyLog, mcpConfig, credentials);

        var eventsPath = Path.Combine(runDirectory, "events.jsonl");
        var finalPath = Path.Combine(runDirectory, "final.txt");
        var stderrPath = Path.Combine(runDirectory, "stderr.txt");
        var psi = new ProcessStartInfo
        {
            FileName = launch.FileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        var setsidPath = FindSetsid();
        if (setsidPath is not null)
        {
            psi.FileName = setsidPath;
            psi.ArgumentList.Add(launch.FileName);
        }
        foreach (var arg in launch.Arguments)
            psi.ArgumentList.Add(arg);
        foreach (var pair in launch.Environment)
            psi.Environment[pair.Key] = pair.Value;

        using var process = Process.Start(psi) ?? throw new EvalException($"failed to start {launch.FileName}");
        var processGroupId = setsidPath is not null ? process.Id : 0;
        using var processGroupCleanup = new ProcessGroupCleanup(processGroupId);
        process.StandardInput.Close();

        var tracker = new EvalEventAccumulator(request.Agent);
        var turns = 0;
        var usage = new EvalTokenUsage(0, 0, 0, 0);
        var toolCalls = 0;
        string? finalMessage = null;
        var stopReason = "";
        var error = (string?)null;
        var initSeen = false;
        var piDeclared = new List<string>();
        var piAssistantSeen = false;
        var eventLock = new object();

        using var eventsWriter = new EventLogWriter(eventsPath, eventLock);
        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                lock (eventLock)
                {
                    EvalSecrets.AppendLine(stderrPath, line);
                    if (error is null)
                        error = line;
                }
            }
        });

        var stdoutTask = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var redacted = EvalSecrets.Redact(line);
                eventsWriter.WriteLine(redacted);
                if (request.Agent == "claude" && EvalEventParser.ReadClaudeInit(line) is { } init)
                {
                    initSeen = true;
                    var problem = IsolationProblem(request.Arm, init.Tools, init.Servers);
                    if (problem is not null)
                    {
                        lock (eventLock)
                        {
                            stopReason = "isolation_error";
                            error = problem;
                        }
                        Kill(process, processGroupId);
                        break;
                    }
                }
                if (request.Agent == "pi" && PiToolProblem(request.Arm, EvalEventParser.ReadPiToolEvent(line), piDeclared, ref piAssistantSeen) is { } piProblem)
                {
                    lock (eventLock)
                    {
                        stopReason = "isolation_error";
                        error = piProblem;
                    }
                    Kill(process, processGroupId);
                    break;
                }
                if (EvalEventParser.IsUsageLimit(request.Agent, line))
                {
                    lock (eventLock)
                        stopReason = "usage_limit";
                    Kill(process, processGroupId);
                    break;
                }
                tracker.AddLine(line);
                var summary = tracker.Summary;
                turns = summary.Turns;
                usage = summary.Usage;
                toolCalls = summary.ToolCalls.Count;
                if (summary.FinalMessage is not null)
                    finalMessage = summary.FinalMessage;
                if (turns > MaxTurns)
                {
                    lock (eventLock)
                        stopReason = "budget_turns";
                    Kill(process, processGroupId);
                    break;
                }
                if (usage.InputTotal >= MaxInputTokens)
                {
                    lock (eventLock)
                        stopReason = "budget_tokens";
                    Kill(process, processGroupId);
                    break;
                }
            }
        });

        var outputTask = Task.WhenAll(stdoutTask, stderrTask);
        var exitTask = process.WaitForExitAsync();
        var first = await Task.WhenAny(exitTask, outputTask);
        if (first == outputTask)
            await outputTask;
        try
        {
            await exitTask;
        }
        catch (InvalidOperationException)
        {
        }
        TerminateProcessGroup(processGroupId);
        try
        {
            await outputTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }

        if (stopReason.Length == 0 && launchOverride is null && request.Agent == "claude" && !initSeen)
        {
            stopReason = "isolation_error";
            error = "claude emitted no init event";
        }
        if (stopReason.Length == 0 && launchOverride is null && process.ExitCode == 0 && !ProxyListedTools(proxyLog))
        {
            stopReason = "isolation_error";
            error = "agent never listed Lurp tools";
        }
        if (stopReason.Length == 0)
        {
            if (process.ExitCode != 0)
            {
                stopReason = "agent_error";
                if (error is null)
                    error = $"agent exited {process.ExitCode}";
            }
            else
            {
                stopReason = "completed";
            }
        }

        if (!File.Exists(finalPath))
            EvalSecrets.WriteAllText(finalPath, finalMessage ?? "");
        EvalSecrets.WriteAllText(Path.Combine(runDirectory, "task.json"),
            JsonSerializer.Serialize(task, EvalJson.Indented));

        metadata.FinishedUtc = DateTime.UtcNow.ToString("O");
        metadata.ExitCode = process.ExitCode;
        metadata.StopReason = stopReason;
        metadata.Turns = turns;
        metadata.InputTokens = usage.Input;
        metadata.CacheCreationInputTokens = usage.CacheCreation;
        metadata.CacheReadInputTokens = usage.CacheRead;
        metadata.OutputTokens = usage.Output;
        metadata.ToolCalls = toolCalls;
        metadata.Error = error is null ? null : EvalSecrets.Redact(error);
        metadata.Write(runDirectory);
        return metadata;
    }

    internal static string? IsolationProblem(EvalArm arm, IReadOnlyList<string> tools, IReadOnlyList<string> servers)
    {
        var allowed = new HashSet<string>(["Read", "Edit"], StringComparer.Ordinal);
        foreach (var name in EvalArms.ToolNames(arm))
            allowed.Add("mcp__lurp__" + name);
        var extraTools = tools.Where(t => !allowed.Contains(t)).ToList();
        var extraServers = servers.Where(static s => s != "lurp").ToList();
        var problems = new List<string>();
        if (extraTools.Count > 0 || extraServers.Count > 0)
            problems.Add($"unexpected tools: [{string.Join(", ", extraTools)}]; unexpected MCP servers: [{string.Join(", ", extraServers)}]");
        if (MissingLurpTools(arm, tools) is { } missing)
            problems.Add(missing);
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    private static string? PiToolProblem(EvalArm arm, EvalPiToolEvent piEvent, List<string> declared, ref bool assistantSeen)
    {
        piEvent.Removed.ForEach(name => declared.Remove(name));
        declared.AddRange(piEvent.Added);
        if (piEvent.Called is { } called)
            return PiIsolationProblem(arm, [called], false);
        if (piEvent.Added.Count > 0)
            return PiIsolationProblem(arm, piEvent.Added, false);
        if (piEvent.AssistantStart && !assistantSeen)
        {
            assistantSeen = true;
            return PiIsolationProblem(arm, declared, true);
        }
        return null;
    }

    internal static string? PiIsolationProblem(EvalArm arm, IReadOnlyList<string> tools, bool declared)
    {
        var allowed = new HashSet<string>(["read", "edit"], StringComparer.Ordinal);
        foreach (var name in EvalArms.ToolNames(arm))
            allowed.Add("mcp__lurp__" + name);
        var problems = new List<string>();
        var extraTools = tools.Where(t => !allowed.Contains(t)).Distinct(StringComparer.Ordinal).ToList();
        if (extraTools.Count > 0)
            problems.Add($"unexpected tools: [{string.Join(", ", extraTools)}]");
        if (declared && MissingLurpTools(arm, tools) is { } missing)
            problems.Add(missing);
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    private static string? MissingLurpTools(EvalArm arm, IReadOnlyList<string> tools)
    {
        var missing = EvalArms.ToolNames(arm).Select(static name => "mcp__lurp__" + name)
            .Where(name => !tools.Contains(name, StringComparer.Ordinal)).ToList();
        return missing.Count == 0 ? null : $"missing tools: [{string.Join(", ", missing)}]";
    }

    private static bool ProxyListedTools(string proxyLog)
    {
        if (!File.Exists(proxyLog))
            return false;
        foreach (var line in File.ReadLines(proxyLog))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                if (entry.TryGetProperty("direction", out var direction) && direction.GetString() == "server" &&
                    entry.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                    message.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                    result.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                    return true;
            }
            catch (JsonException)
            {
            }
        }
        return false;
    }

    private static void Kill(Process process, int processGroupId)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        TerminateProcessGroup(processGroupId);
    }

    private static string? FindSetsid()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        foreach (var path in new[] { "/usr/bin/setsid", "/bin/setsid" })
            if (File.Exists(path))
                return path;
        return null;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int PosixKill(int pid, int signal);

    private static void TerminateProcessGroup(int processGroupId)
    {
        if (processGroupId <= 0 || OperatingSystem.IsWindows())
            return;
        try
        {
            if (PosixKill(-processGroupId, 15) != 0)
                return;
            Thread.Sleep(200);
            _ = PosixKill(-processGroupId, 9);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private sealed class EventLogWriter : IDisposable
    {
        private readonly object _gate;
        private readonly StreamWriter _writer;
        private bool _disposed;

        internal EventLogWriter(string path, object gate)
        {
            _gate = gate;
            _writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }

        internal void WriteLine(string line)
        {
            lock (_gate)
            {
                if (!_disposed)
                    _writer.WriteLine(line);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _writer.Dispose();
            }
        }
    }

    private sealed class ProcessGroupCleanup : IDisposable
    {
        private readonly int _processGroupId;
        private readonly PosixSignalRegistration[] _registrations;
        private int _cleaned;

        internal ProcessGroupCleanup(int processGroupId)
        {
            _processGroupId = processGroupId;
            if (processGroupId > 0 && !OperatingSystem.IsWindows())
            {
                _registrations =
                [
                    PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal),
                    PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal),
                ];
            }
            else
            {
                _registrations = [];
            }
        }

        public void Dispose()
        {
            Terminate();
            foreach (var registration in _registrations)
                registration.Dispose();
        }

        private void OnSignal(PosixSignalContext context) => Terminate();

        private void Terminate()
        {
            if (Interlocked.Exchange(ref _cleaned, 1) == 0)
                TerminateProcessGroup(_processGroupId);
        }
    }

    private static EvalAgentLaunch BuildLaunch(EvalRunRequest request, EvalTask task, string runDirectory,
        string indexDirectory, string? solutionPath, string workingDirectory, string proxyLog, string mcpConfigPath,
        Dictionary<string, string> credentials)
    {
        var evalAssembly = typeof(EvalAgentRunner).Assembly.Location;
        var proxyArgs = new List<string>
        {
            evalAssembly, "proxy", "--log", proxyLog, "--arm", EvalArms.Name(request.Arm), "--",
            "dotnet", request.LurpPath, "--mode=serve", $"--output-dir={indexDirectory}"
        };
        if (solutionPath is not null)
            proxyArgs.Add($"--solution={solutionPath}");

        var environment = new Dictionary<string, string>(credentials, StringComparer.Ordinal);
        if (request.Agent == "claude")
        {
            WriteMcpConfig(mcpConfigPath, request.Agent, "dotnet", proxyArgs);
            environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
            environment["MCP_TOOL_TIMEOUT"] = (McpToolTimeoutSeconds * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new EvalAgentLaunch
            {
                FileName = "claude",
                WorkingDirectory = workingDirectory,
                Environment = environment,
                Arguments =
                [
                    "-p", "--model", request.Model, "--setting-sources", "", "--disable-slash-commands",
                    "--strict-mcp-config", "--mcp-config", mcpConfigPath, "--tools", "Read,Edit", "--allowedTools", "Read Edit mcp__lurp__*", "--system-prompt", SystemPrompt,
                    "--no-session-persistence", "--output-format", "stream-json", "--verbose", task.Prompt
                ]
            };
        }

        var agentDirectory = Path.Combine(runDirectory, "agent");
        Directory.CreateDirectory(agentDirectory);
        WriteMcpConfig(Path.Combine(agentDirectory, "mcp.json"), request.Agent, "dotnet", proxyArgs);
        environment["PI_CODING_AGENT_DIR"] = agentDirectory;
        environment["HOME"] = Path.Combine(runDirectory, "home");
        Directory.CreateDirectory(environment["HOME"]);
        return new EvalAgentLaunch
        {
            FileName = "pi",
            WorkingDirectory = workingDirectory,
            Environment = environment,
            Arguments =
            [
                "-p", "--mode", "json", "--model", request.Model, "--thinking", "medium", "--no-session",
                "--no-context-files", "--no-extensions", "--extension", "builtin:mcp", "--no-skills", "--no-prompt-templates", "--no-themes",
                "--tools", "read,edit," + string.Join(",", EvalArms.ToolNames(request.Arm).Select(static name => "mcp__lurp__" + name)),
                "--system-prompt", SystemPrompt, task.Prompt
            ]
        };
    }

    private static void WriteMcpConfig(string path, string agent, string command, List<string> args)
    {
        var server = new JsonObject
        {
            ["command"] = command,
            ["args"] = new JsonArray(args.Select(static arg => (JsonNode?)JsonValue.Create(arg)).ToArray())
        };
        if (agent == "pi")
        {
            server["exposure"] = "direct";
            server["timeout"] = McpToolTimeoutSeconds;
        }
        var config = new JsonObject { ["mcpServers"] = new JsonObject { ["lurp"] = server } };
        EvalSecrets.WriteAllText(path, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? FindSolution(string treeDirectory, EvalTask task)
    {
        if (!string.IsNullOrEmpty(task.Solution))
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(treeDirectory, "eNote", task.Solution),
                         Path.Combine(treeDirectory, task.Solution)
                     })
                if (File.Exists(candidate))
                    return candidate;
        }
        var root = Directory.Exists(Path.Combine(treeDirectory, "eNote"))
            ? Path.Combine(treeDirectory, "eNote")
            : treeDirectory;
        if (!Directory.Exists(root))
            return null;
        return Directory.EnumerateFiles(root, "*.sln*", SearchOption.TopDirectoryOnly).FirstOrDefault();
    }

    private static void RebindIndexWorkspace(string indexDirectory, string treeDirectory, string? solutionPath)
    {
        var dbPath = Path.Combine(indexDirectory, "index.db");
        if (!File.Exists(dbPath))
            return;
        var treeRoot = Path.GetFullPath(treeDirectory);
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = OFF;";
            pragma.ExecuteNonQuery();
        }
        var rows = new List<(string WorkspaceId, string GitRoot, string SolutionPath)>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT workspace_id, git_root, solution_path FROM workspaces;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        if (rows.Count == 0)
            return;
        var targets = new List<(string OldId, string NewId, string Root, string Solution)>();
        foreach (var row in rows)
        {
            string newSolution;
            if (rows.Count == 1 && solutionPath is not null)
            {
                newSolution = Path.GetFullPath(solutionPath);
            }
            else
            {
                var oldRoot = PathNormalizer.ToForwardSlash(row.GitRoot).TrimEnd('/');
                var oldSolution = PathNormalizer.ToForwardSlash(row.SolutionPath);
                var relative = oldSolution.StartsWith(oldRoot + "/", StringComparison.OrdinalIgnoreCase)
                    ? oldSolution[(oldRoot.Length + 1)..]
                    : Path.IsPathRooted(row.SolutionPath) ? Path.GetFileName(oldSolution) : oldSolution;
                var candidate = solutionPath is null && rows.Count == 1
                    ? Path.Combine(treeRoot, Path.GetFileName(oldSolution))
                    : Path.Combine(treeRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                if (solutionPath is not null && !File.Exists(candidate))
                {
                    var nested = Path.Combine(treeRoot, "eNote", relative.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(nested))
                        candidate = nested;
                }
                if (solutionPath is not null && !File.Exists(candidate))
                    throw new EvalException($"copied index workspace solution not found in run tree: {row.SolutionPath}");
                newSolution = Path.GetFullPath(candidate);
            }
            var newRoot = solutionPath is not null ? Path.GetDirectoryName(newSolution)! : treeRoot;
            var root = PathNormalizer.NormalizeForStorage(newRoot).TrimEnd('/');
            var solution = PathNormalizer.NormalizeForStorage(newSolution);
            var relativeSolution = solution.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
                ? solution[(root.Length + 1)..]
                : solution;
            var workspaceId = $"workspace://{root}/{relativeSolution}";
            if (PathNormalizer.TryGetRelativePathInside(Path.GetFullPath(root), treeRoot) is null ||
                PathNormalizer.TryGetRelativePathInside(Path.GetFullPath(solution), treeRoot) is null)
                throw new EvalException($"copied index workspace is outside the run tree: {root}");
            targets.Add((row.WorkspaceId, workspaceId, root, solution));
        }
        using var transaction = connection.BeginTransaction();
        foreach (var target in targets)
        {
            if (target.OldId == target.NewId)
                continue;
            using (var snapshots = connection.CreateCommand())
            {
                snapshots.Transaction = transaction;
                snapshots.CommandText = "UPDATE snapshots SET workspace_id = @new WHERE workspace_id = @old;";
                snapshots.Parameters.AddWithValue("@new", target.NewId);
                snapshots.Parameters.AddWithValue("@old", target.OldId);
                snapshots.ExecuteNonQuery();
            }
            foreach (var table in new[] { "snapshot_pins", "workspace_annotations" })
            {
                using var move = connection.CreateCommand();
                move.Transaction = transaction;
                move.CommandText = $"UPDATE OR IGNORE {table} SET workspace_id = @new WHERE workspace_id = @old;";
                move.Parameters.AddWithValue("@new", target.NewId);
                move.Parameters.AddWithValue("@old", target.OldId);
                move.ExecuteNonQuery();
                using var remove = connection.CreateCommand();
                remove.Transaction = transaction;
                remove.CommandText = $"DELETE FROM {table} WHERE workspace_id = @old;";
                remove.Parameters.AddWithValue("@old", target.OldId);
                remove.ExecuteNonQuery();
            }
        }
        foreach (var oldId in rows.Select(static row => row.WorkspaceId).Distinct(StringComparer.Ordinal))
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM workspaces WHERE workspace_id = @old;";
            delete.Parameters.AddWithValue("@old", oldId);
            delete.ExecuteNonQuery();
        }
        foreach (var target in targets.GroupBy(static t => t.NewId, StringComparer.Ordinal).Select(static group => group.First()))
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO workspaces (workspace_id, git_root, solution_path) VALUES (@new, @gitRoot, @solutionPath);";
            insert.Parameters.AddWithValue("@new", target.NewId);
            insert.Parameters.AddWithValue("@gitRoot", target.Root);
            insert.Parameters.AddWithValue("@solutionPath", target.Solution);
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void ApplySetup(string treeDirectory, EvalSetup setup, EvalTask task)
    {
        if (setup.Kind is "none" or "")
            return;
        var root = treeDirectory;
        if (Directory.Exists(Path.Combine(treeDirectory, "eNote")))
            root = Path.Combine(treeDirectory, "eNote");
        foreach (var edit in setup.Edits)
        {
            var path = Path.Combine(root, edit.Path);
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            if (edit.Content is not null)
            {
                File.WriteAllText(path, edit.Content);
            }
            else if (edit.Append is not null)
            {
                File.AppendAllText(path, edit.Append);
            }
            else if (edit.Find is not null && edit.Replace is not null)
            {
                var text = File.ReadAllText(path);
                if (!text.Contains(edit.Find, StringComparison.Ordinal))
                    throw new EvalException($"setup find text not found in {edit.Path}");
                File.WriteAllText(path, text.Replace(edit.Find, edit.Replace, StringComparison.Ordinal));
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (!Directory.Exists(source))
            throw new EvalException($"input directory not found: {source}");
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            if (directory.Contains("/.git/", StringComparison.Ordinal) || directory.EndsWith("/.git", StringComparison.Ordinal))
                continue;
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (file.Contains("/.git/", StringComparison.Ordinal))
                continue;
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        return builder.ToString();
    }
}
