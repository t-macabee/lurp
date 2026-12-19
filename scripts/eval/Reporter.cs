using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lurp.Eval;

internal static class EvalReporter
{
    private sealed class RunRow
    {
        internal EvalRunMetadata Metadata { get; init; } = new();
        internal EvalTask Task { get; init; } = new();
        internal EvalScore Score { get; init; } = new();
        internal EvalMeasurements Measurements { get; init; } = new();
    }

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        string? runs = null, output = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--runs" when i + 1 < args.Length: runs = args[++i]; break;
                case "--out" when i + 1 < args.Length: output = args[++i]; break;
            }
        }
        if (runs is null || output is null)
            throw new EvalException("usage: eval report --runs <dir> --out <file.md>");
        var rows = LoadRows(Path.GetFullPath(runs));
        var rerun = rows.Where(static r => IsInfrastructureStop(r.Metadata.StopReason)).ToList();
        var markdown = BuildReport(rows.Except(rerun).ToList());
        if (rerun.Count > 0)
        {
            var section = new StringBuilder();
            section.AppendLine();
            section.AppendLine("## Runs to re-run");
            section.AppendLine();
            section.AppendLine("These runs stopped for a usage limit or a failed isolation check. They are left out of every table above.");
            section.AppendLine();
            foreach (var row in rerun)
                section.AppendLine(CultureInfo.InvariantCulture, $"- {Escape(Path.GetFileName(row.Metadata.RunDirectory))}: {row.Metadata.StopReason}");
            markdown += section.ToString();
        }
        EvalSecrets.WriteAllText(Path.GetFullPath(output), markdown);
        await Console.Out.WriteLineAsync($"wrote {output}");
        return 0;
    }

    internal static bool IsInfrastructureStop(string stopReason) =>
        stopReason is "usage_limit" or "isolation_error";

    private static List<RunRow> LoadRows(string runsDirectory)
    {
        var rows = new List<RunRow>();
        if (!Directory.Exists(runsDirectory))
            return rows;
        foreach (var directory in Directory.EnumerateDirectories(runsDirectory).OrderBy(static d => d, StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(directory, "run.json")))
                continue;
            var metadata = EvalRunMetadata.Read(directory);
            var taskPath = Path.Combine(directory, "task.json");
            if (!File.Exists(taskPath))
                continue;
            var task = JsonSerializer.Deserialize<EvalTask>(File.ReadAllText(taskPath), EvalJson.SnakeCase())
                       ?? throw new EvalException($"invalid task snapshot: {taskPath}");
            EvalScore score;
            var scorePath = Path.Combine(directory, "score.json");
            if (File.Exists(scorePath))
                score = JsonSerializer.Deserialize<EvalScore>(File.ReadAllText(scorePath), EvalJson.SnakeCase()) ?? new EvalScore();
            else
                score = EvalScorer.Score(task, directory, runEditChecks: true);
            rows.Add(new RunRow
            {
                Metadata = metadata,
                Task = task,
                Score = score,
                Measurements = EvalMeasurements.Compute(task, directory)
            });
        }
        return rows;
    }

    private static string BuildReport(List<RunRow> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Model comparison report");
        builder.AppendLine();
        if (rows.Count == 0)
        {
            builder.AppendLine("No runs found.");
            return builder.ToString();
        }
        var models = rows.Select(r => r.Metadata.Model).Distinct(StringComparer.Ordinal).OrderBy(static m => m, StringComparer.Ordinal).ToList();
        var arms = rows.Select(r => r.Metadata.Arm).Distinct(StringComparer.Ordinal).OrderBy(static a => a, StringComparer.Ordinal).ToList();
        builder.AppendLine("## Per model, arm and task means");
        builder.AppendLine();
        builder.AppendLine("| Model | Arm | Task | Hub | Runs | Correct | Recall | Precision | Missed | Passing edits | Unsupported | Unknown/absent ok | Tokens | Turns | Tool calls | Statements | Rows | Peak RSS KB | Time to evidence ms | P95 latency ms |");
        builder.AppendLine("|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in rows.GroupBy(r => (r.Metadata.Model, r.Metadata.Arm, r.Metadata.TaskId)).OrderBy(static g => g.Key.Model, StringComparer.Ordinal).ThenBy(static g => g.Key.Arm, StringComparer.Ordinal).ThenBy(static g => g.Key.TaskId, StringComparer.Ordinal))
        {
            var list = group.ToList();
            var first = list[0];
            var passingValues = list.Where(r => r.Score.PassingEdits.HasValue).Select(r => r.Score.PassingEdits!.Value ? 1.0 : 0.0).ToList();
            var passing = passingValues.Count == 0 ? "-" : Mean(passingValues).ToString("0.###", CultureInfo.InvariantCulture);
            var evidence = list.Where(r => r.Measurements.TimeToFirstDecisiveMs.HasValue).Select(r => r.Measurements.TimeToFirstDecisiveMs!.Value).ToList();
            var latency = list.Where(r => r.Measurements.ToolLatencyP95Ms.HasValue).Select(r => r.Measurements.ToolLatencyP95Ms!.Value).ToList();
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {Escape(first.Metadata.Model)} | {first.Metadata.Arm} | {Escape(first.Metadata.TaskId)} | {(first.Task.Hub ? "yes" : "no")} | {list.Count} | {Mean(list.Select(r => (double)r.Score.CorrectCount)):0.###} | {Mean(list.Select(r => r.Score.Recall)):0.###} | {Mean(list.Select(r => r.Score.Precision)):0.###} | {Mean(list.Select(r => (double)r.Score.MissedConsumers.Count)):0.###} | {passing} | {Mean(list.Select(r => (double)r.Score.UnsupportedClaims)):0.###} | {Mean(list.Select(r => r.Score.UnknownOk && r.Score.AbsentOk ? 1.0 : 0.0)):0.###} | {Mean(list.Select(r => (double)r.Measurements.TotalTokens)):0.###} | {Mean(list.Select(r => (double)r.Measurements.Turns)):0.###} | {Mean(list.Select(r => (double)r.Measurements.ToolCalls)):0.###} | {Mean(list.Select(r => (double)r.Measurements.Statements)):0.###} | {Mean(list.Select(r => (double)r.Measurements.Rows)):0.###} | {Mean(list.Select(r => (double)r.Measurements.PeakRssKb)):0.###} | {(evidence.Count == 0 ? "-" : Mean(evidence).ToString("0.###", CultureInfo.InvariantCulture))} | {(latency.Count == 0 ? "-" : Mean(latency).ToString("0.###", CultureInfo.InvariantCulture))} |");
        }
        builder.AppendLine();
        builder.AppendLine("## Overall and hub subset by model and arm");
        builder.AppendLine();
        builder.AppendLine("| Model | Arm | Runs | Correct | Recall | Precision | Missed | Passing edits | Unsupported | Unknown/absent ok | Tokens all | Tokens hub |");
        builder.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in rows.GroupBy(r => (r.Metadata.Model, r.Metadata.Arm)).OrderBy(static g => g.Key.Model, StringComparer.Ordinal).ThenBy(static g => g.Key.Arm, StringComparer.Ordinal))
        {
            var list = group.ToList();
            var hub = list.Where(r => r.Task.Hub).ToList();
            var passingValues = list.Where(r => r.Score.PassingEdits.HasValue).Select(r => r.Score.PassingEdits!.Value ? 1.0 : 0.0).ToList();
            var passing = passingValues.Count == 0 ? "-" : Mean(passingValues).ToString("0.###", CultureInfo.InvariantCulture);
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {Escape(group.Key.Model)} | {group.Key.Arm} | {list.Count} | {Mean(list.Select(r => (double)r.Score.CorrectCount)):0.###} | {Mean(list.Select(r => r.Score.Recall)):0.###} | {Mean(list.Select(r => r.Score.Precision)):0.###} | {Mean(list.Select(r => (double)r.Score.MissedConsumers.Count)):0.###} | {passing} | {Mean(list.Select(r => (double)r.Score.UnsupportedClaims)):0.###} | {Mean(list.Select(r => r.Score.UnknownOk && r.Score.AbsentOk ? 1.0 : 0.0)):0.###} | {Mean(list.Select(r => (double)r.Measurements.TotalTokens)):0.###} | {(hub.Count == 0 ? "-" : Mean(hub.Select(r => (double)r.Measurements.TotalTokens)).ToString("0.###", CultureInfo.InvariantCulture))} |");
        }
        builder.AppendLine();
        builder.AppendLine("## Pass rule");
        builder.AppendLine();
        foreach (var model in models)
        {
            var modelRows = rows.Where(r => r.Metadata.Model == model).ToList();
            var a = modelRows.Where(r => r.Metadata.Arm == "A").ToList();
            var c = modelRows.Where(r => r.Metadata.Arm == "C").ToList();
            if (a.Count == 0 || c.Count == 0)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"- {Escape(model)}: FAIL (arm A or C has no runs)");
                continue;
            }
            var checks = new List<(string Name, bool Ok, string Detail)>();
            CompareHigher(checks, "correct answers", a, c, r => r.Score.CorrectCount);
            CompareEdits(checks, a, c);
            CompareLower(checks, "missed consumers", a, c, r => r.Score.MissedConsumers.Count);
            CompareLower(checks, "unsupported claims", a, c, r => r.Score.UnsupportedClaims);
            CompareHigher(checks, "unknown versus absent", a, c, r => r.Score.UnknownOk && r.Score.AbsentOk ? 1 : 0);
            var tokensA = Mean(a.Select(r => (double)r.Measurements.TotalTokens));
            var tokensC = Mean(c.Select(r => (double)r.Measurements.TotalTokens));
            checks.Add(("tokens all", tokensC < tokensA, $"{tokensC:0.###} < {tokensA:0.###}"));
            var hubA = a.Where(r => r.Task.Hub).Select(r => (double)r.Measurements.TotalTokens).ToList();
            var hubC = c.Where(r => r.Task.Hub).Select(r => (double)r.Measurements.TotalTokens).ToList();
            if (hubA.Count > 0 && hubC.Count > 0)
            {
                var hA = Mean(hubA);
                var hC = Mean(hubC);
                checks.Add(("tokens hub", hC < hA, $"{hC:0.###} < {hA:0.###}"));
            }
            else
            {
                checks.Add(("tokens hub", false, "no hub runs"));
            }
            var passed = checks.All(static x => x.Ok);
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {Escape(model)}: {(passed ? "PASS" : "FAIL")}");
            foreach (var check in checks)
                builder.AppendLine(CultureInfo.InvariantCulture, $"  - {check.Name}: {(check.Ok ? "PASS" : "FAIL")} ({check.Detail})");
        }
        return builder.ToString();
    }

    private static void CompareHigher(List<(string Name, bool Ok, string Detail)> checks, string name, List<RunRow> a, List<RunRow> c, Func<RunRow, int> selector)
    {
        var av = Mean(a.Select(r => (double)selector(r)));
        var cv = Mean(c.Select(r => (double)selector(r)));
        checks.Add((name, cv >= av, $"{cv:0.###} >= {av:0.###}"));
    }

    private static void CompareLower(List<(string Name, bool Ok, string Detail)> checks, string name, List<RunRow> a, List<RunRow> c, Func<RunRow, int> selector)
    {
        var av = Mean(a.Select(r => (double)selector(r)));
        var cv = Mean(c.Select(r => (double)selector(r)));
        checks.Add((name, cv <= av, $"{cv:0.###} <= {av:0.###}"));
    }

    private static void CompareEdits(List<(string Name, bool Ok, string Detail)> checks, List<RunRow> a, List<RunRow> c)
    {
        var aValues = a.Where(r => r.Score.PassingEdits.HasValue).Select(r => r.Score.PassingEdits!.Value ? 1.0 : 0.0).ToList();
        var cValues = c.Where(r => r.Score.PassingEdits.HasValue).Select(r => r.Score.PassingEdits!.Value ? 1.0 : 0.0).ToList();
        if (aValues.Count == 0 && cValues.Count == 0)
        {
            checks.Add(("passing edits", true, "no edit runs"));
            return;
        }
        var av = aValues.Count == 0 ? 0 : Mean(aValues);
        var cv = cValues.Count == 0 ? 0 : Mean(cValues);
        checks.Add(("passing edits", cv >= av, $"{cv:0.###} >= {av:0.###}"));
    }

    private static double Mean(IEnumerable<double> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? 0 : list.Average();
    }

    private static string Escape(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);
}
