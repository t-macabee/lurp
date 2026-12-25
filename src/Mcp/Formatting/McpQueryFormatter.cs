using System.Globalization;
using System.Text;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpQueryFormatter
{
    internal static string Format(QueryResponse response, FreshnessStamp freshness, bool isActive, IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        sb.Append("query");
        McpTextPrimitives.AppendFreshnessHeader(sb, response.snapshot_id, freshness, isActive);
        sb.Append('\n');

        var anchor = response.anchor;
        sb.Append("anchor: ").Append(anchor.kind).Append(' ')
          .Append(McpTextPrimitives.FormatSymbolId(anchor.symbol_id, collidingDocIds));
        if (anchor.fqn is not null)
            sb.Append(" name=").Append(McpTextPrimitives.QuoteIfNeeded(McpTextPrimitives.StripGlobal(anchor.fqn)));
        if (anchor.project is not null)
            sb.Append(" project=").Append(McpTextPrimitives.QuoteIfNeeded(anchor.project));
        if (anchor.external == true)
            sb.Append(" external");
        sb.Append(" lines=").Append(anchor.line_count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrEmpty(anchor.signature))
            sb.Append("  sig: ").Append(McpTextPrimitives.SanitizeInline(McpTextPrimitives.StripGlobal(anchor.signature))).Append('\n');
        foreach (var span in anchor.spans)
            sb.Append("  loc: ").Append(McpTextPrimitives.FormatSpan(span.document, span.start_line, span.end_line)).Append('\n');

        if (response.facets is { Count: > 0 } facets)
        {
            sb.Append("facets:\n");
            foreach (var facet in facets)
            {
                sb.Append("  ").Append(facet.direction).Append(' ').Append(facet.relation)
                  .Append(": ").Append(facet.symbols.ToString(CultureInfo.InvariantCulture)).Append(" sym, ")
                  .Append(facet.relationships.ToString(CultureInfo.InvariantCulture)).Append(" rel, ")
                  .Append(facet.sites.ToString(CultureInfo.InvariantCulture)).Append(" site");
                if (!facet.exact || !facet.sites_exact)
                    sb.Append(" (lower bound)");
                sb.Append('\n');
            }
        }

        if (response.counts is { } counts)
        {
            var symbolsCount = counts.symbols;
            var relationshipsCount = counts.relationships;
            var sitesCount = counts.sites;
            sb.Append("counts: matched=")
              .Append(symbolsCount.matched.ToString(CultureInfo.InvariantCulture)).Append('/')
              .Append(relationshipsCount.matched.ToString(CultureInfo.InvariantCulture)).Append('/')
              .Append(sitesCount.matched.ToString(CultureInfo.InvariantCulture));
            if (symbolsCount.excluded != 0 || relationshipsCount.excluded != 0 || sitesCount.excluded != 0)
                sb.Append(" excl=").Append(symbolsCount.excluded.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(relationshipsCount.excluded.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(sitesCount.excluded.ToString(CultureInfo.InvariantCulture));
            sb.Append(" shown=")
              .Append(symbolsCount.shown.ToString(CultureInfo.InvariantCulture)).Append('/')
              .Append(relationshipsCount.shown.ToString(CultureInfo.InvariantCulture)).Append('/')
              .Append(sitesCount.shown.ToString(CultureInfo.InvariantCulture));
            if (symbolsCount.shortened != 0 || relationshipsCount.shortened != 0 || sitesCount.shortened != 0)
                sb.Append(" shortened=").Append(symbolsCount.shortened.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(relationshipsCount.shortened.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(sitesCount.shortened.ToString(CultureInfo.InvariantCulture));
            if (symbolsCount.remaining != 0 || relationshipsCount.remaining != 0 || sitesCount.remaining != 0)
                sb.Append(" remaining=").Append(symbolsCount.remaining.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(relationshipsCount.remaining.ToString(CultureInfo.InvariantCulture)).Append('/')
                  .Append(sitesCount.remaining.ToString(CultureInfo.InvariantCulture));
            if (!symbolsCount.exact || !relationshipsCount.exact || !sitesCount.exact)
                sb.Append(" exact=false");
            sb.Append('\n');
        }

        if (response.groups is { Count: > 0 } groups)
        {
            sb.Append("groups:\n");
            foreach (var group in groups)
            {
                sb.Append("  ").Append(group.direction);
                if (group.project is not null)
                    sb.Append(" project=").Append(McpTextPrimitives.QuoteIfNeeded(group.project));
                if (group.relation is not null)
                    sb.Append(" relation=").Append(McpTextPrimitives.QuoteIfNeeded(group.relation));
                if (!string.IsNullOrEmpty(group.dispatch_route)
                    && !string.Equals(group.dispatch_route, QueryRoutes.Direct, StringComparison.Ordinal))
                    sb.Append(" route=").Append(McpTextPrimitives.QuoteIfNeeded(group.dispatch_route));
                sb.Append(": ").Append(group.symbols.ToString(CultureInfo.InvariantCulture)).Append(" sym, ")
                  .Append(group.relationships.ToString(CultureInfo.InvariantCulture)).Append(" rel, ")
                  .Append(group.sites.ToString(CultureInfo.InvariantCulture)).Append(" site");
                if (!group.exact || !group.sites_exact)
                    sb.Append(" (lower bound)");
                sb.Append('\n');
                foreach (var row in group.rows)
                    AppendRow(sb, row, collidingDocIds, "    ");
            }
        }

        if (response.rows is { Count: > 0 } rows)
        {
            sb.Append("rows:\n");
            foreach (var row in rows)
                AppendRow(sb, row, collidingDocIds, "  ");
        }

        if (response.sources is { Count: > 0 } sources)
        {
            foreach (var source in sources)
                AppendSource(sb, source);
        }

        var unresolved = response.unresolved;
        if (unresolved.sites > 0 || unresolved.relationships > 0 || unresolved.unlocated > 0 || !unresolved.exact)
        {
            sb.Append("unresolved: ")
              .Append(unresolved.relationships.ToString(CultureInfo.InvariantCulture)).Append(" rel, ")
              .Append(unresolved.sites.ToString(CultureInfo.InvariantCulture)).Append(" site, ")
              .Append(unresolved.unlocated.ToString(CultureInfo.InvariantCulture)).Append(" unlocated");
            if (!unresolved.exact)
                sb.Append(" (lower bound)");
            sb.Append('\n');
            foreach (var entry in unresolved.by)
            {
                sb.Append("  ").Append(entry.subject);
                if (entry.form is not null)
                    sb.Append(" (").Append(entry.form).Append(')');
                sb.Append(": ").Append(entry.sites.ToString(CultureInfo.InvariantCulture)).Append(" site\n");
            }
        }

        foreach (var unmodeled in response.unmodeled)
        {
            sb.Append("unmodeled: ").Append(unmodeled.source).Append(' ').Append(unmodeled.scope)
              .Append(": ").Append(unmodeled.sites.ToString(CultureInfo.InvariantCulture)).Append(" site");
            if (!unmodeled.exact)
                sb.Append(" (lower bound)");
            if (unmodeled.reasons is { Count: > 0 })
                sb.Append(" reasons=").Append(string.Join(",", unmodeled.reasons));
            sb.Append('\n');
        }

        if (response.scan.stop_reason is not null)
        {
            sb.Append("scan_stopped: ").Append(response.scan.stop_reason)
              .Append(" examined=").Append(response.scan.examined_edges.ToString(CultureInfo.InvariantCulture))
              .Append(" pending=").Append(response.scan.pending_edges.ToString(CultureInfo.InvariantCulture))
              .Append(" nodes=").Append(response.scan.nodes.ToString(CultureInfo.InvariantCulture))
              .Append('\n');
        }

        if (response.counts != null || response.page.next_cursor != null || response.page.page_end != null)
            sb.Append(McpTextPrimitives.FormatPageLine(response.page));

        return McpTextPrimitives.Finish(sb);
    }

    internal static void AppendRow(StringBuilder sb, QueryRow row, IReadOnlySet<string>? colliding, string indent)
    {
        sb.Append(indent).Append(row.direction).Append(' ').Append(row.relation)
          .Append(McpTextPrimitives.FormatRouteToken(row.dispatch_route))
          .Append(' ').Append(McpTextPrimitives.FormatSymbolId(row.symbol.symbol_id, colliding));
        if (!string.IsNullOrEmpty(row.symbol.kind))
            sb.Append(" (").Append(row.symbol.kind).Append(')');
        sb.Append(McpTextPrimitives.FormatProvenanceTag(row.provenance));
        sb.Append(" sites=").Append(row.site_count.ToString(CultureInfo.InvariantCulture));
        if (row.unlocated)
            sb.Append(" unlocated");
        if (row.shortened == true)
            sb.Append(" shortened");
        if (row.relationship_source_id is not null)
            sb.Append(" src=").Append(McpTextPrimitives.FormatSymbolId(row.relationship_source_id, colliding));
        if (row.relationship_target_id is not null)
            sb.Append(" dst=").Append(McpTextPrimitives.FormatSymbolId(row.relationship_target_id, colliding));
        sb.Append('\n');

        if (row.sites.Count > 0)
        {
            sb.Append(indent).Append("  sites: ")
              .Append(string.Join(", ", row.sites.Select(static site =>
                  $"{site.document}:{site.line.ToString(CultureInfo.InvariantCulture)}:{site.column.ToString(CultureInfo.InvariantCulture)}-{site.end_line.ToString(CultureInfo.InvariantCulture)}:{site.end_column.ToString(CultureInfo.InvariantCulture)}")))
              .Append('\n');
        }
        foreach (var evidence in row.evidence)
        {
            sb.Append(indent).Append("  evidence: ").Append(evidence.view);
            if (evidence.source_ids is { Count: > 0 })
                sb.Append('=').Append(string.Join(",", evidence.source_ids));
            if (evidence.reason is not null)
                sb.Append(" reason=").Append(McpTextPrimitives.QuoteIfNeeded(evidence.reason));
            if (evidence.site is { } site)
                sb.Append(" site=").Append(site.ToString(CultureInfo.InvariantCulture));
            sb.Append('\n');
        }
    }

    internal static void AppendSource(StringBuilder sb, QuerySource source)
    {
        if (sb.Length > 0 && sb[^1] != '\n')
            sb.Append('\n');
        sb.Append("source ").Append(source.id).Append(' ').Append(source.document)
          .Append(':').Append(source.start_line.ToString(CultureInfo.InvariantCulture))
          .Append('-').Append(source.end_line.ToString(CultureInfo.InvariantCulture));
        if (source.ranges is { Count: > 0 })
        {
            sb.Append(" ranges=").Append(string.Join(",", source.ranges.Select(static range =>
                $"{range.start_line.ToString(CultureInfo.InvariantCulture)}-{range.end_line.ToString(CultureInfo.InvariantCulture)}{(range.delivered ? "*" : string.Empty)}")));
        }
        sb.Append(":\n");
        McpTextPrimitives.AppendNumberedSource(sb, source.text, source.start_line);
    }
}
