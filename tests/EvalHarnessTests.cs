using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Eval;
using Lurp.Parity.Shared;
using Lurp.Workspace;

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
    public void RelativeRunPathChecksEdits()
    {
        var task = SyntheticEditTask("failing_test", "Sample.Tests.SampleTests.Passes");
        var baseDirectory = Path.Combine(TestDir, "relative-base");
        var runDirectory = Path.Combine(baseDirectory, "runs", "relative-run");
        WriteEditTree(Path.Combine(runDirectory, "tree", "eNote"), "eNote.Tests/Lib.cs",
            "namespace Sample;\npublic class Lib { public int Value() => 1; }\n");
        File.WriteAllText(Path.Combine(runDirectory, "run.json"),
            JsonSerializer.Serialize(new EvalRunMetadata { TaskId = task.Id, StopReason = "completed" }, EvalJson.SnakeCase()));
        var taskFile = Path.Combine(TestDir, "relative-task.json");
        File.WriteAllText(taskFile, JsonSerializer.Serialize(new EvalTaskFile { Tasks = [task] }, EvalJson.SnakeCase()));
        var evalDll = typeof(EvalScorer).Assembly.Location;
        var result = TestProcess.Run("dotnet", [evalDll, "score", "--tasks", taskFile, "--run", "runs/relative-run"],
            TimeSpan.FromMinutes(5), workingDirectory: baseDirectory);
        Assert.True(result.ExitCode == 0, $"score failed: {result.Stdout}\n{result.Stderr}");
        var score = JsonSerializer.Deserialize<EvalScore>(result.Stdout, EvalJson.SnakeCase())!;
        Assert.True(score.PassingEdits, $"expected passing edits for relative run path; detail: {score.PassingEditsDetail}");
    }

    [Fact]
    public void FailingBuildRecordsPassingEditsDetail()
    {
        var task = SyntheticEditTask("failing_test", "Sample.Tests.SampleTests.Passes");
        var runDirectory = Path.Combine(TestDir, "broken-run");
        WriteEditTree(Path.Combine(runDirectory, "tree", "eNote"), "eNote.Tests/Lib.cs",
            "namespace Sample;\npublic class Lib { public int Value() => MissingSymbol; }\n");
        var score = EvalScorer.Score(task, runDirectory, runEditChecks: true);
        Assert.False(score.PassingEdits);
        Assert.NotNull(score.PassingEditsDetail);
        Assert.Contains("build failed", score.PassingEditsDetail);
    }

    [Fact]
    public void ZeroMatchedTestsFailEditCheck()
    {
        var task = SyntheticEditTask("failing_test", "Sample.Tests.SampleTests.DoesNotExist");
        var runDirectory = Path.Combine(TestDir, "zero-match-run");
        WriteEditTree(Path.Combine(runDirectory, "tree", "eNote"), "eNote.Tests/Lib.cs",
            "namespace Sample;\npublic class Lib { public int Value() => 1; }\n");
        var score = EvalScorer.Score(task, runDirectory, runEditChecks: true);
        Assert.False(score.PassingEdits);
        Assert.NotNull(score.PassingEditsDetail);
        Assert.Contains("no test matched", score.PassingEditsDetail);
    }

    [Fact]
    public void InterfaceEditRequiresAddedParameter()
    {
        var task = SyntheticEditTask("interface_edit", "Sample.Tests.SampleTests.Passes",
            new EvalEdit { Path = "IThing.cs", Find = "int Get();", Replace = "int Get(bool required = true);" });
        var runDirectory = Path.Combine(TestDir, "interface-run");
        var treeRoot = Path.Combine(runDirectory, "tree", "eNote");
        var file = WriteEditTree(treeRoot, "IThing.cs",
            "namespace Sample;\npublic interface IThing\n{\n    int Get();\n}\n");
        var unchanged = EvalScorer.Score(task, runDirectory, runEditChecks: true);
        Assert.False(unchanged.PassingEdits);
        Assert.Contains("interface declaration was not changed", unchanged.PassingEditsDetail);
        File.WriteAllText(file, "namespace Sample;\npublic interface IThing\n{\n    int Get(bool required = true);\n}\n");
        var changed = EvalScorer.Score(task, runDirectory, runEditChecks: true);
        Assert.True(changed.PassingEdits, $"detail: {changed.PassingEditsDetail}");
        Assert.Null(changed.PassingEditsDetail);
    }

    [Fact]
    public void InterfaceGuardIgnoresCommentsInFind()
    {
        var task = SyntheticEditTask("interface_edit", "Sample.Tests.SampleTests.Passes",
            new EvalEdit { Path = "Sample.cs", Find = "// note\n    int Get();", Replace = "// note\n    int Get(bool required = true);" });
        var runDirectory = Path.Combine(TestDir, "interface-comment-run");
        var treeRoot = Path.Combine(runDirectory, "tree", "eNote");
        WriteEditTree(treeRoot, "Sample.cs",
            "namespace Sample;\npublic interface IThing\n{\n    // note\n    int Get();\n}\n");
        var unchanged = EvalScorer.Score(task, runDirectory, runEditChecks: true);
        Assert.False(unchanged.PassingEdits);
        Assert.Contains("interface declaration was not changed in Sample.cs", unchanged.PassingEditsDetail);
    }

    private static EvalTask SyntheticEditTask(string kind, string namedTest, EvalEdit? referenceEdit = null) => new()
    {
        Id = "T-EDIT",
        Kind = kind,
        Prompt = "p",
        Truth = ["A"],
        AnchorSqlResult = JsonSerializer.SerializeToElement(Array.Empty<object>()),
        NamedTests = [namedTest],
        Solution = "eNote.slnx",
        TestProject = "eNote.Tests/eNote.Tests.csproj",
        ReferenceFix = new EvalSetup
        {
            Kind = kind == "interface_edit" ? "signature_change" : "fix",
            Edits = referenceEdit is null ? [] : [referenceEdit]
        }
    };

    private static string WriteEditTree(string treeRoot, string sourceFile, string sourceText)
    {
        Directory.CreateDirectory(treeRoot);
        File.WriteAllText(Path.Combine(treeRoot, "eNote.slnx"),
            "<Solution>\n  <Folder Name=\"/eNote.Tests/\">\n    <Project Path=\"eNote.Tests/eNote.Tests.csproj\" />\n  </Folder>\n</Solution>\n");
        var testRoot = Path.Combine(treeRoot, "eNote.Tests");
        Directory.CreateDirectory(testRoot);
        File.WriteAllText(Path.Combine(testRoot, "eNote.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net10.0</TargetFramework>\n" +
            "    <ImplicitUsings>enable</ImplicitUsings>\n" +
            "    <Nullable>enable</Nullable>\n" +
            "    <IsPackable>false</IsPackable>\n" +
            "    <IsTestProject>true</IsTestProject>\n" +
            "  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            "    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.8.1\" />\n" +
            "    <PackageReference Include=\"xunit\" Version=\"2.9.3\" />\n" +
            "    <PackageReference Include=\"xunit.runner.visualstudio\" Version=\"3.1.5\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n");
        File.WriteAllText(Path.Combine(testRoot, "SampleTests.cs"),
            "using Xunit;\nnamespace Sample.Tests;\npublic class SampleTests\n{\n    [Fact]\n    public void Passes() { Assert.Equal(1, 1); }\n}\n");
        var sourcePath = Path.Combine(treeRoot, sourceFile);
        var sourceParent = Path.GetDirectoryName(sourcePath);
        if (!string.IsNullOrEmpty(sourceParent))
            Directory.CreateDirectory(sourceParent);
        File.WriteAllText(sourcePath, sourceText);
        return sourcePath;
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
        var evidenceFailures = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => line.StartsWith("FAIL", StringComparison.Ordinal) && line.Contains("evidence", StringComparison.Ordinal)).ToList();
        var failure = Assert.Single(evidenceFailures);
        Assert.StartsWith("FAIL task-0: evidence does not match source", failure, StringComparison.Ordinal);
        for (var index = 0; index < kinds.Length; index++)
            Assert.Contains($"PASS task-{index}: anchors present (1)", result.Stdout, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task BudgetStops()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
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

    [SkippableFact]
    public async Task BudgetTrackerDeduplicatesClaudeStreamedMessages()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
        var script = Path.Combine(TestDir, "fake-agent-duplicate-claude.sh");
        File.WriteAllText(script,
            "#!/usr/bin/env bash\n" +
            "for i in $(seq 1 45); do\n" +
            "  printf '%s\\n' '{\"type\":\"assistant\",\"message\":{\"id\":\"same\",\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":600000,\"cache_creation_input_tokens\":0,\"cache_read_input_tokens\":0,\"output_tokens\":1}}}'\n" +
            "done\n");
        var outDirectory = Path.Combine(TestDir, "duplicate-claude");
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
        Assert.Equal("completed", metadata.StopReason);
        Assert.Equal(1, metadata.Turns);
        Assert.Equal(600000, metadata.InputTokens);
        Assert.Equal(1, metadata.OutputTokens);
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

    [Fact]
    public void ClaudeStreamedAssistantEventsDeduplicateUsageByMessageId()
    {
        var lines = new[]
        {
            "{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Read\",\"input\":{\"file_path\":\"a.cs\"}}],\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":10,\"output_tokens\":4}}}",
            "{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Edit\",\"input\":{}}],\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":10,\"output_tokens\":7}}}",
            "{\"type\":\"assistant\",\"message\":{\"id\":\"m2\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"done\"}],\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":50,\"cache_read_input_tokens\":20,\"output_tokens\":3}}}"
        };
        var summary = EvalEventParser.ParseClaude(lines);
        Assert.Equal(2, summary.Turns);
        Assert.Equal(4, summary.Usage.Input);
        Assert.Equal(150, summary.Usage.CacheCreation);
        Assert.Equal(30, summary.Usage.CacheRead);
        Assert.Equal(10, summary.Usage.Output);
        Assert.Equal(2, summary.ToolCalls.Count);
        Assert.Single(summary.FilesRead);
        Assert.Equal("done", summary.FinalMessage);
    }

    [Fact]
    public void ClaudeResultUsageOverridesAssistantUsage()
    {
        var lines = new[]
        {
            "{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"partial\"}],\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":10,\"output_tokens\":4}}}",
            "{\"type\":\"result\",\"subtype\":\"success\",\"num_turns\":3,\"usage\":{\"input_tokens\":6,\"cache_creation_input_tokens\":300,\"cache_read_input_tokens\":30,\"output_tokens\":25},\"result\":\"ready\"}"
        };
        var summary = EvalEventParser.ParseClaude(lines);
        Assert.Equal(3, summary.Turns);
        Assert.Equal(6, summary.Usage.Input);
        Assert.Equal(300, summary.Usage.CacheCreation);
        Assert.Equal(30, summary.Usage.CacheRead);
        Assert.Equal(25, summary.Usage.Output);
        Assert.Equal("ready", summary.FinalMessage);
    }

    private static void AssertUsage(EvalEventSummary summary, JsonElement expected)
    {
        Assert.Equal(expected.GetProperty("turns").GetInt32(), summary.Turns);
        Assert.Equal(expected.GetProperty("input").GetInt64(), summary.Usage.Input);
        Assert.Equal(expected.GetProperty("cache_creation").GetInt64(), summary.Usage.CacheCreation);
        Assert.Equal(expected.GetProperty("cache_read").GetInt64(), summary.Usage.CacheRead);
        Assert.Equal(expected.GetProperty("output").GetInt64(), summary.Usage.Output);
    }

    [SkippableFact]
    public async Task NoKeyInLogs()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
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

    [SkippableFact]
    public async Task ClaudeIsolationCheck()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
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

    [SkippableFact]
    public async Task UsageLimitIsLeftOutOfTheReport()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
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

    [SkippableFact]
    public async Task RealLaunch_ClaudeConfigIsAccepted()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var run = await RunRealLaunchAsync("claude", "fake", "connect");
        Assert.True(run.Metadata.StopReason == "completed", $"stop {run.Metadata.StopReason}: {run.Metadata.Error}\n{run.Stderr}");
        Assert.Equal(["lurp_query", "lurp_refresh", "lurp_status"], ListedTools(run.RunDirectory));
    }

    [SkippableFact]
    public async Task RealLaunch_PiConfigIsAccepted()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var run = await RunRealLaunchAsync("pi", "deepseek/fake", "connect");
        Assert.True(run.Metadata.StopReason == "completed", $"stop {run.Metadata.StopReason}: {run.Metadata.Error}\n{run.Stderr}");
        Assert.Equal(["lurp_query", "lurp_refresh", "lurp_status"], ListedTools(run.RunDirectory));
        Assert.True(File.Exists(Path.Combine(run.RunDirectory, "agent", "mcp.json")));
        foreach (var file in Directory.EnumerateFiles(run.RunDirectory, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(run.Marker, File.ReadAllText(file), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task RealLaunch_NoLurpConnectionIsIsolationError()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var run = await RunRealLaunchAsync("claude", "fake", "noconnect");
        Assert.Contains("\"type\": \"result\"", File.ReadAllText(Path.Combine(run.RunDirectory, "events.jsonl")));
        Assert.Empty(ListedTools(run.RunDirectory));
        Assert.True(run.Metadata.StopReason == "isolation_error", $"stop {run.Metadata.StopReason}: {run.Metadata.Error}");
        Assert.Equal("agent never listed Lurp tools", run.Metadata.Error);
    }

    [SkippableFact]
    public async Task RealLaunch_PiCodemodeToolIsIsolationError()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var run = await RunRealLaunchAsync("pi", "deepseek/fake", "codemode");
        Assert.Contains("\"toolName\": \"codemode\"", File.ReadAllText(Path.Combine(run.RunDirectory, "events.jsonl")));
        Assert.True(run.Metadata.StopReason == "isolation_error", $"stop {run.Metadata.StopReason}: {run.Metadata.Error}");
        Assert.Equal("unexpected tools: [codemode]", run.Metadata.Error);
    }

    [SkippableFact]
    public async Task RealLaunch_ClaudeWithoutLurpToolsIsIsolationError()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        Assert.Contains("\"type\": \"assistant\"", File.ReadAllText(FixturePath("fake-agent-real.py")));
        var run = await RunRealLaunchAsync("claude", "fake", "notools");
        Assert.Contains("\"subtype\": \"init\"", File.ReadAllText(Path.Combine(run.RunDirectory, "events.jsonl")));
        Assert.True(run.Metadata.StopReason == "isolation_error", $"stop {run.Metadata.StopReason}: {run.Metadata.Error}");
        Assert.Equal("missing tools: [mcp__lurp__lurp_status, mcp__lurp__lurp_refresh, mcp__lurp__lurp_query]", run.Metadata.Error);
        Assert.Equal(0, run.Metadata.Turns);
    }

    [SkippableFact]
    public async Task RealLaunch_PiWithoutLurpToolsIsIsolationError()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var run = await RunRealLaunchAsync("pi", "deepseek/fake", "notools");
        Assert.Contains("\"toolsAdded\"", File.ReadAllText(Path.Combine(run.RunDirectory, "events.jsonl")));
        Assert.True(run.Metadata.StopReason == "isolation_error", $"stop {run.Metadata.StopReason}: {run.Metadata.Error}");
        Assert.Equal("missing tools: [mcp__lurp__lurp_status, mcp__lurp__lurp_refresh, mcp__lurp__lurp_query]", run.Metadata.Error);
        Assert.Equal(0, run.Metadata.Turns);
    }

    [Fact]
    public void MeasurementsPairStringProxyIds()
    {
        var runDirectory = Path.Combine(TestDir, "string-ids");
        Directory.CreateDirectory(runDirectory);
        File.WriteAllLines(Path.Combine(runDirectory, "proxy.jsonl"),
        [
            "{\"direction\":\"client\",\"timestamp_ms\":100,\"raw_bytes\":10,\"message\":{\"jsonrpc\":\"2.0\",\"id\":\"list-1\",\"method\":\"tools/list\",\"params\":{}}}",
            "{\"direction\":\"server\",\"timestamp_ms\":110,\"raw_bytes\":40,\"message\":{\"jsonrpc\":\"2.0\",\"id\":\"list-1\",\"result\":{\"tools\":[]}}}",
            "{\"direction\":\"client\",\"timestamp_ms\":200,\"raw_bytes\":12,\"message\":{\"jsonrpc\":\"2.0\",\"id\":\"call-2\",\"method\":\"tools/call\",\"params\":{\"name\":\"lurp_context\",\"arguments\":{}}}}",
            "{\"direction\":\"server\",\"timestamp_ms\":260,\"raw_bytes\":80,\"content_text_bytes\":20,\"structured_content_bytes\":10,\"message\":{\"jsonrpc\":\"2.0\",\"id\":\"call-2\",\"result\":{\"content\":[]}}}"
        ]);
        var measurements = EvalMeasurements.Compute(new EvalTask(), runDirectory);
        Assert.Equal(1, measurements.ToolCalls);
        Assert.Equal(40, measurements.ToolsListRawBytes);
        Assert.Equal(22, measurements.RawJsonRpcClientBytes);
        Assert.Equal(80, measurements.RawJsonRpcServerBytes);
        Assert.Equal(20, measurements.ContentTextBytes);
        Assert.Equal(10, measurements.StructuredContentBytes);
        Assert.Equal(60, measurements.ToolLatencyP95Ms);
    }

    [SkippableFact]
    public async Task RunRebindsCopiedIndexWorkspaceToTree()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var input = Path.Combine(TestDir, "input");
        IntegrationTestBase.WriteSolution(input, "InputFixture", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace InputFixture;\npublic static class Anchor\n{\n    public static void Target() { }\n}\n"
        });
        var sharedIndex = Path.Combine(TestDir, "shared-index");
        Directory.CreateDirectory(sharedIndex);
        using (var store = OpenStore(Path.Combine(sharedIndex, "index.db")))
            await IndexRunner.RunAsync(store, Path.Combine(input, "Test.slnx"), [], "full", false, null, false, false, CancellationToken.None);
        using (var source = TestDatabase.Open(Path.Combine(sharedIndex, "index.db")))
        {
            using var command = source.CreateCommand();
            command.CommandText = "SELECT git_root FROM workspaces;";
            Assert.Equal(PathNormalizer.ToForwardSlash(input), command.ExecuteScalar() as string);
        }

        var bin = Path.Combine(TestDir, "bin");
        Directory.CreateDirectory(bin);
        var fake = FixturePath("fake-agent-real.py");
        var shim = Path.Combine(bin, "claude");
        File.WriteAllText(shim, $"#!/usr/bin/env bash\nexec python3 -I '{fake}' claude \"$@\"\n");
        Assert.Equal(0, TestProcess.Run("chmod", ["755", shim], TimeSpan.FromSeconds(10)).ExitCode);
        var output = Path.Combine(TestDir, "out");
        Directory.CreateDirectory(output);
        var evalDll = typeof(EvalScorer).Assembly.Location;
        var lurpDll = typeof(Lurp.Program).Assembly.Location;
        var path = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        var result = TestProcess.Run("dotnet",
        [
            evalDll, "run", "--tasks", FixturePath("task.json"), "--task", "T-SCORE", "--arm", "C", "--agent", "claude",
            "--model", "fake", "--repeat", "1", "--lurp", lurpDll, "--input", input, "--index", sharedIndex, "--out", output
        ], TimeSpan.FromMinutes(3), new Dictionary<string, string>
        {
            ["PATH"] = path,
            ["FAKE_EVAL_MODE"] = "connect"
        }, ["MCP_TOOL_TIMEOUT"]);
        var runDirectory = Assert.Single(Directory.GetDirectories(output));
        var metadata = EvalRunMetadata.Read(runDirectory);
        Assert.True(metadata.StopReason == "completed", $"stop {metadata.StopReason}: {metadata.Error}\n{result.Stdout}\n{result.Stderr}");

        var expectedRoot = PathNormalizer.ToForwardSlash(Path.Combine(runDirectory, "tree"));
        var expectedSolution = PathNormalizer.ToForwardSlash(Path.Combine(runDirectory, "tree", "Test.slnx"));
        using var connection = TestDatabase.Open(Path.Combine(runDirectory, "index", "index.db"));
        string workspaceId;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT workspace_id, git_root, solution_path FROM workspaces;";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            workspaceId = reader.GetString(0);
            Assert.Equal(expectedRoot, reader.GetString(1));
            Assert.Equal(expectedSolution, reader.GetString(2));
            Assert.DoesNotContain(PathNormalizer.ToForwardSlash(input), workspaceId, StringComparison.Ordinal);
            Assert.False(reader.Read());
        }
        Assert.Equal(WorkspaceId.Create(Path.Combine(runDirectory, "tree"), Path.Combine(runDirectory, "tree", "Test.slnx")).Value, workspaceId);
        using (var snapshotCommand = connection.CreateCommand())
        {
            snapshotCommand.CommandText = "SELECT DISTINCT workspace_id FROM snapshots;";
            Assert.Equal(workspaceId, snapshotCommand.ExecuteScalar() as string);
        }

        var status = TestProcess.Run("dotnet",
            [lurpDll, "--mode=status", "--json", $"--output-dir={Path.Combine(runDirectory, "index")}"],
            TimeSpan.FromSeconds(30));
        Assert.True(status.ExitCode == 0, $"status failed: {status.Stdout}\n{status.Stderr}");
        Assert.DoesNotContain(PathNormalizer.ToForwardSlash(input), status.Stdout, StringComparison.Ordinal);
        Assert.Contains(expectedRoot, status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProxyEchoesStringIds()
    {
        await IndexFullAsync("EvalProxyIds", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Eval;\npublic static class Anchor\n{\n    public static void Target() { }\n}\n"
        });
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        var lurpDll = Path.Combine(root, "src", "bin", "Release", "net10.0", "Lurp.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        Assert.True(File.Exists(Path.Combine(TestDir, "index.db")));
        var logPath = Path.Combine(TestDir, "proxy-ids.jsonl");
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in new[] { evalDll, "proxy", "--log", logPath, "--arm", "C", "--", "dotnet", lurpDll, "--mode=serve", $"--output-dir={TestDir}" })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var requests = new[]
        {
            "{\"jsonrpc\":\"2.0\",\"id\":\"init-a\",\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":\"list-b\",\"method\":\"tools/list\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"id\":\"call-c\",\"method\":\"tools/call\",\"params\":{\"name\":\"lurp_context\",\"arguments\":{}}}"
        };
        var replies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var reader = Task.Run(async () =>
        {
            while (replies.Count < 3 && await process.StandardOutput.ReadLineAsync() is { } line)
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    replies[id.GetString()!] = document.RootElement.Clone();
            }
        });
        foreach (var request in requests)
        {
            await process.StandardInput.WriteLineAsync(request);
            await process.StandardInput.FlushAsync();
        }
        var finished = await Task.WhenAny(reader, Task.Delay(TimeSpan.FromMinutes(1)));
        process.StandardInput.Close();
        if (!process.WaitForExit(15000))
            process.Kill(entireProcessTree: true);
        Assert.True(finished == reader, $"replies {string.Join(",", replies.Keys)}; stderr {await stderr}");
        Assert.True(replies["init-a"].TryGetProperty("result", out _));
        var tools = replies["list-b"].GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(static tool => tool.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["lurp_query", "lurp_refresh", "lurp_status"], tools);
        Assert.Equal(-32601, replies["call-c"].GetProperty("error").GetProperty("code").GetInt32());
    }

    private sealed record RealLaunchRun(EvalRunMetadata Metadata, string RunDirectory, string Marker, string Stderr);

    private async Task<RealLaunchRun> RunRealLaunchAsync(string agent, string model, string mode)
    {
        var root = TestRepoRoot.Find();
        var evalDll = Path.Combine(root, "scripts", "eval", "bin", "Release", "net10.0", "eval.dll");
        var lurpDll = Path.Combine(root, "src", "bin", "Release", "net10.0", "Lurp.dll");
        Assert.True(File.Exists(evalDll), $"missing {evalDll}");
        Assert.True(File.Exists(lurpDll), $"missing {lurpDll}");
        var fake = FixturePath("fake-agent-real.py");
        Assert.Contains("mcpServers", File.ReadAllText(fake));

        var bin = Path.Combine(TestDir, "bin");
        Directory.CreateDirectory(bin);
        foreach (var name in new[] { "claude", "pi" })
        {
            var shim = Path.Combine(bin, name);
            File.WriteAllText(shim, $"#!/usr/bin/env bash\nexec python3 -I '{fake}' {name} \"$@\"\n");
            Assert.Equal(0, TestProcess.Run("chmod", ["755", shim], TimeSpan.FromSeconds(10)).ExitCode);
        }
        var input = Path.Combine(TestDir, "input");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "README.txt"), "fixture\n");
        await IndexFullAsync("EvalLaunch", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Eval;\npublic static class Anchor\n{\n    public static void Target() { }\n}\n"
        });
        var index = Path.Combine(TestDir, "index");
        Directory.CreateDirectory(index);
        foreach (var file in Directory.EnumerateFiles(TestDir, "index.db*"))
            File.Copy(file, Path.Combine(index, Path.GetFileName(file)));
        Assert.True(File.Exists(Path.Combine(index, "index.db")));
        var output = Path.Combine(TestDir, $"out-{agent}-{mode}");
        Directory.CreateDirectory(output);
        var marker = "EvalRealLaunch_" + Guid.NewGuid().ToString("N");
        var path = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        var which = TestProcess.Run("/bin/sh", ["-c", $"command -v {agent}"], TimeSpan.FromSeconds(10),
            new Dictionary<string, string> { ["PATH"] = path });
        Assert.Equal(Path.Combine(bin, agent), which.Stdout.Trim());

        var result = TestProcess.Run("dotnet",
        [
            evalDll, "run", "--tasks", FixturePath("task.json"), "--task", "T-SCORE", "--arm", "C", "--agent", agent,
            "--model", model, "--repeat", "1", "--lurp", lurpDll, "--input", input, "--index", index, "--out", output
        ], TimeSpan.FromMinutes(3), new Dictionary<string, string>
        {
            ["PATH"] = path,
            ["DEEPSEEK_API_KEY"] = marker,
            ["FAKE_EVAL_MODE"] = mode
        }, ["MCP_TOOL_TIMEOUT", "PI_CODING_AGENT_DIR"]);
        var runDirectory = Assert.Single(Directory.GetDirectories(output));
        return new RealLaunchRun(EvalRunMetadata.Read(runDirectory), runDirectory, marker, result.Stdout + result.Stderr);
    }

    private static List<string> ListedTools(string runDirectory)
    {
        var names = new List<string>();
        var proxyLog = Path.Combine(runDirectory, "proxy.jsonl");
        if (!File.Exists(proxyLog))
            return names;
        foreach (var line in File.ReadLines(proxyLog))
        {
            using var document = JsonDocument.Parse(line);
            var entry = document.RootElement;
            if (entry.GetProperty("direction").GetString() == "server" &&
                entry.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                names.AddRange(tools.EnumerateArray().Select(static tool => tool.GetProperty("name").GetString()!));
        }
        names.Sort(StringComparer.Ordinal);
        return names;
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
        foreach (var arm in new[] { "A", "B", "C" })
        {
            using var defaultResponse = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDirectory, $"{arm}-default.json")));
            using var smallResponse = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDirectory, $"{arm}-small.json")));
            var defaultText = defaultResponse.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            var smallMessage = SmallErrorText(smallResponse.RootElement);
            var (reportedActual, reportedAllowed) = ErrorReportedBytes(smallMessage);
            var entry = arms[arm];
            Assert.True(entry.GetProperty("coverage_fields_present").GetBoolean(), $"coverage fields missing for arm {arm}");
            var defaultBytes = entry.GetProperty("compact_bytes").GetInt32();
            Assert.True(defaultBytes > 100, $"default reply for arm {arm} is too small: {defaultBytes}");
            Assert.Equal(Encoding.UTF8.GetByteCount(defaultText), defaultBytes);
            Assert.True(entry.GetProperty("tokens").GetInt64() > 0, $"arm {arm}: token count was not computed");
            Assert.True(entry.GetProperty("small_is_error").GetBoolean(), $"small budget did not error for arm {arm}");
            var message = entry.GetProperty("small_error_message").GetString() ?? "";
            Assert.Equal(smallMessage, message);
            Assert.Contains("UTF-8 bytes", message);
            Assert.Contains("ceiling", message);
            Assert.Equal(1, reportedAllowed);
            Assert.True(reportedActual > 1, $"arm {arm}: reported payload size {reportedActual} is not over the ceiling");
            Assert.Equal(reportedActual, entry.GetProperty("actual_bytes").GetInt32());
            Assert.Equal(reportedAllowed, entry.GetProperty("allowed_bytes").GetInt32());
        }
    }

    private static string SmallErrorText(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            return error.GetProperty("message").GetString()!;
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean(), response.GetRawText());
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    [SkippableFact]
    public async Task UsageLimitStopsBeforeLaterEvents()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/bash.");
        var script = Path.Combine(TestDir, "usage-limit-then-budget.sh");
        var lines = new StringBuilder();
        lines.AppendLine("#!/usr/bin/env bash");
        lines.AppendLine("printf '%s\\n' '{\"type\":\"system\",\"subtype\":\"init\",\"tools\":[\"Read\",\"Edit\",\"mcp__lurp__lurp_status\",\"mcp__lurp__lurp_refresh\",\"mcp__lurp__lurp_context\"],\"mcp_servers\":[{\"name\":\"lurp\",\"status\":\"connected\"}]}'");
        lines.AppendLine("printf '%s\\n' '{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"rejected\"}}'");
        lines.AppendLine("for i in $(seq 1 45); do printf '%s\\n' '{\"type\":\"assistant\",\"message\":{\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":1,\"cache_creation_input_tokens\":0,\"cache_read_input_tokens\":0,\"output_tokens\":0}}}'; done");
        File.WriteAllText(script, lines.ToString());
        var outDirectory = Path.Combine(TestDir, "usage-limit-late");
        Directory.CreateDirectory(outDirectory);
        var metadata = await EvalAgentRunner.RunAsync(FakeRequest(outDirectory), new EvalAgentLaunch
        {
            FileName = "/bin/bash",
            Arguments = [script],
            WorkingDirectory = TestDir
        });
        Assert.Equal("usage_limit", metadata.StopReason);
    }

    [Fact]
    public async Task EvidenceRequiresPathBoundaryAndLine()
    {
        var task = new EvalTask
        {
            Id = "T-EVIDENCE",
            Kind = "no_match",
            Truth = ["A"],
            Evidence = [new EvalEvidence { Path = "Fixture/Anchor.cs", Line = 2 }]
        };
        var runDirectory = Path.Combine(TestDir, "evidence-boundary");
        Directory.CreateDirectory(runDirectory);
        File.WriteAllText(Path.Combine(runDirectory, "final.txt"),
            "```\n{\"answer\":[\"A\"],\"evidence\":[{\"path\":\"Anchor.cs\",\"line\":99},{\"path\":\"Fixture/Anchor.cs\",\"line\":2}],\"unknowns\":[],\"absent\":[]}\n```");
        File.WriteAllText(Path.Combine(runDirectory, "proxy.jsonl"),
            "{\"direction\":\"server\",\"timestamp_ms\":1,\"raw_bytes\":1,\"message\":{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"{\\\"document_path\\\":\\\"Fixture/MyAnchor.cs\\\",\\\"start_line\\\":1}\"},{\"type\":\"text\",\"text\":\"{\\\"document_path\\\":\\\"Fixture/Anchor.cs\\\",\\\"start_line\\\":1}\"}]}}}\n");
        var score = EvalScorer.Score(task, runDirectory);
        Assert.Equal(2, score.UnsupportedClaims);
    }

    [Fact]
    public void InterfaceEditCommentDoesNotCount()
    {
        var task = SyntheticEditTask("interface_edit", "Sample.Tests.SampleTests.Passes",
            new EvalEdit { Path = "IThing.cs", Find = "int Get();", Replace = "int Get(bool required = true);" });
        var runDirectory = Path.Combine(TestDir, "interface-comment-run");
        var treeRoot = Path.Combine(runDirectory, "tree", "eNote");
        WriteEditTree(treeRoot, "IThing.cs",
            "namespace Sample;\npublic interface IThing\n{\n    // int Get(bool required = true);\n    int Other();\n}\n");
        var score = EvalScorer.Score(task, runDirectory, runEditChecks: true);
        Assert.False(score.PassingEdits);
        Assert.Contains("parameter required was not added", score.PassingEditsDetail);
    }

    [Fact]
    public async Task ReportWithoutScoreRunsEditChecks()
    {
        var task = SyntheticEditTask("failing_test", "Sample.Tests.SampleTests.Passes");
        var runsDirectory = Path.Combine(TestDir, "report-no-score");
        var runDirectory = Path.Combine(runsDirectory, "run-1");
        WriteEditTree(Path.Combine(runDirectory, "tree", "eNote"), "eNote.Tests/Lib.cs",
            "namespace Sample;\npublic class Lib { public int Value() => 1; }\n");
        File.WriteAllText(Path.Combine(runDirectory, "run.json"),
            JsonSerializer.Serialize(new EvalRunMetadata { TaskId = task.Id, Arm = "A", Model = "fake", StopReason = "completed" }, EvalJson.SnakeCase()));
        File.WriteAllText(Path.Combine(runDirectory, "task.json"),
            JsonSerializer.Serialize(task, EvalJson.SnakeCase()));
        var reportPath = Path.Combine(TestDir, "report-no-score.md");
        Assert.Equal(0, await EvalReporter.RunCommandAsync(["--runs", runsDirectory, "--out", reportPath]));
        var lines = File.ReadAllLines(reportPath);
        var header = lines.First(line => line.StartsWith("| Model | Arm | Task |", StringComparison.Ordinal));
        var columns = header.Trim('|').Split('|').Select(static cell => cell.Trim()).ToList();
        var passingIndex = columns.IndexOf("Passing edits");
        Assert.True(passingIndex >= 0, header);
        var row = lines.First(line => line.StartsWith("| fake | A | T-EDIT |", StringComparison.Ordinal));
        var cells = row.Trim('|').Split('|').Select(static cell => cell.Trim()).ToList();
        Assert.Equal("1", cells[passingIndex]);
    }

    [SkippableFact]
    public async Task RunRebindsMultipleWorkspacesWithoutCollision()
    {
        Skip.If(OperatingSystem.IsWindows(), "Test uses POSIX /bin/sh.");
        var input = Path.Combine(TestDir, "multi-input");
        IntegrationTestBase.WriteSolution(input, "InputFixture", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace InputFixture;\npublic static class Anchor\n{\n    public static void Target() { }\n}\n"
        });
        var otherSolution = Path.Combine(input, "Other.slnx");
        File.Copy(Path.Combine(input, "Test.slnx"), otherSolution);
        var sharedIndex = Path.Combine(TestDir, "multi-shared-index");
        Directory.CreateDirectory(sharedIndex);
        using (var store = OpenStore(Path.Combine(sharedIndex, "index.db")))
            await IndexRunner.RunAsync(store, Path.Combine(input, "Test.slnx"), [], "full", false, null, false, false, CancellationToken.None);
        using (var setup = TestDatabase.Open(Path.Combine(sharedIndex, "index.db")))
        {
            using var command = setup.CreateCommand();
            command.CommandText = "INSERT INTO workspaces (workspace_id, git_root, solution_path) VALUES (@id, @root, @sln);";
            command.Parameters.AddWithValue("@id", WorkspaceId.Create(input, otherSolution).Value);
            command.Parameters.AddWithValue("@root", PathNormalizer.NormalizeForStorage(input));
            command.Parameters.AddWithValue("@sln", PathNormalizer.NormalizeForStorage(otherSolution));
            command.ExecuteNonQuery();
        }

        var bin = Path.Combine(TestDir, "multi-bin");
        Directory.CreateDirectory(bin);
        var fake = FixturePath("fake-agent-real.py");
        var shim = Path.Combine(bin, "claude");
        File.WriteAllText(shim, $"#!/usr/bin/env bash\nexec python3 -I '{fake}' claude \"$@\"\n");
        Assert.Equal(0, TestProcess.Run("chmod", ["755", shim], TimeSpan.FromSeconds(10)).ExitCode);
        var output = Path.Combine(TestDir, "multi-out");
        Directory.CreateDirectory(output);
        var evalDll = typeof(EvalScorer).Assembly.Location;
        var lurpDll = typeof(Lurp.Program).Assembly.Location;
        var path = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        var result = TestProcess.Run("dotnet",
        [
            evalDll, "run", "--tasks", FixturePath("task.json"), "--task", "T-SCORE", "--arm", "C", "--agent", "claude",
            "--model", "fake", "--repeat", "1", "--lurp", lurpDll, "--input", input, "--index", sharedIndex, "--out", output
        ], TimeSpan.FromMinutes(3), new Dictionary<string, string>
        {
            ["PATH"] = path,
            ["FAKE_EVAL_MODE"] = "connect"
        }, ["MCP_TOOL_TIMEOUT"]);
        var runDirectory = Assert.Single(Directory.GetDirectories(output));
        var metadata = EvalRunMetadata.Read(runDirectory);
        Assert.True(metadata.StopReason == "completed", $"stop {metadata.StopReason}: {metadata.Error}\n{result.Stdout}\n{result.Stderr}");
        var expectedRoot = PathNormalizer.ToForwardSlash(Path.Combine(runDirectory, "tree"));
        using var connection = TestDatabase.Open(Path.Combine(runDirectory, "index", "index.db"));
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT workspace_id, git_root, solution_path FROM workspaces ORDER BY solution_path;";
        using var reader = query.ExecuteReader();
        var rows = new List<(string Id, string Root, string Solution)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows.Select(static row => row.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(rows, row => Assert.Equal(expectedRoot, row.Root));
        Assert.Contains(rows, row => row.Solution == PathNormalizer.ToForwardSlash(Path.Combine(runDirectory, "tree", "Test.slnx")));
        Assert.Contains(rows, row => row.Solution == PathNormalizer.ToForwardSlash(Path.Combine(runDirectory, "tree", "Other.slnx")));
        Assert.All(rows, row => Assert.DoesNotContain(PathNormalizer.ToForwardSlash(input), row.Id, StringComparison.Ordinal));
    }

    private static (int Actual, int Allowed) ErrorReportedBytes(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"is (\d+) UTF-8 bytes, over the (\d+)-byte ceiling");
        Assert.True(match.Success, text);
        return (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }
}
