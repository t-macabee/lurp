using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Eval;
using Lurp.Parity.Shared;

namespace Lurp.Tests;

public sealed class EvalHarnessTests : IntegrationTestBase
{
    private static string FixturePath(string relative) => Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "Eval", relative);

    [Fact]
    public void ScoresFixtureRuns()
    {
        var task = EvalTaskFile.Load(FixturePath("task.json")).Task("T-SCORE");
        var table = File.ReadAllLines(FixturePath("scores.tsv"));
        var header = table[0].Split('\t');
        var rows = table.Skip(1).Where(line => line.Length > 0).ToList();
        Assert.Equal(5, rows.Count);
        foreach (var row in rows)
        {
            var cells = row.Split('\t');
            var name = cells[0];
            var runDirectory = FixturePath(Path.Combine("Runs", name));
            var finalPath = Path.Combine(runDirectory, "final.txt");
            Assert.True(File.Exists(finalPath), $"missing fixture final message {finalPath}");
            var finalText = File.ReadAllText(finalPath);
            Assert.False(string.IsNullOrWhiteSpace(finalText), $"fixture final message is empty for {name}");
            var score = EvalScorer.Score(task, runDirectory);
            var expected = header.Zip(cells, (column, value) => (column, value)).ToDictionary(pair => pair.column, pair => pair.value);
            Assert.Equal(bool.Parse(expected["no_answer"]), score.NoAnswer);
            Assert.True(int.Parse(expected["correct"], CultureInfo.InvariantCulture) == score.CorrectCount, $"{name}: correct expected {expected["correct"]}, actual {score.CorrectCount}; no_answer={score.NoAnswer}; reason={score.NoAnswerReason}");
            Assert.Equal(double.Parse(expected["recall"], CultureInfo.InvariantCulture), score.Recall);
            Assert.Equal(double.Parse(expected["precision"], CultureInfo.InvariantCulture), score.Precision);
            Assert.Equal(bool.Parse(expected["exact"]), score.Exact);
            Assert.Equal(int.Parse(expected["missed"], CultureInfo.InvariantCulture), score.MissedConsumers.Count);
            Assert.Equal(int.Parse(expected["unsupported"], CultureInfo.InvariantCulture), score.UnsupportedClaims);
            Assert.Equal(bool.Parse(expected["unknown_ok"]), score.UnknownOk);
            Assert.Equal(bool.Parse(expected["absent_ok"]), score.AbsentOk);
            Assert.Equal(int.Parse(expected["swapped_unknown"], CultureInfo.InvariantCulture), score.SwappedUnknown.Count);
            Assert.Equal(int.Parse(expected["swapped_absent"], CultureInfo.InvariantCulture), score.SwappedAbsent.Count);
        }
    }

    [Fact]
    public void TaskFileSchema()
    {
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        var taskFile = Path.Combine(root, "scripts", "eval", "tasks", "enote-4ba9901.json");
        var result = TestProcess.Run("dotnet", [evalDll, "validate", "--tasks", taskFile, "--schema-only"], TimeSpan.FromMinutes(1));
        Assert.True(result.ExitCode == 0, $"schema validation failed: {result.Stdout}\n{result.Stderr}");
        Assert.Contains("PASS schema", result.Stdout);
    }

    [Fact]
    public async Task ValidateRejectsEvidenceOutsideDeclaration()
    {
        var files = new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace ValidateFixture;\npublic static class Anchor\n{\n    public static void Target() { }\n}\n"
        };
        var snapshotId = await IndexFullAsync("ValidateFixture", files);
        var anchorId = ResolveSymbolId(snapshotId, "global::ValidateFixture.Anchor.Target");
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        var kinds = new[] { "interface_edit", "interface_edit", "failing_test", "failing_test", "oversized_target", "unresolved_registration", "unresolved_registration", "no_match", "stale_snapshot", "large_group_table" };
        var tasks = kinds.Select((kind, index) => (object)new
        {
            id = $"task-{index}",
            kind,
            prompt = "p",
            anchor_ids = new[] { anchorId },
            anchor_sql = "SELECT 1",
            anchor_sql_result = new[] { new { present = true } },
            truth = new List<string> { "A" },
            evidence = new[] { new { symbol_id = anchorId, path = "src/ValidateFixture/Anchor.cs", line = index == 0 ? 1 : 4 } },
            unknown = Array.Empty<string>(),
            absent = Array.Empty<string>(),
            setup = new { kind = "none", edits = Array.Empty<object>() },
            named_tests = Array.Empty<string>(),
            reference_fix = (object?)null,
            solution = "",
            test_project = "",
            hub = false
        }).ToList();
        var probes = new object[]
        {
            new { id = "large-group-table", kind = "large_group_table", anchor_ids = new[] { anchorId }, evidence = new[] { new { symbol_id = anchorId, path = "src/ValidateFixture/Anchor.cs", line = 4 } } },
            new { id = "budget-too-small", kind = "budget_too_small", anchor_ids = new[] { anchorId }, evidence = new[] { new { symbol_id = anchorId, path = "src/ValidateFixture/Anchor.cs", line = 4 } } }
        };
        var taskFile = Path.Combine(TestDir, "validate-task.json");
        File.WriteAllText(taskFile, JsonSerializer.Serialize(new { pin = "test", tasks, probes }, EvalJson.Indented));
        var result = TestProcess.Run("dotnet", [evalDll, "validate", "--tasks", taskFile, "--index", TestDir, "--input", TestDir], TimeSpan.FromMinutes(2));
        Assert.True(result.ExitCode != 0, "validator accepted bad evidence");
        Assert.Contains("task-0: evidence does not match source", result.Stderr);
    }

    [Fact]
    public async Task BudgetStops()
    {
        var taskPath = FixturePath("task.json");
        var turnsScript = FixturePath("fake-agent-turns.sh");
        var tokensScript = FixturePath("fake-agent-tokens.sh");
        Assert.Contains("input_tokens", File.ReadAllText(turnsScript));
        Assert.Contains("600000", File.ReadAllText(tokensScript));

        var turnOut = Path.Combine(TestDir, "turns");
        Directory.CreateDirectory(turnOut);
        var turnsRequest = new EvalRunRequest
        {
            TasksPath = taskPath,
            TaskId = "T-SCORE",
            Arm = EvalArm.A,
            Agent = "claude",
            Model = "fake",
            Repeat = 1,
            OutPath = turnOut
        };
        var turnMetadata = await EvalAgentRunner.RunAsync(turnsRequest, new EvalAgentLaunch
        {
            FileName = "/bin/bash",
            Arguments = [turnsScript],
            WorkingDirectory = TestDir
        });
        Assert.True(File.Exists(Path.Combine(turnMetadata.RunDirectory, "events.jsonl")));
        var turnEventLines = File.ReadAllLines(Path.Combine(turnMetadata.RunDirectory, "events.jsonl"));
        Assert.NotEmpty(turnEventLines);
        Assert.Contains("\"usage\"", turnEventLines[0]);
        Assert.Equal("budget_turns", turnMetadata.StopReason);
        Assert.Equal(41, turnMetadata.Turns);
        var turnScore = EvalScorer.Score(
            JsonSerializer.Deserialize<EvalTask>(File.ReadAllText(taskPath), EvalJson.SnakeCase())!,
            turnMetadata.RunDirectory);
        Assert.True(turnScore.NoAnswer);
        Assert.Equal("budget_turns", turnScore.NoAnswerReason);

        var tokenOut = Path.Combine(TestDir, "tokens");
        Directory.CreateDirectory(tokenOut);
        var tokenRequest = new EvalRunRequest
        {
            TasksPath = taskPath,
            TaskId = "T-SCORE",
            Arm = EvalArm.A,
            Agent = "claude",
            Model = "fake",
            Repeat = 1,
            OutPath = tokenOut
        };
        var tokenMetadata = await EvalAgentRunner.RunAsync(tokenRequest, new EvalAgentLaunch
        {
            FileName = "/bin/bash",
            Arguments = [tokensScript],
            WorkingDirectory = TestDir
        });
        Assert.Equal("budget_tokens", tokenMetadata.StopReason);
        Assert.Equal(4, tokenMetadata.Turns);
        Assert.True(tokenMetadata.InputTokens >= EvalAgentRunner.MaxInputTokens);
        var tokenScore = EvalScorer.Score(
            JsonSerializer.Deserialize<EvalTask>(File.ReadAllText(taskPath), EvalJson.SnakeCase())!,
            tokenMetadata.RunDirectory);
        Assert.True(tokenScore.NoAnswer);
        Assert.Equal("budget_tokens", tokenScore.NoAnswerReason);
    }

    [Fact]
    public void UsageParsers()
    {
        var claudeLines = File.ReadAllLines(FixturePath("p0/claude-events.jsonl"));
        var piLines = File.ReadAllLines(FixturePath("p0/pi-events.jsonl"));
        using var expectedDocument = JsonDocument.Parse(File.ReadAllText(FixturePath("p0/expected.json")));
        var expected = expectedDocument.RootElement;
        Assert.NotEmpty(claudeLines);
        Assert.NotEmpty(piLines);
        AssertUsage(EvalEventParser.ParseClaude(claudeLines), expected.GetProperty("claude"));
        AssertUsage(EvalEventParser.ParsePi(piLines), expected.GetProperty("pi"));
    }

    private static void AssertUsage(EvalEventSummary summary, JsonElement expected)
    {
        Assert.Equal(expected.GetProperty("turns").GetInt32(), summary.Turns);
        Assert.Equal(expected.GetProperty("input").GetInt64(), summary.Usage.Input);
        Assert.Equal(expected.GetProperty("cache_creation").GetInt64(), summary.Usage.CacheCreation);
        Assert.Equal(expected.GetProperty("cache_read").GetInt64(), summary.Usage.CacheRead);
        Assert.Equal(expected.GetProperty("output").GetInt64(), summary.Usage.Output);
    }

    [Fact]
    public async Task NoKeyInLogs()
    {
        var marker = "EvalMarker_" + Guid.NewGuid().ToString("N");
        var deepSeekMarker = "EvalDeepSeek_" + Guid.NewGuid().ToString("N");
        var registeredMarker = "EvalRegistered_" + Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        var previousDeepSeek = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        var previousRegistered = Environment.GetEnvironmentVariable("EVAL_REGISTERED_MARKER");
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", marker);
        Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", deepSeekMarker);
        Environment.SetEnvironmentVariable("EVAL_REGISTERED_MARKER", registeredMarker);
        EvalSecrets.Register(registeredMarker);
        try
        {
            var script = FixturePath("fake-agent-marker.sh");
            var direct = TestProcess.Run("/bin/bash", [script], TimeSpan.FromSeconds(30));
            Assert.Contains(marker, direct.Stdout);
            Assert.Contains(deepSeekMarker, direct.Stdout);
            Assert.Contains(registeredMarker, direct.Stdout);
            var outDirectory = Path.Combine(TestDir, "marker");
            Directory.CreateDirectory(outDirectory);
            var metadata = await EvalAgentRunner.RunAsync(new EvalRunRequest
            {
                TasksPath = FixturePath("task.json"),
                TaskId = "T-SCORE",
                Arm = EvalArm.A,
                Agent = "claude",
                Model = "fake",
                Repeat = 1,
                OutPath = outDirectory
            }, new EvalAgentLaunch
            {
                FileName = "/bin/bash",
                Arguments = [script],
                WorkingDirectory = TestDir
            });
            Assert.True(Directory.Exists(metadata.RunDirectory));
            var files = Directory.EnumerateFiles(metadata.RunDirectory, "*", SearchOption.AllDirectories).ToList();
            Assert.NotEmpty(files);
            foreach (var file in files)
            {
                var content = File.ReadAllText(file);
                Assert.DoesNotContain(marker, content, StringComparison.Ordinal);
                Assert.DoesNotContain(deepSeekMarker, content, StringComparison.Ordinal);
                Assert.DoesNotContain(registeredMarker, content, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", previous);
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", previousDeepSeek);
            Environment.SetEnvironmentVariable("EVAL_REGISTERED_MARKER", previousRegistered);
        }
    }

    [Fact]
    public async Task ClaudeIsolationCheck()
    {
        var leakScript = FixturePath("fake-agent-leak.sh");
        var cleanScript = FixturePath("fake-agent-clean-init.sh");
        Assert.Contains("\"other\"", File.ReadAllText(leakScript));
        Assert.Contains("\"Bash\"", File.ReadAllText(leakScript));
        Assert.Contains("mcp__lurp__lurp_context", File.ReadAllText(cleanScript));

        var leakOut = Path.Combine(TestDir, "leak");
        Directory.CreateDirectory(leakOut);
        var leak = await EvalAgentRunner.RunAsync(FakeRequest(leakOut), new EvalAgentLaunch
        {
            FileName = "/bin/bash",
            Arguments = [leakScript],
            WorkingDirectory = TestDir
        });
        Assert.Equal("isolation_error", leak.StopReason);
        Assert.Equal("unexpected tools: [Bash]; unexpected MCP servers: [other]", leak.Error);

        var cleanOut = Path.Combine(TestDir, "clean");
        Directory.CreateDirectory(cleanOut);
        var clean = await EvalAgentRunner.RunAsync(FakeRequest(cleanOut), new EvalAgentLaunch
        {
            FileName = "/bin/bash",
            Arguments = [cleanScript],
            WorkingDirectory = TestDir
        });
        Assert.Equal("completed", clean.StopReason);
    }

    [Fact]
    public async Task UsageLimitIsLeftOutOfTheReport()
    {
        var script = FixturePath("fake-agent-usage-limit.sh");
        Assert.Contains("usage limit", File.ReadAllText(script));
        var outDirectory = Path.Combine(TestDir, "limit");
        Directory.CreateDirectory(outDirectory);
        var metadata = await EvalAgentRunner.RunAsync(FakeRequest(outDirectory), new EvalAgentLaunch
        {
            FileName = "/bin/bash",
            Arguments = [script],
            WorkingDirectory = TestDir
        });
        Assert.Equal("usage_limit", metadata.StopReason);
        var score = EvalScorer.Score(EvalTaskFile.Load(FixturePath("task.json")).Task("T-SCORE"), metadata.RunDirectory);
        Assert.True(score.NoAnswer);
        Assert.Equal("usage_limit", score.NoAnswerReason);

        var reportPath = Path.Combine(TestDir, "limit-report.md");
        Assert.Equal(0, await EvalReporter.RunCommandAsync(["--runs", outDirectory, "--out", reportPath]));
        var report = File.ReadAllText(reportPath);
        Assert.Contains("No runs found.", report);
        Assert.Contains("## Runs to re-run", report);
        Assert.Contains($"- {Path.GetFileName(metadata.RunDirectory)}: usage_limit", report);
    }

    private static EvalRunRequest FakeRequest(string outDirectory) => new()
    {
        TasksPath = FixturePath("task.json"),
        TaskId = "T-SCORE",
        Arm = EvalArm.A,
        Agent = "claude",
        Model = "fake",
        Repeat = 1,
        OutPath = outDirectory
    };

    [Fact]
    public async Task ProbeSizeError()
    {
        var files = new Dictionary<string, string>
        {
            ["Anchor.cs"] =
                "namespace Eval;\npublic static class Anchor\n{\n    public static void Target() { }\n    public static void Caller() => Target();\n}\n"
        };
        var snapshotId = await IndexFullAsync("EvalFixture", files);
        var anchorId = ResolveSymbolId(snapshotId, "global::Eval.Anchor.Target");
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        var lurpDll = Path.Combine(root, "src", "bin", "Release", "net10.0", "Lurp.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        Assert.True(File.Exists(lurpDll), $"missing {lurpDll}");
        var taskFile = Path.Combine(TestDir, "probe-task.json");
        var taskJson = JsonSerializer.Serialize(new
        {
            pin = "test",
            tasks = Array.Empty<object>(),
            probes = new object[]
            {
                new { id = "large-group-table", kind = "large_group_table", anchor_ids = new[] { anchorId }, evidence = new[] { new { path = "src/EvalFixture/Anchor.cs", line = 4 } } },
                new { id = "budget-too-small", kind = "budget_too_small", anchor_ids = new[] { anchorId }, evidence = new[] { new { path = "src/EvalFixture/Anchor.cs", line = 4 } } }
            }
        }, EvalJson.Indented);
        File.WriteAllText(taskFile, taskJson);
        var outDirectory = Path.Combine(TestDir, "probe-out");
        var result = TestProcess.Run("dotnet",
            [evalDll, "probe", "--tasks", taskFile, "--lurp", lurpDll, "--index", TestDir, "--out", outDirectory],
            TimeSpan.FromMinutes(3));
        Assert.True(result.ExitCode == 0, $"probe failed: {result.Stdout}\n{result.Stderr}");
        var probePath = Path.Combine(outDirectory, "probe.json");
        Assert.True(File.Exists(probePath));
        using var probeDocument = JsonDocument.Parse(File.ReadAllText(probePath));
        var arms = probeDocument.RootElement.GetProperty("arms").EnumerateArray().ToDictionary(a => a.GetProperty("arm").GetString()!);
        Assert.Equal(3, arms.Count);
        foreach (var (arm, args, smallArgs) in new[]
                 {
                     ("A", new Dictionary<string, object?> { ["symbol"] = anchorId }, new Dictionary<string, object?> { ["symbol"] = anchorId, ["content_budget"] = 1 }),
                     ("B", new Dictionary<string, object?> { ["symbol"] = anchorId, ["direction"] = "upstream", ["max_depth"] = 1 }, new Dictionary<string, object?> { ["symbol"] = anchorId, ["direction"] = "upstream", ["max_depth"] = 1 }),
                     ("C", new Dictionary<string, object?> { ["symbol"] = anchorId, ["direction"] = "incoming", ["group_by"] = new[] { "project" } }, new Dictionary<string, object?> { ["symbol"] = anchorId, ["direction"] = "incoming", ["group_by"] = new[] { "project" } })
                 })
        {
            var defaultText = await CallToolTextAsync(lurpDll, TestDir, arm == "A" ? "lurp_context" : arm == "B" ? "lurp_impact" : "lurp_query", args);
            var smallText = await CallToolTextAsync(lurpDll, TestDir, arm == "A" ? "lurp_context" : arm == "B" ? "lurp_impact" : "lurp_query", smallArgs);
            var expectedDefaultBase = BytesWithoutTimestamp(defaultText);
            var expectedActualBase = BytesWithoutTimestamp(smallText);
            Assert.True(expectedDefaultBase > 100, $"default reply for arm {arm} is too small: {expectedDefaultBase}");
            var entry = arms[arm];
            Assert.True(entry.GetProperty("coverage_fields_present").GetBoolean(), $"coverage fields missing for arm {arm}");
            var defaultBytes = entry.GetProperty("compact_bytes").GetInt32();
            Assert.True(defaultBytes - expectedDefaultBase is >= 20 and <= 28, $"arm {arm}: default bytes {defaultBytes} outside timestamp range around {expectedDefaultBase}");
            Assert.True(entry.GetProperty("small_is_error").GetBoolean(), $"small budget did not error for arm {arm}");
            var message = entry.GetProperty("small_error_message").GetString() ?? "";
            Assert.Contains("UTF-8 bytes", message);
            Assert.Contains("ceiling", message);
            var actualBytes = entry.GetProperty("actual_bytes").GetInt32();
            Assert.True(actualBytes - expectedActualBase is >= 20 and <= 28, $"arm {arm}: small actual {actualBytes} outside timestamp range around {expectedActualBase}");
            Assert.Equal(1, entry.GetProperty("allowed_bytes").GetInt32());
        }
    }

    private static int BytesWithoutTimestamp(string text)
    {
        using var document = JsonDocument.Parse(text);
        var timestamp = document.RootElement.GetProperty("freshness").GetProperty("checked_at_utc").GetString() ?? "";
        return Encoding.UTF8.GetByteCount(text) - Encoding.UTF8.GetByteCount(timestamp);
    }

    private static async Task<string> CallToolTextAsync(string lurpDll, string indexDirectory, string tool, Dictionary<string, object?> arguments)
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
        psi.ArgumentList.Add(lurpDll);
        psi.ArgumentList.Add("--mode=serve");
        psi.ArgumentList.Add($"--output-dir={indexDirectory}");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start lurp serve");
        var stderr = process.StandardError.ReadToEndAsync();
        var client = new McpStdioClient(process);
        await client.InitializeAsync("eval-test");
        var response = await client.SendAsync("tools/call", new { name = tool, arguments }, TimeSpan.FromMinutes(2));
        try { process.StandardInput.Close(); } catch (InvalidOperationException) { }
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        _ = stderr;
        if (response.TryGetProperty("error", out var error))
            throw new InvalidOperationException("tool error: " + error);
        var result = response.GetProperty("result");
        var text = result.GetProperty("content")[0].GetProperty("text").GetString() ?? "";
        Assert.False(string.IsNullOrEmpty(text));
        return text;
    }
}
