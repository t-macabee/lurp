using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal static class CliOutputWriter
{
    internal static readonly IReadOnlyDictionary<string, string> JsonlItemTypes =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["search"] = "result",
            ["grep"] = "result",
            ["find-symbol"] = "symbol",
            ["impact"] = "symbol",
            ["outline"] = "declaration",
            ["diagnostics"] = "diagnostic",
            ["get-annotations"] = "annotation",
            ["dead-candidates"] = "candidate",
            ["context"] = "item",
            ["query"] = "item"
        });

    public static void Write<TItem>(OutputMode mode, IOutputSink output, Action writeSummary,
        Func<object> buildJson, Func<object> buildMeta, string itemRecordType, IEnumerable<TItem> items)
    {
        if (mode == OutputMode.Summary)
        {
            writeSummary();
            return;
        }

        foreach (var line in JsonLines(mode, buildJson, buildMeta, itemRecordType, items))
            output.WriteLine(line);
    }

    /// <summary>
    ///     The UTF-8 bytes that <see cref="Write{TItem}" /> sends to standard output for
    ///     the same arguments: every line with its line ending. A summary is for a human
    ///     reader and has no byte cap, so it measures zero.
    /// </summary>
    public static int MeasureBytes<TItem>(OutputMode mode, Func<object> buildJson, Func<object> buildMeta,
        string itemRecordType, IEnumerable<TItem> items)
    {
        if (mode == OutputMode.Summary)
            return 0;

        var newLineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
        var total = 0;
        foreach (var line in JsonLines(mode, buildJson, buildMeta, itemRecordType, items))
            total += Encoding.UTF8.GetByteCount(line) + newLineBytes;
        return total;
    }

    private static IEnumerable<string> JsonLines<TItem>(OutputMode mode, Func<object> buildJson, Func<object> buildMeta,
        string itemRecordType, IEnumerable<TItem> items)
    {
        if (mode != OutputMode.Jsonl)
        {
            yield return JsonSerializer.Serialize(buildJson(), HandlerBootstrap.IndentedJson);
            yield break;
        }

        yield return JsonSerializer.Serialize(new { type = "meta", meta = buildMeta() }, HandlerBootstrap.CompactJson);
        foreach (var item in items)
        {
            var record = new Dictionary<string, object?> { ["type"] = itemRecordType, [itemRecordType] = item };
            yield return JsonSerializer.Serialize(record, HandlerBootstrap.CompactJson);
        }
    }
}
