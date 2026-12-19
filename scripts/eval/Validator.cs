using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Lurp.Eval;

internal static class EvalValidator
{
    private static readonly Dictionary<string, int> ExpectedKindCounts = new(StringComparer.Ordinal)
    {
        ["interface_edit"] = 2,
        ["failing_test"] = 2,
        ["oversized_target"] = 1,
        ["unresolved_registration"] = 2,
        ["no_match"] = 1,
        ["stale_snapshot"] = 1,
        ["large_group_table"] = 1
    };

    private static readonly string[] ExcludedDocComments =
    [
        "M:eNote.Infrastructure.Data.ENoteContext.SaveChangesAsync(System.Threading.CancellationToken)",
        "M:eNote.Application.Common.Persistence.IAppDbContext.SaveChangesAsync(System.Threading.CancellationToken)",
        "M:eNote.Application.Features.Rentals.Recommendations.Services.RecommendationService.GetRecommendedInstrumentsAsync(System.Int32,System.Threading.CancellationToken)",
        "M:eNote.Application.Features.Rentals.Recommendations.Services.RecommendationService.NormalizeCount(System.Int32)",
        "F:eNote.Application.Features.Rentals.Recommendations.Services.RecommendationService.MaxCount",
        "M:eNote.Application.Common.Persistence.SaveConflictExtensions.SaveChangesMappingConflictAsync(eNote.Application.Common.Persistence.IAppDbContext,System.String,System.Threading.CancellationToken)"
    ];

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        string? tasks = null, index = null, input = null;
        var schemaOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tasks" when i + 1 < args.Length: tasks = args[++i]; break;
                case "--index" when i + 1 < args.Length: index = args[++i]; break;
                case "--input" when i + 1 < args.Length: input = args[++i]; break;
                case "--schema-only": schemaOnly = true; break;
            }
        }
        if (tasks is null || (!schemaOnly && (index is null || input is null)))
            throw new EvalException("usage: eval validate --tasks <file> --schema-only | --tasks <file> --index <dir> --input <tree>");
        var file = EvalTaskFile.Load(tasks);
        var failures = SchemaFailures(file);
        if (!schemaOnly)
            failures.AddRange(IndexAndSourceFailures(file, index!, input!));
        foreach (var failure in failures)
            await Console.Error.WriteLineAsync(failure.StartsWith("FAIL", StringComparison.Ordinal) ? failure : "FAIL " + failure);
        var checkedPremises = schemaOnly ? 1 : 1 + file.Tasks.Count + file.Probes.Count;
        if (failures.Count == 0)
        {
            if (schemaOnly)
                await Console.Out.WriteLineAsync($"PASS schema: task file {tasks}");
            else
                await Console.Out.WriteLineAsync($"PASS validation: {file.Tasks.Count} tasks and {file.Probes.Count} probes");
            return 0;
        }
        _ = checkedPremises;
        return 1;
    }

    internal static List<string> SchemaFailures(EvalTaskFile file)
    {
        var failures = new List<string>();
        if (file.Tasks.Count != 10)
            failures.Add($"schema: task count is {file.Tasks.Count}, expected 10");
        var actual = file.Tasks.GroupBy(t => t.Kind).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var pair in ExpectedKindCounts)
        {
            actual.TryGetValue(pair.Key, out var count);
            if (count != pair.Value)
                failures.Add($"schema: kind {pair.Key} count is {count}, expected {pair.Value}");
        }
        foreach (var kind in actual.Keys.Where(k => !ExpectedKindCounts.ContainsKey(k)))
            failures.Add($"schema: unknown task kind {kind}");
        if (file.Probes.Count != 2)
            failures.Add($"schema: probe count is {file.Probes.Count}, expected 2");
        foreach (var probeKind in new[] { "large_group_table", "budget_too_small" })
            if (!file.Probes.Any(p => p.Kind == probeKind))
                failures.Add($"schema: probe kind {probeKind} is missing");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in file.Tasks)
        {
            if (string.IsNullOrWhiteSpace(task.Id) || !ids.Add(task.Id))
                failures.Add($"schema: task id is missing or duplicate: '{task.Id}'");
            if (string.IsNullOrWhiteSpace(task.Prompt))
                failures.Add($"{task.Id}: prompt is missing");
            if (task.AnchorIds.Count == 0)
                failures.Add($"{task.Id}: anchor_ids is empty");
            if (string.IsNullOrWhiteSpace(task.AnchorSql))
                failures.Add($"{task.Id}: anchor_sql is missing");
            if (task.AnchorSqlResult.ValueKind == JsonValueKind.Undefined)
                failures.Add($"{task.Id}: anchor_sql_result is missing");
            if (task.Truth.Count == 0 && task.Absent.Count == 0)
                failures.Add($"{task.Id}: truth is empty and absent is empty");
            if (task.Evidence.Count == 0)
                failures.Add($"{task.Id}: evidence is empty");
            foreach (var evidence in task.Evidence)
            {
                if (string.IsNullOrWhiteSpace(evidence.Path))
                    failures.Add($"{task.Id}: evidence item has no source path");
                if (evidence.Line <= 0)
                    failures.Add($"{task.Id}: evidence item has no positive line");
            }
            foreach (var anchor in task.AnchorIds)
                CheckExcluded(task.Id, "anchor", anchor, failures);
            foreach (var evidence in task.Evidence)
                if (!string.IsNullOrEmpty(evidence.SymbolId))
                    CheckExcluded(task.Id, "evidence", evidence.SymbolId, failures);
            if (task.Kind is "interface_edit" or "failing_test")
            {
                if (task.NamedTests.Count == 0)
                    failures.Add($"{task.Id}: named_tests is empty for an edit task");
                if (task.ReferenceFix is null)
                    failures.Add($"{task.Id}: reference_fix is missing for an edit task");
            }
        }
        foreach (var probe in file.Probes)
        {
            if (probe.AnchorIds.Count == 0)
                failures.Add($"probe {probe.Kind}: anchor_ids is empty");
            if (probe.Evidence.Count == 0)
                failures.Add($"probe {probe.Kind}: evidence is empty");
            foreach (var evidence in probe.Evidence)
            {
                if (string.IsNullOrWhiteSpace(evidence.Path) || evidence.Line <= 0)
                    failures.Add($"probe {probe.Kind}: evidence item needs a source path and line");
            }
            foreach (var anchor in probe.AnchorIds)
                CheckExcluded("probe " + probe.Kind, "anchor", anchor, failures);
        }
        return failures;
    }

    private static void CheckExcluded(string taskId, string what, string symbolId, List<string> failures)
    {
        var docComment = symbolId.Split('|')[0];
        if (ExcludedDocComments.Contains(docComment, StringComparer.Ordinal))
            failures.Add($"{taskId}: {what} uses excluded case-study anchor {docComment}");
    }

    private static List<string> IndexAndSourceFailures(EvalTaskFile file, string indexDirectory, string inputDirectory)
    {
        var failures = new List<string>();
        var dbPath = Directory.Exists(indexDirectory) ? Path.Combine(indexDirectory, "index.db") : indexDirectory;
        if (!File.Exists(dbPath))
            return [$"index database not found: {dbPath}"];
        using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        connection.Open();
        var snapshotId = ReadLatestSnapshot(connection);
        if (snapshotId is null)
            return ["index has no snapshot"];
        foreach (var task in file.Tasks)
        {
            var anchorsOk = true;
            foreach (var anchor in task.AnchorIds)
            {
                if (!ExistsSymbol(connection, snapshotId, anchor))
                {
                    failures.Add($"{task.Id}: anchor not in snapshot_symbols: {anchor}");
                    anchorsOk = false;
                }
            }
            if (anchorsOk && task.AnchorIds.Count > 0)
                Console.WriteLine($"PASS {task.Id}: anchors present ({task.AnchorIds.Count})");
            foreach (var evidence in task.Evidence)
            {
                var ok = EvidenceExists(connection, snapshotId, inputDirectory, evidence);
                if (!ok)
                    failures.Add($"{task.Id}: evidence does not match source: {evidence.SymbolId ?? evidence.Text ?? evidence.Path + ":" + evidence.Line} at {evidence.Path}:{evidence.Line}");
            }
            foreach (var test in task.NamedTests)
            {
                if (!TestExists(connection, snapshotId, inputDirectory, test))
                    failures.Add($"{task.Id}: named test not found: {test}");
            }
            if (EvalScorer.IsEditTask(task) && task.NamedTests.Count > 0)
            {
                var editResult = ValidateEditTask(task, inputDirectory);
                if (editResult is not null)
                    failures.Add($"{task.Id}: {editResult}");
                else if (task.Kind == "interface_edit")
                    Console.WriteLine($"PASS {task.Id}: reference fix builds and named test passes");
                else
                    Console.WriteLine($"PASS {task.Id}: setup test fails and reference fix passes");
            }
        }
        _ = failures.Count;
        return failures;
    }

    private static string? ReadLatestSnapshot(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT snapshot_id FROM snapshots ORDER BY built_at_utc DESC LIMIT 1";
        return command.ExecuteScalar() as string;
    }

    private static bool ExistsSymbol(SqliteConnection connection, string snapshotId, string symbolId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM snapshot_symbols WHERE snapshot_id = $snapshot AND symbol_id = $symbol LIMIT 1";
        command.Parameters.AddWithValue("$snapshot", snapshotId);
        command.Parameters.AddWithValue("$symbol", symbolId);
        return command.ExecuteScalar() is not null;
    }

    private static bool EvidenceExists(SqliteConnection connection, string snapshotId, string inputDirectory, EvalEvidence evidence)
    {
        var hasText = !string.IsNullOrEmpty(evidence.Text);
        var hasSymbol = !string.IsNullOrEmpty(evidence.SymbolId);
        if (!hasText && !hasSymbol)
            return false;
        if (hasText)
        {
            var resolved = ResolveSourcePath(inputDirectory, evidence.Path);
            if (resolved is null || evidence.Line < 1)
                return false;
            var line = File.ReadLines(resolved).Skip(evidence.Line - 1).FirstOrDefault();
            if (line is null || !line.Contains(evidence.Text!, StringComparison.Ordinal))
                return false;
        }
        if (hasSymbol && !SymbolDeclaredAt(connection, snapshotId, evidence.SymbolId!, evidence.Path, evidence.Line))
            return false;
        return true;
    }

    private static bool SymbolDeclaredAt(SqliteConnection connection, string snapshotId, string symbolId, string path, int line)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.full_start, d.full_end, dv.line_starts
            FROM declarations d
            JOIN snapshot_declarations sd ON sd.declaration_id = d.declaration_id AND sd.snapshot_id = $snapshot
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE d.symbol_id = $symbol AND doc.relative_path = $path
            """;
        command.Parameters.AddWithValue("$snapshot", snapshotId);
        command.Parameters.AddWithValue("$symbol", symbolId);
        command.Parameters.AddWithValue("$path", path);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2))
                continue;
            var start = LineOfOffset(reader.GetString(2), reader.GetInt32(0));
            var end = LineOfOffset(reader.GetString(2), Math.Max(reader.GetInt32(0), reader.GetInt32(1) - 1));
            if (start > 0 && end >= start && line >= start && line <= end)
                return true;
        }
        return false;
    }

    private static int LineOfOffset(string lineStartsJson, int offset)
    {
        using var document = JsonDocument.Parse(lineStartsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return -1;
        var line = 0;
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            if (!entry.TryGetInt32(out var start))
                return -1;
            if (start > offset)
                break;
            line++;
        }
        return line;
    }

    private static string? ResolveSourcePath(string inputDirectory, string path)
    {
        foreach (var candidate in new[]
                 {
                     Path.Combine(inputDirectory, path),
                     Path.Combine(inputDirectory, "eNote", path)
                 })
            if (File.Exists(candidate))
                return candidate;
        return null;
    }

    private static bool TestExists(SqliteConnection connection, string snapshotId, string inputDirectory, string testName)
    {
        var methodName = testName.Split('.').Last();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM snapshot_symbols WHERE snapshot_id = $snapshot AND (bare_fqn LIKE $name OR fqn LIKE $name) LIMIT 1";
        command.Parameters.AddWithValue("$snapshot", snapshotId);
        command.Parameters.AddWithValue("$name", "%" + methodName + "%");
        if (command.ExecuteScalar() is not null)
            return true;
        if (!Directory.Exists(inputDirectory))
            return false;
        foreach (var file in Directory.EnumerateFiles(inputDirectory, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains("/obj/", StringComparison.Ordinal) || file.Contains("/bin/", StringComparison.Ordinal))
                continue;
            if (File.ReadAllText(file).Contains(methodName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? ValidateEditTask(EvalTask task, string inputDirectory)
    {
        var source = Directory.Exists(Path.Combine(inputDirectory, "eNote"))
            ? Path.Combine(inputDirectory, "eNote")
            : inputDirectory;
        if (!Directory.Exists(source))
            return "input tree not found";
        var temp = Path.Combine(Path.GetTempPath(), "lurp-eval-validate-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyTree(source, temp);
            ApplyEdits(temp, task.Setup);
            var solution = string.IsNullOrEmpty(task.Solution)
                ? Directory.EnumerateFiles(temp, "*.sln*", SearchOption.TopDirectoryOnly).FirstOrDefault()
                : Path.Combine(temp, task.Solution);
            if (solution is null || !File.Exists(solution))
                return "solution not found in input tree";
            var testProject = !string.IsNullOrEmpty(task.TestProject) ? Path.Combine(temp, task.TestProject) : solution;
            var filter = string.Join('|', task.NamedTests.Select(t => $"FullyQualifiedName~{t}"));
            if (task.Kind == "failing_test")
            {
                var build = Run("dotnet", ["build", solution, "--nologo"], temp);
                if (build.ExitCode != 0)
                    return "setup tree does not build: " + build.Output;
                var failing = Run("dotnet", ["test", testProject, "--no-build", "--filter", filter], temp);
                if (IsNoTestMatched(failing.Output))
                    return "setup named test matches no test in the filter";
                if (failing.ExitCode == 0)
                    return "setup does not make the named test fail";
            }
            if (task.ReferenceFix is null)
                return "reference_fix is missing";
            ApplyEdits(temp, task.ReferenceFix);
            var buildFix = Run("dotnet", ["build", solution, "--nologo"], temp);
            if (buildFix.ExitCode != 0)
                return "reference fix does not build: " + buildFix.Output;
            var passing = Run("dotnet", ["test", testProject, "--no-build", "--filter", filter], temp);
            if (IsNoTestMatched(passing.Output))
                return "reference fix named test matches no test in the filter";
            if (passing.ExitCode != 0)
                return "reference fix does not pass the named test";
            return null;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    private static bool IsNoTestMatched(string output) =>
        output.Contains("No test matches the given testcase filter", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("No tests matched", StringComparison.OrdinalIgnoreCase);

    private static void ApplyEdits(string root, EvalSetup setup)
    {
        foreach (var edit in setup.Edits)
        {
            var path = Path.Combine(root, edit.Path);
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
                File.WriteAllText(path, text.Replace(edit.Find, edit.Replace, StringComparison.Ordinal));
            }
        }
    }

    private static (int ExitCode, string Output) Run(string fileName, string[] args, string workingDirectory)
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

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            if (directory.Contains("/obj", StringComparison.Ordinal) || directory.Contains("/bin", StringComparison.Ordinal) || directory.Contains("/.git", StringComparison.Ordinal))
                continue;
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (file.Contains("/obj/", StringComparison.Ordinal) || file.Contains("/bin/", StringComparison.Ordinal) || file.Contains("/.git/", StringComparison.Ordinal))
                continue;
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
    }
}
