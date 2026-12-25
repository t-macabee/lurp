using System.Globalization;
using System.Text;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpDeadCandidatesFormatter
{
    internal static string Format(
        DeadCandidatePage page,
        string snapshotId,
        FreshnessStamp freshness,
        bool isActive,
        IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        sb.Append("dead_candidates");
        McpTextPrimitives.AppendFreshnessHeader(sb, snapshotId, freshness, isActive);
        sb.Append(" dead=").Append(page.DeadCount.ToString(CultureInfo.InvariantCulture))
          .Append(" uncertain=").Append(page.UncertainCount.ToString(CultureInfo.InvariantCulture))
          .Append(" unresolved=").Append(page.UnresolvedCount.ToString(CultureInfo.InvariantCulture))
          .Append('\n');
        var locationCap = page.LocationCap ?? int.MaxValue;
        foreach (var candidate in page.Candidates)
        {
            sb.Append(candidate.Status).Append(' ').Append(candidate.Reason).Append(' ')
              .Append(candidate.Kind).Append(' ')
              .Append(McpTextPrimitives.FormatSymbolId(candidate.SymbolId, collidingDocIds));
            if (!string.IsNullOrEmpty(candidate.ProjectName))
                sb.Append(" [").Append(candidate.ProjectName).Append(']');
            if (!string.IsNullOrEmpty(candidate.Accessibility))
                sb.Append(' ').Append(candidate.Accessibility);
            if (!string.IsNullOrEmpty(candidate.EffectiveAccessibility)
                && !string.Equals(candidate.EffectiveAccessibility, candidate.Accessibility, StringComparison.Ordinal))
                sb.Append('/').Append(candidate.EffectiveAccessibility);
            if (candidate.Locations.Count > 0)
            {
                var location = candidate.Locations[0];
                sb.Append(' ').Append(McpTextPrimitives.FormatSpan(location.DocumentPath, location.StartLine, location.EndLine));
            }
            else if (!string.IsNullOrEmpty(candidate.DocumentPath))
            {
                sb.Append(' ').Append(candidate.DocumentPath);
            }
            if (candidate.DeclarationCount != 1)
                sb.Append(" decls=").Append(candidate.DeclarationCount.ToString(CultureInfo.InvariantCulture));
            if (candidate.IsGenerated)
                sb.Append(" [gen]");
            sb.Append('\n');

            var shownLocations = candidate.Locations.Take(locationCap).ToList();
            if (shownLocations.Count > 1)
            {
                sb.Append("  locs: ")
                  .Append(string.Join(", ", shownLocations.Select(location =>
                      McpTextPrimitives.FormatSpan(location.DocumentPath, location.StartLine, location.EndLine))))
                  .Append('\n');
            }
            if (candidate.IncomingEdgeSummary.LiveWeak > 0)
            {
                sb.Append("  weak_incoming: ").Append(candidate.IncomingEdgeSummary.LiveWeak.ToString(CultureInfo.InvariantCulture))
                  .Append(" (")
                  .Append(string.Join(",", candidate.IncomingEdgeSummary.ProvenanceBreakdown
                      .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                      .Select(static pair => $"{pair.Key}={pair.Value.ToString(CultureInfo.InvariantCulture)}")))
                  .Append(")\n");
            }
            foreach (var uncertainty in candidate.Uncertainties)
            {
                sb.Append("  uncertainty: ").Append(uncertainty.RelationshipKind).Append(": ")
                  .Append(McpTextPrimitives.SanitizeInline(uncertainty.Description)).Append('\n');
            }
        }
        sb.Append(McpTextPrimitives.FormatPageLine(PageEnvelope.Keyset(
            page.Candidates.Count,
            page.DeadCount + page.UncertainCount + page.UnresolvedCount,
            page.NextCursor,
            page.PageEnd,
            page.ConsumedBefore)));
        return McpTextPrimitives.Finish(sb);
    }
}
