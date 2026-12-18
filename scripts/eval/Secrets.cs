using System.Diagnostics;
using System.Text;

namespace Lurp.Eval;

internal static class EvalSecrets
{
    private static readonly string[] Names = ["ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN", "DEEPSEEK_API_KEY"];
    private static readonly List<string> Resolved = [];
    private static readonly Lock Gate = new();

    internal static Dictionary<string, string> AgentCredentials(string agent, string model)
    {
        switch (agent)
        {
            case "claude":
                return new Dictionary<string, string>(StringComparer.Ordinal);
            case "pi":
                if (!model.StartsWith("deepseek/", StringComparison.Ordinal))
                    throw new EvalException($"unsupported pi model provider: {model}");
                var key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
                if (string.IsNullOrWhiteSpace(key))
                    key = ReadPiKey("deepseek");
                if (string.IsNullOrWhiteSpace(key))
                    throw new EvalException("no DeepSeek key: set DEEPSEEK_API_KEY or log in to deepseek in pi");
                Register(key);
                return new Dictionary<string, string>(StringComparer.Ordinal) { ["DEEPSEEK_API_KEY"] = key };
            default:
                throw new EvalException($"unknown agent: {agent}");
        }
    }

    private static string? ReadPiKey(string provider)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pi",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "auth", "print-api-key", "--provider", provider })
            psi.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return null;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            Task.WaitAll(stdout, stderr);
            return process.ExitCode == 0 ? stdout.Result.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static void Register(string value)
    {
        lock (Gate)
        {
            if (!Resolved.Contains(value, StringComparer.Ordinal))
                Resolved.Add(value);
        }
    }

    internal static string Redact(string text)
    {
        foreach (var name in Names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
                text = text.Replace(value, "[REDACTED]", StringComparison.Ordinal);
        }
        lock (Gate)
        {
            foreach (var value in Resolved)
                text = text.Replace(value, "[REDACTED]", StringComparison.Ordinal);
        }
        return text;
    }

    internal static void WriteAllText(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, Redact(content), new UTF8Encoding(false));
    }

    internal static void AppendLine(string path, string line)
    {
        File.AppendAllText(path, Redact(line) + "\n", new UTF8Encoding(false));
    }
}
