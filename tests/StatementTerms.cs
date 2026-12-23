using System.Text.RegularExpressions;

namespace Lurp.Tests;

internal static class StatementTerms
{
    internal sealed record Terms(
        int OpenPragmas, int SchemaProbes, int SnapshotBinding, int Resolutions, int SymbolBatches,
        int SpanReads, int DocumentReads, int IncomingPreCounts, int IncomingPages, int LaterKinds,
        int GeneratedBatches, int OutgoingPreCounts, int OutgoingPages, int SiteReads, int FreshnessReads,
        int BindingReads, int Unknown, int Total, int SnapshotStatusReads = 0, int AnnotationReads = 0, int SemanticChangeReads = 0, int GraphQueries = 0, int SourceSpanReads = 0)
    {
        internal static Terms Expected(int callers)
        {
            var pages = Math.Max(1, (callers + 255) / 256) + 2;
            var later = callers > 256 ? 1 : 0;
            var sites = Math.Max(1, (callers + 1999) / 2000);
            return new Terms(0, 2, 3, 1, 1, 1, 1, 1, pages, later, 2, 1, 2, sites, 5, 1, 0,
                0 + 2 + 3 + 1 + 1 + 1 + 1 + 1 + pages + later + 2 + 1 + 2 + sites + 5 + 1);
        }
    }

    internal static Terms ImpactTerms(int callers)
    {
        var pages = Math.Max(1, (callers + 255) / 256) + 1;
        var later = callers > 256 ? 1 : 0;
        const int declaringTypeEdgeRead = 1;
        const int declaringTypeMetadataRead = 1;
        return new Terms(0, 2, 0, 1, 2 + declaringTypeMetadataRead, 0, 0, 0, pages + declaringTypeEdgeRead, later, 0, 0, 0, 1, 5, 0, 0,
            13 + pages + later + declaringTypeEdgeRead + declaringTypeMetadataRead, 1, 0, 1);
    }

    internal static Terms Classify(List<string> statements)
    {
        var openPragmas = 0;
        var schema = 0;
        var snapshotBinding = 0;
        var resolutions = 0;
        var symbolBatches = 0;
        var spanReads = 0;
        var documentReads = 0;
        var incomingPreCounts = 0;
        var incomingPages = 0;
        var laterKinds = 0;
        var generatedBatches = 0;
        var outgoingPreCounts = 0;
        var outgoingPages = 0;
        var siteReads = 0;
        var freshnessReads = 0;
        var bindingReads = 0;
        var snapshotStatusReads = 0;
        var annotationReads = 0;
        var semanticChangeReads = 0;
        var graphQueries = 0;
        var sourceSpanReads = 0;
        var unknown = 0;
        foreach (var raw in statements)
        {
            var sql = Regex.Replace(raw, @"\s+", " ").Trim();
            if (sql.StartsWith("PRAGMA ", StringComparison.Ordinal))
            {
                openPragmas++;
                continue;
            }
            if (sql.Contains("FROM sqlite_master WHERE type='table' AND name='schema_metadata'", StringComparison.Ordinal) ||
                sql.Contains("SELECT version FROM schema_metadata", StringComparison.Ordinal))
            {
                schema++;
                continue;
            }
            if (sql.Contains("FROM snapshot_pins sp", StringComparison.Ordinal) ||
                sql.Contains("SELECT snapshot_id FROM snapshots WHERE status = 'complete'", StringComparison.Ordinal))
            {
                snapshotBinding++;
                continue;
            }
            if (sql.Contains("FROM symbols s JOIN snapshot_symbols ss", StringComparison.Ordinal) &&
                !sql.Contains("json_each(", StringComparison.Ordinal) &&
                (sql.Contains("AND ss.fqn =", StringComparison.Ordinal) ||
                 sql.Contains("AND s.doc_comment_id =", StringComparison.Ordinal) ||
                 sql.Contains("AND s.symbol_id =", StringComparison.Ordinal)))
            {
                resolutions++;
                continue;
            }
            if (sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal) &&
                sql.Contains("FROM json_each(", StringComparison.Ordinal))
            {
                symbolBatches++;
                continue;
            }
            if (sql.Contains("SELECT d.symbol_id, d.document_version_id, doc.relative_path", StringComparison.Ordinal))
            {
                spanReads++;
                continue;
            }
            if (sql.Contains("WITH requested AS (", StringComparison.Ordinal))
            {
                documentReads++;
                continue;
            }
            if (sql.Contains("SELECT COUNT(*) FROM json_each(", StringComparison.Ordinal) &&
                sql.Contains("INDEXED BY idx_edges_target_kind_source", StringComparison.Ordinal))
            {
                incomingPreCounts++;
                continue;
            }
            if (sql.Contains("SELECT COUNT(*) FROM json_each(", StringComparison.Ordinal) &&
                sql.Contains("INDEXED BY ux_edges_relation", StringComparison.Ordinal))
            {
                outgoingPreCounts++;
                continue;
            }
            if (sql.Contains("FROM edges WHERE snapshot_id =", StringComparison.Ordinal) &&
                sql.Contains("ORDER BY target_symbol_id, kind, source_symbol_id", StringComparison.Ordinal))
            {
                if (sql.Contains("AND target_symbol_id =", StringComparison.Ordinal) &&
                    !sql.Contains("AND source_symbol_id >", StringComparison.Ordinal))
                    laterKinds++;
                else
                    incomingPages++;
                continue;
            }
            if (sql.Contains("FROM edges WHERE snapshot_id =", StringComparison.Ordinal) &&
                sql.Contains("ORDER BY source_symbol_id, target_symbol_id, kind", StringComparison.Ordinal))
            {
                outgoingPages++;
                continue;
            }
            if (sql.Contains("SELECT ss.symbol_id, COALESCE(d.is_generated, 0) = 0", StringComparison.Ordinal))
            {
                generatedBatches++;
                continue;
            }
            if (sql.Contains("FROM json_each(", StringComparison.Ordinal) &&
                sql.Contains("es.document_path", StringComparison.Ordinal))
            {
                siteReads++;
                continue;
            }
            if (sql.Contains("SELECT d.relative_path, dv.document_version_id, length(dv.content)", StringComparison.Ordinal))
            {
                spanReads++;
                continue;
            }
            if (sql.Contains("FROM binding_incompleteness WHERE snapshot_id =", StringComparison.Ordinal))
            {
                bindingReads++;
                continue;
            }
            if (sql.StartsWith("SELECT status FROM snapshots WHERE snapshot_id =", StringComparison.Ordinal))
            {
                snapshotStatusReads++;
                continue;
            }
            if (sql.Contains("SELECT annotation_id, symbol_id, kind, value, document_path FROM (", StringComparison.Ordinal))
            {
                annotationReads++;
                continue;
            }
            if (sql.Contains("FROM semantic_changes", StringComparison.Ordinal))
            {
                semanticChangeReads++;
                continue;
            }
            if (sql.Contains("WITH roots(scope_id) AS", StringComparison.Ordinal))
            {
                graphQueries++;
                continue;
            }
            if (sql.StartsWith("SELECT d.symbol_id, d.document_version_id, d.full_start, d.full_end FROM json_each(", StringComparison.Ordinal))
            {
                sourceSpanReads++;
                continue;
            }
            if (sql.Contains("FROM snapshots s JOIN workspaces w", StringComparison.Ordinal) ||
                sql.Contains("FROM project_references pr JOIN projects p", StringComparison.Ordinal) ||
                sql.Contains("FROM projects WHERE snapshot_id =", StringComparison.Ordinal) ||
                sql.Contains("FROM snapshot_build_inputs WHERE snapshot_id =", StringComparison.Ordinal) ||
                sql.Contains("FROM snapshot_documents sd JOIN document_versions dv", StringComparison.Ordinal))
            {
                freshnessReads++;
                continue;
            }
            unknown++;
        }

        return new Terms(openPragmas, schema, snapshotBinding, resolutions, symbolBatches, spanReads,
            documentReads, incomingPreCounts, incomingPages, laterKinds, generatedBatches, outgoingPreCounts,
            outgoingPages, siteReads, freshnessReads, bindingReads, unknown, statements.Count,
            snapshotStatusReads, annotationReads, semanticChangeReads, graphQueries, sourceSpanReads);
    }


    internal static List<string> Normalize(IEnumerable<string> statements) =>
        statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()).ToList();

    internal static string Describe(List<string> statements) =>
        string.Join(Environment.NewLine + "---" + Environment.NewLine, statements.Select(static sql => Regex.Replace(sql, @"\s+", " ").Trim()));
}
