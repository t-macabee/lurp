using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpTextPrimitives
{
    internal static string ShortSnapshot(string snapshotId) =>
        snapshotId.Length > 12 ? snapshotId[..12] : snapshotId;

    internal static string StripGlobal(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Replace("global::", string.Empty, StringComparison.Ordinal);

    internal static string SimpleAssemblyName(string? assemblyIdentity)
    {
        if (string.IsNullOrEmpty(assemblyIdentity))
            return string.Empty;
        var comma = assemblyIdentity.IndexOf(',');
        return (comma >= 0 ? assemblyIdentity[..comma] : assemblyIdentity).Trim();
    }

    internal static string CompactSymbolId(string symbolId, IReadOnlySet<string>? collidingDocIds = null)
    {
        if (string.IsNullOrEmpty(symbolId) || BoundaryNodeInfo.IsNodeId(symbolId))
            return symbolId;
        var docId = SymbolId.DocCommentIdOf(symbolId);
        return collidingDocIds != null && collidingDocIds.Contains(docId) ? symbolId : docId;
    }

    internal static string FormatSymbolId(string symbolId, IReadOnlySet<string>? collidingDocIds = null) =>
        QuoteIfNeeded(CompactSymbolId(symbolId, collidingDocIds));

    internal static string FormatProvenanceTag(string? provenance) =>
        string.IsNullOrEmpty(provenance) || string.Equals(provenance, Provenance.CompilerProved, StringComparison.Ordinal)
            ? string.Empty
            : $" [{provenance}]";

    internal static string FormatRouteToken(string? dispatchRoute) =>
        string.IsNullOrEmpty(dispatchRoute) || string.Equals(dispatchRoute, QueryRoutes.Direct, StringComparison.Ordinal)
            ? string.Empty
            : $" {dispatchRoute}";

    internal static string FormatFreshness(FreshnessStamp stamp) =>
        stamp.State switch
        {
            "stale" when stamp.ChangedDocumentCount > 0 =>
                string.Create(CultureInfo.InvariantCulture, $"stale ({stamp.ChangedDocumentCount} modified)"),
            _ => stamp.State
        };

    internal static string FormatSpan(string document, int startLine, int endLine) =>
        startLine == endLine
            ? string.Create(CultureInfo.InvariantCulture, $"{document}:{startLine}")
            : string.Create(CultureInfo.InvariantCulture, $"{document}:{startLine}-{endLine}");

    internal static string FormatPageLine(PageEnvelope page)
    {
        var sb = new StringBuilder();
        sb.Append("page: ").Append(page.returned.ToString(CultureInfo.InvariantCulture));
        if (page.total.HasValue)
            sb.Append('/').Append(page.total.Value.ToString(CultureInfo.InvariantCulture));
        if (page.remaining is > 0)
            sb.Append(" remaining=").Append(page.remaining.Value.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(page.page_end))
            sb.Append(" page_end=").Append(page.page_end);
        if (!string.IsNullOrEmpty(page.next_cursor))
            sb.Append(" next_cursor=").Append(page.next_cursor);
        return sb.ToString();
    }

    internal static string SanitizeInline(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }

    internal static string QuoteIfNeeded(string value)
    {
        value = SanitizeInline(value);
        if (value.Length == 0)
            return "\"\"";
        var needsQuote = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch is '"' or '=' or '\\')
            {
                needsQuote = true;
                break;
            }
        }
        if (!needsQuote)
            return value;
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (var ch in value)
        {
            if (ch is '"' or '\\')
                sb.Append('\\');
            sb.Append(ch);
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static string FormatContinue(string tool, IEnumerable<(string Key, object? Value)> arguments)
    {
        var sb = new StringBuilder();
        sb.Append("continue: ").Append(tool);
        foreach (var (key, value) in arguments)
        {
            if (value is null)
                continue;
            string rendered;
            switch (value)
            {
                case bool b:
                    rendered = b ? "true" : "false";
                    break;
                case int i:
                    rendered = i.ToString(CultureInfo.InvariantCulture);
                    break;
                case long l:
                    rendered = l.ToString(CultureInfo.InvariantCulture);
                    break;
                case string s:
                    rendered = QuoteIfNeeded(s);
                    break;
                case IEnumerable<string> list:
                    var items = list.ToList();
                    if (items.Count == 0)
                        continue;
                    rendered = QuoteIfNeeded(string.Join(",", items));
                    break;
                default:
                    rendered = QuoteIfNeeded(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                    break;
            }
            sb.Append(' ').Append(key).Append('=').Append(rendered);
        }
        return sb.ToString();
    }

    internal static void AppendNumberedSource(StringBuilder sb, string text, int startLine)
    {
        var lines = SplitSourceLines(text);
        for (var i = 0; i < lines.Count; i++)
        {
            if (sb.Length > 0 && sb[^1] != '\n')
                sb.Append('\n');
            sb.Append((startLine + i).ToString(CultureInfo.InvariantCulture))
              .Append('|')
              .Append(lines[i])
              .Append('\n');
        }
    }

    internal static List<string> SplitSourceLines(string text)
    {
        var parts = text.Split('\n');
        var count = parts.Length;
        if (count > 1 && text.EndsWith('\n'))
            count--;
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var line = parts[i];
            if (line.EndsWith('\r'))
                line = line[..^1];
            result.Add(line);
        }
        return result;
    }

    internal static void AppendSemanticCause(StringBuilder sb, SemanticCauseJson cause, IReadOnlySet<string>? collidingDocIds)
    {
        sb.Append("  ").Append(cause.ChangeType).Append(' ')
          .Append(FormatSymbolId(cause.SymbolId, collidingDocIds));
        var detail = FormatCompactDetail(cause.Detail);
        if (detail.Length > 0)
            sb.Append(' ').Append(detail);
        sb.Append('\n');
    }

    internal static string FormatCompactDetail(JsonElement? detail)
    {
        if (detail is null || detail.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return string.Empty;
        if (detail.Value.ValueKind != JsonValueKind.Object)
            return SanitizeInline(StripGlobal(detail.Value.ToString()));
        var parts = new List<string>();
        foreach (var prop in detail.Value.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            var val = prop.Value.ValueKind switch
            {
                JsonValueKind.String => StripGlobal(SanitizeInline(prop.Value.GetString())),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Array => string.Join(",", prop.Value.EnumerateArray().Select(static e => StripGlobal(SanitizeInline(e.ToString())))),
                _ => StripGlobal(SanitizeInline(prop.Value.GetRawText()))
            };
            parts.Add($"{prop.Name}={QuoteIfNeeded(val)}");
        }
        return string.Join(' ', parts);
    }

    internal static string Finish(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == '\n')
            sb.Length--;
        return sb.ToString();
    }

    internal static void AppendFreshnessHeader(StringBuilder sb, string snapshotId, FreshnessStamp freshness, bool isActive)
    {
        sb.Append(" snapshot=").Append(snapshotId)
          .Append(" freshness=").Append(FormatFreshness(freshness));
        if (!isActive)
            sb.Append(" historical");
    }
}
