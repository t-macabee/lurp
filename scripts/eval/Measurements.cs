using System.Globalization;
using System.Text.Json;

namespace Lurp.Eval;

internal sealed class EvalMeasurements
{
    public int Turns { get; set; }
    public long InputTokens { get; set; }
    public long CacheCreationInputTokens { get; set; }
    public long CacheReadInputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long TotalTokens { get; set; }
    public int ToolCalls { get; set; }
    public double? TimeToFirstDecisiveMs { get; set; }
    public double? ToolLatencyP95Ms { get; set; }
    public long RawJsonRpcServerBytes { get; set; }
    public long RawJsonRpcClientBytes { get; set; }
    public long ContentTextBytes { get; set; }
    public long StructuredContentBytes { get; set; }
    public long ToolsListRawBytes { get; set; }
    public int Statements { get; set; }
    public long Rows { get; set; }
    public long PeakRssKb { get; set; }

    internal static EvalMeasurements Compute(EvalTask task, string runDirectory)
    {
        var result = new EvalMeasurements();
        var eventsPath = Path.Combine(runDirectory, "events.jsonl");
        if (File.Exists(eventsPath))
        {
            var lines = File.ReadLines(eventsPath).ToList();
            var agent = EvalScorer.DetectAgent(lines);
            var summary = EvalEventParser.ParseAgent(agent, lines);
            result.Turns = summary.Turns;
            result.InputTokens = summary.Usage.Input;
            result.CacheCreationInputTokens = summary.Usage.CacheCreation;
            result.CacheReadInputTokens = summary.Usage.CacheRead;
            result.OutputTokens = summary.Usage.Output;
            result.TotalTokens = summary.Usage.InputTotal + summary.Usage.Output;
        }
        var proxyPath = Path.Combine(runDirectory, "proxy.jsonl");
        if (File.Exists(proxyPath))
            ReadProxy(task, proxyPath, result);
        var replayPath = Path.Combine(runDirectory, "replay.json");
        if (File.Exists(replayPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(replayPath));
                var root = document.RootElement;
                if (root.TryGetProperty("statements", out var statements) && statements.TryGetInt32(out var statementCount))
                    result.Statements = statementCount;
                if (root.TryGetProperty("rows", out var rows) && rows.TryGetInt64(out var rowCount))
                    result.Rows = rowCount;
                if (root.TryGetProperty("peak_rss_kb", out var rss) && rss.TryGetInt64(out var rssValue))
                    result.PeakRssKb = rssValue;
            }
            catch (JsonException)
            {
            }
        }
        return result;
    }

    private static void ReadProxy(EvalTask task, string proxyPath, EvalMeasurements result)
    {
        var entries = new List<JsonElement>();
        foreach (var line in File.ReadLines(proxyPath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                entries.Add(document.RootElement.Clone());
            }
            catch (JsonException)
            {
            }
        }
        if (entries.Count == 0)
            return;
        var firstTimestamp = entries[0].TryGetProperty("timestamp_ms", out var first) ? first.GetDouble() : 0;
        var pending = new Dictionary<string, (string Method, double Timestamp)>(StringComparer.Ordinal);
        var latencies = new List<double>();
        var evidenceTokens = task.Evidence.SelectMany(EvidenceTokens).Where(static t => t.Length > 0).ToList();
        foreach (var entry in entries)
        {
            var direction = entry.TryGetProperty("direction", out var dir) ? dir.GetString() : "";
            var timestamp = entry.TryGetProperty("timestamp_ms", out var ts) ? ts.GetDouble() : 0;
            var rawBytes = entry.TryGetProperty("raw_bytes", out var bytes) && bytes.TryGetInt64(out var b) ? b : 0;
            if (direction == "client")
            {
                result.RawJsonRpcClientBytes += rawBytes;
                if (entry.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                {
                    var method = message.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                    if (method == "tools/call")
                        result.ToolCalls++;
                    if (message.TryGetProperty("id", out var idElement) && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        pending[idElement.GetRawText()] = (method, timestamp);
                }
            }
            else if (direction == "server")
            {
                if (entry.TryGetProperty("content_text_bytes", out var contentBytes) && contentBytes.TryGetInt64(out var cb))
                    result.ContentTextBytes += cb;
                if (entry.TryGetProperty("structured_content_bytes", out var structuredBytes) && structuredBytes.TryGetInt64(out var sb))
                    result.StructuredContentBytes += sb;
                if (entry.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                {
                    var method = "";
                    if (message.TryGetProperty("id", out var idElement) && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    {
                        if (pending.Remove(idElement.GetRawText(), out var request))
                        {
                            method = request.Method;
                            if (method == "tools/call")
                                latencies.Add(Math.Max(0, timestamp - request.Timestamp));
                        }
                    }
                    if (method == "tools/list")
                        result.ToolsListRawBytes += rawBytes;
                    if (method == "tools/call")
                    {
                        result.RawJsonRpcServerBytes += rawBytes;
                        if (result.TimeToFirstDecisiveMs is null && evidenceTokens.Count > 0)
                        {
                            var text = message.GetRawText();
                            if (evidenceTokens.Any(token => text.Contains(token, StringComparison.Ordinal)))
                                result.TimeToFirstDecisiveMs = Math.Max(0, timestamp - firstTimestamp);
                        }
                    }
                }
            }
        }
        if (latencies.Count > 0)
        {
            latencies.Sort();
            var index = (int)Math.Ceiling(0.95 * latencies.Count) - 1;
            result.ToolLatencyP95Ms = latencies[Math.Clamp(index, 0, latencies.Count - 1)];
        }
    }

    private static IEnumerable<string> EvidenceTokens(EvalEvidence evidence)
    {
        if (!string.IsNullOrEmpty(evidence.SymbolId))
        {
            yield return evidence.SymbolId;
            var separator = evidence.SymbolId.IndexOf('|');
            if (separator > 0)
                yield return evidence.SymbolId[..separator];
        }
        if (!string.IsNullOrEmpty(evidence.Path))
        {
            yield return evidence.Path;
            if (evidence.Line > 0)
                yield return $"{evidence.Path}:{evidence.Line}";
        }
    }

    internal static string Percent(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
