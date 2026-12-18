using System.Text.Json;
using Lurp.Parity.Shared;
using Lurp.Tests.Docs;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
///     Audit B2 read-only guarantee: the analyzed tree must be byte-identical
///     before and after the full surface runs. The Phase 5 CallShapes corpus is
///     copied to temp, restored (outside the measured window), hashed, then every
///     CLI mode and every MCP tool runs against it. `LURP_TOOL_PATH` selects the
///     packed tool for CI; otherwise the locally built `Lurp.dll` is used. The
///     allowlist is empty: any added, removed, or changed file fails the test.
/// </summary>
public sealed class TargetTreeIntegrityTests
{
    private static readonly TimeSpan CliTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IndexTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     The default-cache tests must see the cache that <c>--solution=</c>
    ///     selects, not the directory the runner exported for the test process
    ///     (T19).
    /// </summary>
    private static readonly string[] RemoveLurpOutputDir = ["LURP_OUTPUT_DIR"];

    [Fact]
    public async Task CallShapesTree_IsByteIdentical_AfterEveryCliModeAndMcpTool()
    {
        var fixtureRoot = LocateFixtureRoot();
        var testDir = Path.Combine(Path.GetTempPath(), $"lurp-tree-integrity-{Guid.NewGuid():N}");
        var treeRoot = Path.Combine(testDir, "GroundTruth");
        var solutionPath = Path.Combine(treeRoot, "CallShapes", "CallShapes.slnx");
        string? cacheDir = null;
        McpServeProcess? server = null;

        var cliModesRun = new HashSet<string>(StringComparer.Ordinal);

        (int ExitCode, string Stdout, string Stderr) Cli(TimeSpan timeout, params string[] args)
        {
            var result = RunCli(timeout, args);
            Assert.True(result.ExitCode == 0, $"lurp exited {result.ExitCode}:\n{result.Stderr}\n{result.Stdout}");
            cliModesRun.Add(DocExamples.ModeOf(args)!);
            return result;
        }

        try
        {
            CopyTree(fixtureRoot, treeRoot);
            Assert.True(File.Exists(solutionPath), $"Copied fixture solution missing: {solutionPath}");

            // Restore happens before the measured window: obj/ assets are part of
            // the baseline and must not change either, but restore is not Lurp's work.
            TestProcess.RestoreSolution(solutionPath);

            var before = TreeSnapshot.Record(treeRoot);
            cacheDir = LurpCache.ResolveSolutionCacheDir(solutionPath);

            // ── Every CLI mode, all resolving the default output directory from --solution= ──
            var index = Cli(IndexTimeout, "--mode=index", $"--solution={solutionPath}", "--strategy=full");
            var status = Cli(CliTimeout, "--mode=status", $"--solution={solutionPath}", "--output=json");
            using var statusDoc = JsonDocument.Parse(status.Stdout);
            var snapshotId = statusDoc.RootElement.GetProperty("latest_snapshot_id").GetString()!;
            Assert.Contains($"Index complete. Snapshot: {snapshotId}", index.Stdout);

            var find = Cli(CliTimeout, "--mode=find-symbol", "--symbol=CallShapes.App.ShapeCallers.FromQueryLambda",
                $"--solution={solutionPath}", "--output=json", "--quiet");
            using var findDoc = JsonDocument.Parse(find.Stdout);
            var symbolId = findDoc.RootElement.GetProperty("symbol_id").GetString()!;

            Cli(CliTimeout, "--mode=get-source", "--document=App/ShapeCallers.cs", $"--solution={solutionPath}", "--quiet");
            Cli(CliTimeout, "--mode=outline", "--document=App/ShapeCallers.cs", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=get-symbol", $"--symbol={symbolId}", "--view=signature", $"--solution={solutionPath}");
            Cli(CliTimeout, "--mode=search", "--query=FromQueryLambda", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=grep", "--query=FromQueryLambda", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=navigate", "--file=App/ShapeCallers.cs", "--line=21", $"--solution={solutionPath}", "--quiet");
            Cli(CliTimeout, "--mode=impact", $"--symbol={symbolId}", "--direction=upstream", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=query", $"--symbol={symbolId}", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=context", $"--symbol={symbolId}", $"--solution={solutionPath}", "--output=summary", "--quiet");
            Cli(CliTimeout, "--mode=timings", "--json", $"--solution={solutionPath}");
            Cli(CliTimeout, "--mode=diagnostics", "--limit=5", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=dead-candidates", "--limit=5", $"--solution={solutionPath}", "--output=json", "--quiet");

            var annotate = Cli(CliTimeout, "--mode=annotate", $"--symbol={symbolId}", "--annotation-kind=note",
                "--value=tree integrity", $"--solution={solutionPath}");
            using var annotateDoc = JsonDocument.Parse(annotate.Stdout);
            var annotationId = annotateDoc.RootElement.GetProperty("annotation_id").GetInt64();
            // CLI annotate creates the row that MCP lurp_retract_annotation retracts.
            var secondAnnotate = Cli(CliTimeout, "--mode=annotate", $"--symbol={symbolId}", "--annotation-kind=note",
                "--value=tree integrity mcp", $"--solution={solutionPath}");
            using var secondAnnotateDoc = JsonDocument.Parse(secondAnnotate.Stdout);
            var mcpAnnotationId = secondAnnotateDoc.RootElement.GetProperty("annotation_id").GetInt64();

            Cli(CliTimeout, "--mode=get-annotations", $"--symbol={symbolId}", $"--solution={solutionPath}", "--output=json", "--quiet");
            Cli(CliTimeout, "--mode=retract-annotation", $"--annotation-id={annotationId}", $"--solution={solutionPath}");
            Cli(CliTimeout, "--mode=diff", $"--from-snapshot={snapshotId}", $"--to-snapshot={snapshotId}", $"--solution={solutionPath}");
            Cli(CliTimeout, "--mode=pin-snapshot", $"--snapshot={snapshotId}", $"--solution={solutionPath}");
            Cli(CliTimeout, "--mode=pin-snapshot", "--clear", $"--solution={solutionPath}");

            // The default location must have received the database and the redirected
            // MSBuild intermediates; otherwise "no writes in the tree" could pass
            // because nothing ran at all.
            Assert.True(File.Exists(Path.Combine(cacheDir, "index.db")), $"index.db not found in default cache {cacheDir}");
            Assert.True(Directory.EnumerateFiles(Path.Combine(cacheDir, "obj"), "*.cs", SearchOption.AllDirectories).Any(),
                $"no redirected generated sources under {Path.Combine(cacheDir, "obj")}");

            // ── MCP: --mode=serve, all 18 tools (read plus gated write tools) ──
            server = McpServeProcess.Start(
                LurpTool.Argv(["--mode=serve", "--enable-write-tools", $"--solution={solutionPath}"]),
                removeEnvironment: RemoveLurpOutputDir);
            var client = server.Client;
            await client.InitializeAsync("target-tree-integrity");
            cliModesRun.Add("serve");

            var tools = await client.SendAsync("tools/list", new { });
            var toolNames = tools.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(19, toolNames.Count);
            foreach (var expected in new[]
                     {
                         "lurp_context", "lurp_get_source", "lurp_outline", "lurp_navigate", "lurp_find_symbol",
                         "lurp_search", "lurp_grep", "lurp_impact", "lurp_diff", "lurp_get_symbol",
                         "lurp_get_annotations", "lurp_diagnostics", "lurp_status", "lurp_timings",
                         "lurp_refresh", "lurp_dead_candidates", "lurp_query", "lurp_index", "lurp_retract_annotation"
                     })
                Assert.Contains(expected, toolNames);

            await client.CallToolAsync("lurp_status", new { });
            await client.CallToolAsync("lurp_search", new { query = "FromQueryLambda" });
            await client.CallToolAsync("lurp_grep", new { query = "FromQueryLambda" });
            await client.CallToolAsync("lurp_get_source", new { document = "App/ShapeCallers.cs" });
            await client.CallToolAsync("lurp_outline", new { document = "App/ShapeCallers.cs" });
            await client.CallToolAsync("lurp_navigate", new { file = "App/ShapeCallers.cs", line = 21 });
            await client.CallToolAsync("lurp_find_symbol", new { symbol = "CallShapes.App.ShapeCallers.FromQueryLambda" });
            await client.CallToolAsync("lurp_get_symbol", new { symbol = symbolId, view = "summary" });
            await client.CallToolAsync("lurp_impact", new { symbol = symbolId, direction = "upstream" });
            await client.CallToolAsync("lurp_query", new { symbol = symbolId });
            await client.CallToolAsync("lurp_context", new { symbol = symbolId });
            await client.CallToolAsync("lurp_timings", new { });
            await client.CallToolAsync("lurp_diagnostics", new { limit = 5 });
            await client.CallToolAsync("lurp_dead_candidates", new { limit = 5 });
            await client.CallToolAsync("lurp_diff", new { from_snapshot = snapshotId, to_snapshot = snapshotId });
            await client.CallToolAsync("lurp_refresh", new { });
            await client.CallToolAsync("lurp_retract_annotation", new { annotation_id = mcpAnnotationId });

            var started = await client.CallToolAsync("lurp_index", new { strategy = "incremental" });
            using var startedDoc = JsonDocument.Parse(started.GetProperty("content")[0].GetProperty("text").GetString()!);
            var operationId = startedDoc.RootElement.GetProperty("operation_id").GetString()!;
            await WaitForIndexAsync(client, operationId);

            Assert.Equal(0, server.Close(120_000));
            server.Dispose();
            server = null;

            // Every registered mode must have run inside the measured window.
            Assert.Equal(
                Program.ModeRegistry.Select(static entry => entry.Name).Order(StringComparer.Ordinal),
                cliModesRun.Order(StringComparer.Ordinal));

            // ── The measured window closes: the tree must not have moved a byte ──
            var after = TreeSnapshot.Record(treeRoot);
            AssertTreeUnchanged(before, after);
        }
        finally
        {
            server?.Dispose();
            TestDatabase.DeleteSolutionCache(solutionPath);
            TestDatabase.DeleteDirectory(testDir);
        }
    }

    private static async Task WaitForIndexAsync(McpStdioClient client, string operationId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
            var poll = await client.CallToolAsync("lurp_index", new { operation_id = operationId });
            using var pollDoc = JsonDocument.Parse(poll.GetProperty("content")[0].GetProperty("text").GetString()!);
            var status = pollDoc.RootElement.GetProperty("status").GetString();
            if (status == "completed")
                return;
            if (status == "failed")
                throw new InvalidOperationException($"lurp_index failed: {pollDoc.RootElement}");
            if (status == "cancelled")
                throw new InvalidOperationException("lurp_index was cancelled unexpectedly");
        }

        throw new TimeoutException("lurp_index did not complete within 3 minutes");
    }

    private static void AssertTreeUnchanged(SortedDictionary<string, string> before, SortedDictionary<string, string> after)
    {
        var diff = TreeSnapshot.Diff(before, after);
        if (diff.Added.Count == 0 && diff.Removed.Count == 0 && diff.Changed.Count == 0)
            return;

        static string Sample(List<string> items) =>
            items.Count == 0 ? "none" : string.Join("\n  ", items.Take(15)) + (items.Count > 15 ? $"\n  … +{items.Count - 15} more" : "");

        Assert.Fail(
            $"the analyzed tree changed inside the measured window.\n" +
            $"ADDED ({diff.Added.Count}):\n  {Sample(diff.Added)}\n" +
            $"REMOVED ({diff.Removed.Count}):\n  {Sample(diff.Removed)}\n" +
            $"CHANGED ({diff.Changed.Count}):\n  {Sample(diff.Changed.Select(c => c.Path).ToList())}");
    }

    internal static void CopyTree(string sourceRoot, string destinationRoot)
    {
        Directory.CreateDirectory(destinationRoot);
        foreach (var dir in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceRoot, dir);
            if (IsBuildDirectory(rel))
                continue;
            Directory.CreateDirectory(Path.Combine(destinationRoot, rel));
        }

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceRoot, file);
            if (IsBuildDirectory(Path.GetDirectoryName(rel) ?? ""))
                continue;
            var destination = Path.Combine(destinationRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        static bool IsBuildDirectory(string relativeDir) =>
            relativeDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => string.Equals(part, "bin", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(part, "obj", StringComparison.OrdinalIgnoreCase));
    }

    private static string LocateFixtureRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            var candidate = Path.Combine(dir, "tests", "Fixtures", "GroundTruth", "CallShapes", "CallShapes.slnx");
            if (File.Exists(candidate))
                return Path.GetDirectoryName(Path.GetDirectoryName(candidate))!;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new InvalidOperationException("Could not locate tests/Fixtures/GroundTruth from " + AppContext.BaseDirectory);
    }

    internal static (int ExitCode, string Stdout, string Stderr) RunCli(TimeSpan timeout, params string[] args)
    {
        var (fileName, dllPath) = LurpTool.ResolveCommand();
        var fullArgs = dllPath == null ? args : [dllPath, .. args];
        return TestProcess.Run(fileName, fullArgs, timeout, removeEnvironment: RemoveLurpOutputDir);
    }

}
