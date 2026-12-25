using System.Globalization;
using System.Text;
using Lurp.Handlers;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpContextFormatter
{
    internal static string Format(ContextCapsule capsule, FreshnessStamp freshness, bool isActive, IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        var anchor = capsule.Anchor;
        sb.Append("context");
        McpTextPrimitives.AppendFreshnessHeader(sb, capsule.SnapshotId, freshness, isActive);
        sb.Append(" intent=").Append(anchor.Intent)
          .Append(" budget=").Append(capsule.Budget.ToString(CultureInfo.InvariantCulture));
        if (capsule.Truncated)
            sb.Append(" truncated");
        sb.Append('\n');

        sb.Append("anchor: ").Append(anchor.Kind).Append(' ')
          .Append(McpTextPrimitives.FormatSymbolId(anchor.SymbolId, collidingDocIds));
        if (!string.IsNullOrEmpty(anchor.FullyQualifiedName))
            sb.Append(" name=").Append(McpTextPrimitives.QuoteIfNeeded(McpTextPrimitives.StripGlobal(anchor.FullyQualifiedName)));
        if (anchor.MaxHops > 0)
            sb.Append(" max_hops=").Append(anchor.MaxHops.ToString(CultureInfo.InvariantCulture));
        sb.Append('\n');
        foreach (var location in anchor.Locations)
        {
            sb.Append("  loc: ").Append(McpTextPrimitives.FormatSpan(location.DocumentPath, location.StartLine, location.EndLine));
            if (location.IsGenerated)
                sb.Append(" [gen]");
            sb.Append('\n');
        }
        if (!string.IsNullOrEmpty(anchor.Source) && anchor.Locations.Count > 0)
        {
            var location = anchor.Locations[0];
            sb.Append("source ").Append(location.DocumentPath).Append(':')
              .Append(location.StartLine.ToString(CultureInfo.InvariantCulture)).Append(":\n");
            McpTextPrimitives.AppendNumberedSource(sb, anchor.Source, location.StartLine);
        }
        if (anchor.Locations.Count > 0
            && capsule.OmittedTiers.Any(static t => t.Category == "anchor" && t.Reason is "summarized" or "budget_exhausted"))
        {
            var location = anchor.Locations[0];
            var shownLines = 0;
            if (!string.IsNullOrEmpty(anchor.Source))
            {
                var sourceLines = McpTextPrimitives.SplitSourceLines(anchor.Source);
                shownLines = sourceLines.Count;
                if (shownLines > 0 && sourceLines[^1] == ContextAssembler.SourceTruncationMarkerLine)
                    shownLines--;
            }
            var nextLine = Math.Min(location.EndLine, location.StartLine + Math.Max(0, shownLines));
            var anchorArgs = new List<(string Key, object? Value)>
            {
                ("file", location.DocumentPath),
                ("start_line", nextLine)
            };
            if (location.EndLine >= nextLine)
                anchorArgs.Add(("end_line", location.EndLine));
            sb.Append("  ").Append(McpTextPrimitives.FormatContinue("lurp_get_symbol", anchorArgs)).Append('\n');
        }

        foreach (var name in ContextAssembler.MappedSectionNames)
        {
            var section = SectionFor(capsule, name);
            if (section is null)
                continue;
            if (section.Rows.Count == 0 && section.Sources.Count == 0 && section.ContinueWith.Count == 0 && (section.Total ?? 0) == 0)
                continue;
            sb.Append(name).Append(" (").Append(section.Returned.ToString(CultureInfo.InvariantCulture));
            if (section.Total.HasValue)
                sb.Append('/').Append(section.Total.Value.ToString(CultureInfo.InvariantCulture));
            if (section.Remaining is > 0)
                sb.Append(" remaining=").Append(section.Remaining.Value.ToString(CultureInfo.InvariantCulture));
            if (!section.Exact)
                sb.Append(" lower_bound");
            sb.Append("):\n");
            foreach (var row in section.Rows)
                McpQueryFormatter.AppendRow(sb, row, collidingDocIds, "  ");
            foreach (var source in section.Sources)
                McpQueryFormatter.AppendSource(sb, source);
            foreach (var continuation in section.ContinueWith)
            {
                var args = new List<(string Key, object? Value)>();
                foreach (var pair in continuation.Arguments)
                {
                    var value = pair.Value;
                    if (pair.Key == "symbol" && value is string symbolArg)
                        value = McpTextPrimitives.CompactSymbolId(symbolArg, collidingDocIds);
                    args.Add((pair.Key, value));
                }
                sb.Append("  ").Append(McpTextPrimitives.FormatContinue(continuation.Tool, args)).Append('\n');
            }
        }

        if (capsule.RelevantTests.Count > 0)
        {
            sb.Append("relevant_tests (").Append(capsule.RelevantTests.Count.ToString(CultureInfo.InvariantCulture)).Append("):\n");
            foreach (var item in capsule.RelevantTests)
            {
                sb.Append("  ").Append(McpTextPrimitives.FormatSymbolId(item.SymbolId, collidingDocIds))
                  .Append(" (").Append(item.Kind).Append(") ").Append(item.EdgeKind)
                  .Append(McpTextPrimitives.FormatProvenanceTag(item.Provenance));
                AppendItemLocation(sb, item.DocumentPath, item.StartLine, item.EndLine);
                sb.Append('\n');
            }
        }
        else if (capsule.RelevantTestsTotal is > 0 and var relevantTestsTotal)
        {
            sb.Append("relevant_tests (0/")
              .Append(relevantTestsTotal.ToString(CultureInfo.InvariantCulture))
              .Append(" remaining=")
              .Append(relevantTestsTotal.ToString(CultureInfo.InvariantCulture))
              .Append("):\n");
            var args = new List<(string Key, object? Value)>
            {
                ("symbol", McpTextPrimitives.CompactSymbolId(anchor.SymbolId, collidingDocIds)),
                ("sections", "relevant_tests")
            };
            if (anchor.MaxHops != ContextRequest.DefaultMaxHops)
                args.Add(("max_hops", anchor.MaxHops));
            if (capsule.IncludeGeneratedFlag)
                args.Add(("include_generated", true));
            sb.Append("  ").Append(McpTextPrimitives.FormatContinue("lurp_context", args)).Append('\n');
        }

        if (capsule.IncomingPaths.Count > 0)
        {
            sb.Append("incoming_paths (").Append(capsule.IncomingPaths.Count.ToString(CultureInfo.InvariantCulture)).Append("):\n");
            foreach (var path in capsule.IncomingPaths)
            {
                sb.Append("  ");
                AppendHopChain(sb, path, collidingDocIds);
                sb.Append('\n');
            }
        }

        if (capsule.OutgoingPaths.Count > 0)
        {
            sb.Append("outgoing_paths (").Append(capsule.OutgoingPaths.Count.ToString(CultureInfo.InvariantCulture)).Append("):\n");
            foreach (var path in capsule.OutgoingPaths)
            {
                sb.Append("  ");
                AppendHopChain(sb, path, collidingDocIds);
                sb.Append('\n');
            }
        }

        if (capsule.Topology is { } topology)
        {
            var current = topology.Current;
            sb.Append("topology: in=").Append(current.IncomingSymbolCount.ToString(CultureInfo.InvariantCulture))
              .Append(" sym (").Append(current.IncomingWitnessPathCount.ToString(CultureInfo.InvariantCulture)).Append(" paths)")
              .Append(" out=").Append(current.OutgoingSymbolCount.ToString(CultureInfo.InvariantCulture))
              .Append(" sym (").Append(current.OutgoingWitnessPathCount.ToString(CultureInfo.InvariantCulture)).Append(" paths)")
              .Append(" hops=").Append(current.TotalHopCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        if (capsule.SemanticCauses.Count > 0)
        {
            sb.Append("semantic_causes:\n");
            foreach (var cause in capsule.SemanticCauses)
                McpTextPrimitives.AppendSemanticCause(sb, cause, collidingDocIds);
        }

        if (capsule.Constraints.Count > 0)
        {
            sb.Append("constraints:\n");
            foreach (var constraint in capsule.Constraints)
            {
                sb.Append("  [").Append(constraint.Origin);
                if (!string.IsNullOrEmpty(constraint.AnnotationKind))
                    sb.Append('/').Append(constraint.AnnotationKind);
                sb.Append("] ").Append(McpTextPrimitives.SanitizeInline(constraint.Value));
                if (!string.IsNullOrEmpty(constraint.SymbolId))
                    sb.Append(" (").Append(McpTextPrimitives.FormatSymbolId(constraint.SymbolId, collidingDocIds)).Append(')');
                sb.Append('\n');
            }
        }

        if (capsule.LikelyChangeSites.Count > 0)
        {
            sb.Append("likely_change_sites:\n");
            foreach (var site in capsule.LikelyChangeSites)
            {
                sb.Append("  #").Append(site.Rank.ToString(CultureInfo.InvariantCulture))
                  .Append(' ').Append(McpTextPrimitives.FormatSymbolId(site.SymbolId, collidingDocIds))
                  .Append(' ').Append(McpTextPrimitives.QuoteIfNeeded(site.Path))
                  .Append(" (").Append(McpTextPrimitives.SanitizeInline(site.Role)).Append(")\n");
            }
        }

        if (capsule.AffectedPublicSurfaces.Count > 0)
        {
            sb.Append("affected_public_surfaces (").Append(capsule.AffectedPublicSurfaces.Count.ToString(CultureInfo.InvariantCulture)).Append("):\n");
            foreach (var surface in capsule.AffectedPublicSurfaces)
            {
                sb.Append("  ").Append(McpTextPrimitives.FormatSymbolId(surface.SymbolId, collidingDocIds))
                  .Append(" (").Append(surface.Kind).Append(") from=").Append(surface.FromTier);
                AppendItemLocation(sb, surface.DocumentPath, surface.StartLine, surface.EndLine);
                sb.Append('\n');
            }
        }

        if (capsule.Uncertainties.Count > 0)
        {
            sb.Append("uncertainties:\n");
            foreach (var group in capsule.Uncertainties)
            {
                sb.Append("  ").Append(group.Kind).Append(" (")
                  .Append(group.Count.ToString(CultureInfo.InvariantCulture)).Append("):\n");
                foreach (var item in group.Items)
                {
                    sb.Append("    ").Append(item.RelationshipKind).Append(" [")
                      .Append(string.Join(",", item.SymbolIds.Select(id => McpTextPrimitives.FormatSymbolId(id, collidingDocIds))))
                      .Append("]: ").Append(McpTextPrimitives.SanitizeInline(item.Description)).Append('\n');
                }
            }
        }

        if (capsule.SuggestedVerification.Count > 0)
        {
            sb.Append("suggested_verification:\n");
            foreach (var suggestion in capsule.SuggestedVerification)
            {
                sb.Append("  ").Append(McpTextPrimitives.SanitizeInline(suggestion.TestName))
                  .Append(" (").Append(suggestion.Reason).Append("): ")
                  .Append(McpTextPrimitives.SanitizeInline(suggestion.Description));
                if (!string.IsNullOrEmpty(suggestion.Command))
                    sb.Append(" cmd=").Append(McpTextPrimitives.QuoteIfNeeded(suggestion.Command));
                sb.Append('\n');
            }
        }

        if (capsule.Completeness is { } completeness)
        {
            AppendCompleteness(sb, completeness);
        }

        if (capsule.OmittedTiers.Count > 0)
        {
            sb.Append("omitted_tiers: ")
              .Append(string.Join(", ", capsule.OmittedTiers.Select(static tier => $"{tier.Category}={tier.Reason}")))
              .Append('\n');
        }

        return McpTextPrimitives.Finish(sb);
    }

    private static CapsuleSection? SectionFor(ContextCapsule capsule, string name) => name switch
    {
        "contracts" => capsule.Contracts,
        "direct_callees" => capsule.DirectCallees,
        "direct_callers" => capsule.DirectCallers,
        "registered_implementations" => capsule.RegisteredImplementations,
        "surrounding_source" => capsule.SurroundingSource,
        _ => null
    };

    private static void AppendItemLocation(StringBuilder sb, string? document, int? startLine, int? endLine)
    {
        if (string.IsNullOrEmpty(document))
            return;
        sb.Append(' ').Append(document);
        if (startLine.HasValue)
        {
            sb.Append(':').Append(startLine.Value.ToString(CultureInfo.InvariantCulture));
            if (endLine.HasValue && endLine.Value != startLine.Value)
                sb.Append('-').Append(endLine.Value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void AppendHopChain(StringBuilder sb, ImpactPath path, IReadOnlySet<string>? collidingDocIds)
    {
        for (var i = 0; i < path.Hops.Count; i++)
        {
            if (i > 0)
                sb.Append(" ; ");
            var hop = path.Hops[i];
            sb.Append(McpTextPrimitives.FormatSymbolId(hop.SourceSymbolId, collidingDocIds))
              .Append(" ->").Append(hop.EdgeKind).Append(' ')
              .Append(McpTextPrimitives.FormatSymbolId(hop.TargetSymbolId, collidingDocIds))
              .Append(McpTextPrimitives.FormatProvenanceTag(hop.Provenance));
        }
    }

    private static void AppendCompleteness(StringBuilder sb, SnapshotCompleteness completeness)
    {
        sb.Append("completeness: tfms=");
        var tfms = completeness.ActiveTfms
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => $"{McpTextPrimitives.QuoteIfNeeded(pair.Key)}={McpTextPrimitives.QuoteIfNeeded(pair.Value)}");
        sb.Append(string.Join(",", tfms));
        if (completeness.SkippedAdapters.Count > 0)
            sb.Append(" skipped_adapters=").Append(McpTextPrimitives.QuoteIfNeeded(string.Join(",", completeness.SkippedAdapters)));
        if (completeness.BindingIncompletenessTotal > 0)
        {
            var summary = completeness.BindingIncompletenessSummary
                .GroupBy(static entry => entry.Reason, StringComparer.Ordinal)
                .OrderBy(static group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key}={group.Sum(static entry => entry.Count).ToString(CultureInfo.InvariantCulture)}");
            sb.Append(" incomplete=").Append(completeness.BindingIncompletenessTotal.ToString(CultureInfo.InvariantCulture))
              .Append(" (").Append(string.Join(",", summary)).Append(')');
        }
        sb.Append('\n');
        foreach (var record in completeness.BindingIncompleteness)
        {
            sb.Append("  ").Append(record.ProjectName);
            if (!string.IsNullOrEmpty(record.DocumentPath))
                sb.Append(' ').Append(record.DocumentPath);
            sb.Append(' ').Append(record.Reason).Append(": ")
              .Append(McpTextPrimitives.SanitizeInline(record.Detail ?? record.Count.ToString(CultureInfo.InvariantCulture)))
              .Append('\n');
        }
    }
}
