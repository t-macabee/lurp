using System.Text;
using System.Text.Json;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpDiffFormatter
{
    internal static string Format(
        string fromSnapshotId,
        string toSnapshotId,
        FreshnessStamp freshness,
        bool isActive,
        int skippedComparisons,
        IReadOnlyList<SemanticChange> changes,
        PageEnvelope page,
        IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        sb.Append("diff from=").Append(fromSnapshotId).Append(" to=").Append(toSnapshotId)
          .Append(" freshness=").Append(McpTextPrimitives.FormatFreshness(freshness));
        if (!isActive)
            sb.Append(" historical");
        if (skippedComparisons > 0)
            sb.Append(" skipped=").Append(skippedComparisons.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append('\n');
        foreach (var change in changes)
        {
            sb.Append(change.ChangeType).Append(' ')
              .Append(McpTextPrimitives.FormatSymbolId(change.SymbolId, collidingDocIds));
            if (!string.IsNullOrEmpty(change.DetailJson))
            {
                using var document = JsonDocument.Parse(change.DetailJson);
                var detail = McpTextPrimitives.FormatCompactDetail(document.RootElement);
                if (detail.Length > 0)
                    sb.Append(' ').Append(detail);
            }
            sb.Append('\n');
        }
        sb.Append(McpTextPrimitives.FormatPageLine(page));
        return McpTextPrimitives.Finish(sb);
    }
}
