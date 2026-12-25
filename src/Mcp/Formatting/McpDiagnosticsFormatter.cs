using System.Globalization;
using System.Text;
using Lurp.Handlers;
using Lurp.Shared;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal static class McpDiagnosticsFormatter
{
    internal static string Format(
        string snapshotId,
        FreshnessStamp freshness,
        bool isActive,
        bool analyzersSkipped,
        IReadOnlyList<SurfacePayloads.DiagnosticPayload> diagnostics,
        PageEnvelope page)
    {
        var sb = new StringBuilder();
        sb.Append("diagnostics");
        McpTextPrimitives.AppendFreshnessHeader(sb, snapshotId, freshness, isActive);
        if (analyzersSkipped)
            sb.Append(" analyzers_skipped");
        sb.Append('\n');
        foreach (var diagnostic in diagnostics)
        {
            sb.Append(diagnostic.severity).Append(' ').Append(diagnostic.id);
            if (!string.IsNullOrEmpty(diagnostic.project_name))
                sb.Append(" [").Append(diagnostic.project_name).Append(']');
            if (!string.IsNullOrEmpty(diagnostic.document_path))
            {
                sb.Append(' ').Append(diagnostic.document_path);
                if (diagnostic.start_line.HasValue)
                {
                    sb.Append(':').Append(diagnostic.start_line.Value.ToString(CultureInfo.InvariantCulture));
                    if (diagnostic.start_column.HasValue)
                        sb.Append(':').Append(diagnostic.start_column.Value.ToString(CultureInfo.InvariantCulture));
                    if (diagnostic.end_line.HasValue)
                    {
                        sb.Append('-').Append(diagnostic.end_line.Value.ToString(CultureInfo.InvariantCulture));
                        if (diagnostic.end_column.HasValue)
                            sb.Append(':').Append(diagnostic.end_column.Value.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            if (diagnostic.in_snapshot == false)
                sb.Append(" [external]");
            sb.Append(": ").Append(McpTextPrimitives.SanitizeInline(diagnostic.message)).Append('\n');
        }
        sb.Append(McpTextPrimitives.FormatPageLine(page));
        return McpTextPrimitives.Finish(sb);
    }
}
