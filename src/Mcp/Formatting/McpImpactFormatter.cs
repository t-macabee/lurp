using System.Globalization;
using System.Text;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpImpactFormatter
{
    internal static string Format(ImpactResponse response, FreshnessStamp freshness, bool isActive, IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        sb.Append("impact");
        McpTextPrimitives.AppendFreshnessHeader(sb, response.snapshot_id, freshness, isActive);
        sb.Append(" symbol=").Append(McpTextPrimitives.FormatSymbolId(response.symbol_id, collidingDocIds))
          .Append(" direction=").Append(response.direction)
          .Append(" max_depth=").Append(response.max_depth.ToString(CultureInfo.InvariantCulture));
        if (response.limit.HasValue)
            sb.Append(" limit=").Append(response.limit.Value.ToString(CultureInfo.InvariantCulture));
        if (response.frontier_count > 0)
            sb.Append(" frontier=").Append(response.frontier_count.ToString(CultureInfo.InvariantCulture));
        sb.Append('\n');

        if (response.implementers_total.HasValue)
        {
            var implementers = response.implementers ?? [];
            sb.Append("implementers (").Append(implementers.Count.ToString(CultureInfo.InvariantCulture))
              .Append('/').Append(response.implementers_total.Value.ToString(CultureInfo.InvariantCulture)).Append("):\n");
            foreach (var implementer in implementers)
            {
                sb.Append("  ").Append(McpTextPrimitives.FormatSymbolId(implementer.symbol_id, collidingDocIds))
                  .Append(McpTextPrimitives.FormatProvenanceTag(implementer.provenance));
                if (!string.IsNullOrEmpty(implementer.document))
                {
                    sb.Append(' ').Append(implementer.document);
                    if (implementer.line.HasValue)
                        sb.Append(':').Append(implementer.line.Value.ToString(CultureInfo.InvariantCulture));
                }
                sb.Append('\n');
            }
        }

        if (response.groups is not null)
        {
            var total = response.group_count_total ?? response.groups.Count;
            sb.Append("groups (").Append(response.groups.Count.ToString(CultureInfo.InvariantCulture))
              .Append('/').Append(total.ToString(CultureInfo.InvariantCulture));
            if (response.groups_truncated == true)
                sb.Append(" truncated");
            sb.Append("):\n");
            foreach (var group in response.groups)
            {
                sb.Append("  ").Append(McpTextPrimitives.FormatSymbolId(group.first_hop_source_symbol_id, collidingDocIds))
                  .Append(" ->").Append(group.edge_kind).Append(' ')
                  .Append(McpTextPrimitives.FormatSymbolId(group.first_hop_target_symbol_id, collidingDocIds))
                  .Append(McpTextPrimitives.FormatProvenanceTag(group.provenance))
                  .Append(" symbols=").Append(group.symbol_count.ToString(CultureInfo.InvariantCulture))
                  .Append(" max_depth=").Append(group.max_depth.ToString(CultureInfo.InvariantCulture))
                  .Append('\n');
            }
        }

        if (response.semantic_causes.Count > 0 || response.semantic_causes_truncated)
        {
            sb.Append("semantic_causes");
            if (response.semantic_causes_truncated)
                sb.Append(" (truncated)");
            sb.Append(":\n");
            foreach (var cause in response.semantic_causes)
                McpTextPrimitives.AppendSemanticCause(sb, cause, collidingDocIds);
        }

        if (response.hops.Count > 0)
        {
            sb.Append("hops:\n");
            for (var i = 0; i < response.hops.Count; i++)
            {
                var hop = response.hops[i];
                sb.Append("  [").Append(i.ToString(CultureInfo.InvariantCulture)).Append("] ")
                  .Append(McpTextPrimitives.FormatSymbolId(hop.source_symbol_id, collidingDocIds))
                  .Append(" ->").Append(hop.edge_kind).Append(' ')
                  .Append(McpTextPrimitives.FormatSymbolId(hop.target_symbol_id, collidingDocIds))
                  .Append(McpTextPrimitives.FormatProvenanceTag(hop.provenance));
                if (!string.IsNullOrEmpty(hop.source_document))
                {
                    sb.Append(' ').Append(hop.source_document);
                    if (hop.source_line.HasValue)
                    {
                        sb.Append(':').Append(hop.source_line.Value.ToString(CultureInfo.InvariantCulture));
                        if (hop.source_end_line.HasValue && hop.source_end_line.Value != hop.source_line.Value)
                            sb.Append('-').Append(hop.source_end_line.Value.ToString(CultureInfo.InvariantCulture));
                    }
                }
                if (hop.site_count != 1)
                    sb.Append(" sites=").Append(hop.site_count.ToString(CultureInfo.InvariantCulture));
                if (hop.sites.Count > 1)
                {
                    sb.Append(" (")
                      .Append(string.Join(", ", hop.sites.Select(static s =>
                          $"{s.Document}:{s.Line.ToString(CultureInfo.InvariantCulture)}")))
                      .Append(')');
                }
                sb.Append('\n');
            }
        }

        if (response.symbols.Count > 0)
        {
            sb.Append("symbols:\n");
            foreach (var symbol in response.symbols)
            {
                sb.Append("  ").Append(McpTextPrimitives.FormatSymbolId(symbol.symbol_id, collidingDocIds))
                  .Append(" depth=").Append(symbol.depth.ToString(CultureInfo.InvariantCulture));
                if (symbol.shortest_path_count != 1)
                    sb.Append(" paths=").Append(symbol.shortest_path_count.ToString(CultureInfo.InvariantCulture));
                if (symbol.frontier)
                    sb.Append(" frontier");
                sb.Append(" via=").Append(string.Join(",", symbol.witness_path.hop_indexes.Select(static i => i.ToString(CultureInfo.InvariantCulture))));
                sb.Append('\n');
            }
        }

        sb.Append(McpTextPrimitives.FormatPageLine(response.page));
        return McpTextPrimitives.Finish(sb);
    }
}
