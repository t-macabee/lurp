using System.Text;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpSearchFormatter
{
    internal static string Format(
        string snapshotId,
        FreshnessStamp freshness,
        bool isActive,
        string query,
        string type,
        IReadOnlyList<SourceSearchResult> sources,
        IReadOnlyList<SymbolSearchResult> symbols,
        int keptCount,
        PageEnvelope page,
        IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        sb.Append("search");
        McpTextPrimitives.AppendFreshnessHeader(sb, snapshotId, freshness, isActive);
        sb.Append(" query=").Append(McpTextPrimitives.QuoteIfNeeded(query))
          .Append(" type=").Append(type).Append('\n');

        var remaining = keptCount;
        foreach (var source in sources)
        {
            if (remaining <= 0)
                break;
            sb.Append("source ").Append(source.DocumentPath).Append(": ")
              .Append(McpTextPrimitives.SanitizeInline(source.Snippet)).Append('\n');
            remaining--;
        }
        foreach (var symbol in symbols)
        {
            if (remaining <= 0)
                break;
            sb.Append("symbol ").Append(symbol.Kind).Append(' ')
              .Append(McpTextPrimitives.FormatSymbolId(symbol.SymbolId, collidingDocIds));
            if (!string.IsNullOrEmpty(symbol.DocumentPath))
            {
                sb.Append(' ').Append(symbol.DocumentPath);
                if (symbol.StartLine.HasValue)
                    sb.Append(':').Append(symbol.StartLine.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            sb.Append('\n');
            remaining--;
        }
        sb.Append(McpTextPrimitives.FormatPageLine(page));
        return McpTextPrimitives.Finish(sb);
    }
}
