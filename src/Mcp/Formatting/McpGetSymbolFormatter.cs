using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal sealed record RenderedSourceSegment(string DocumentPath, int StartLine, int EndLine, string Text);

internal sealed record RenderedSymbolItem(
    IndexedSymbolInfo? Info,
    IReadOnlyList<string> Requested,
    string? Error,
    IReadOnlyList<DeclarationLocation> Locations,
    IReadOnlyList<SurfacePayloads.AnnotationPayload> Annotations,
    IReadOnlyList<RenderedSourceSegment>? SourceSegments,
    bool SourceTruncated,
    string? ContinueDocument,
    int? ContinueStartLine);

internal static class McpGetSymbolFormatter
{
    internal static string FormatSymbols(
        string snapshotId,
        FreshnessStamp freshness,
        bool isActive,
        bool isBatch,
        IReadOnlyList<RenderedSymbolItem> items,
        PageEnvelope page,
        IReadOnlySet<string>? collidingDocIds,
        string? navigateDocument = null,
        NavigationTarget? navigateTarget = null)
    {
        var sb = new StringBuilder();
        sb.Append("symbol");
        McpTextPrimitives.AppendFreshnessHeader(sb, snapshotId, freshness, isActive);
        if (navigateDocument is not null)
        {
            sb.Append(" mode=navigate file=").Append(McpTextPrimitives.QuoteIfNeeded(navigateDocument));
            sb.Append('\n');
            if (navigateTarget is null)
            {
                sb.Append("target: none\n");
                sb.Append(McpTextPrimitives.FormatPageLine(PageEnvelope.Keyset(0, 0, null, null, 0)));
                return McpTextPrimitives.Finish(sb);
            }
            sb.Append("target: ")
              .Append(McpTextPrimitives.FormatSymbolId(navigateTarget.SymbolId, collidingDocIds))
              .Append(' ').Append(navigateTarget.DocumentPath)
              .Append(':').Append(navigateTarget.StartLine.ToString(CultureInfo.InvariantCulture))
              .Append('-').Append(navigateTarget.EndLine.ToString(CultureInfo.InvariantCulture))
              .Append('\n');
        }
        else
        {
            sb.Append('\n');
        }

        foreach (var item in items)
        {
            if (item.Error is not null)
            {
                var requested = item.Requested.Count > 0
                    ? string.Join(", ", item.Requested.Select(static r => McpTextPrimitives.QuoteIfNeeded(r)))
                    : "\"\"";
                sb.Append("item_error requested=").Append(requested)
                  .Append(": ").Append(McpTextPrimitives.SanitizeInline(item.Error)).Append('\n');
                continue;
            }

            var info = item.Info!;
            sb.Append("item ").Append(McpTextPrimitives.FormatSymbolId(info.SymbolId.Value, collidingDocIds))
              .Append(" kind=").Append(info.Kind.ToString());
            if (info.FullyQualifiedName is not null)
                sb.Append(" name=").Append(McpTextPrimitives.QuoteIfNeeded(McpTextPrimitives.StripGlobal(info.FullyQualifiedName)));
            var project = McpTextPrimitives.SimpleAssemblyName(info.SymbolId.AssemblyIdentity);
            if (!string.IsNullOrEmpty(project))
                sb.Append(" project=").Append(McpTextPrimitives.QuoteIfNeeded(project));
            if (info.IsPartial)
                sb.Append(" partial");
            if (info.DeclarationCount != 1)
                sb.Append(" decls=").Append(info.DeclarationCount.ToString(CultureInfo.InvariantCulture));
            sb.Append('\n');

            if (isBatch)
            {
                sb.Append("  requested: ")
                  .Append(string.Join(", ", item.Requested.Select(static r => McpTextPrimitives.QuoteIfNeeded(r))))
                  .Append('\n');
            }

            foreach (var location in item.Locations)
            {
                sb.Append("  loc: ").Append(location.DocumentPath)
                  .Append(':').Append(location.StartLine.ToString(CultureInfo.InvariantCulture))
                  .Append(':').Append(location.StartColumn.ToString(CultureInfo.InvariantCulture))
                  .Append('-').Append(location.EndLine.ToString(CultureInfo.InvariantCulture))
                  .Append(':').Append(location.EndColumn.ToString(CultureInfo.InvariantCulture));
                if (location.IsGenerated)
                    sb.Append(" [gen]");
                sb.Append('\n');
            }

            AppendMetadata(sb, info.MetadataJson, info.SymbolId.Value);

            foreach (var annotation in item.Annotations)
            {
                sb.Append("  note: [").Append(annotation.kind).Append("] ")
                  .Append(McpTextPrimitives.SanitizeInline(annotation.value));
                if (!string.IsNullOrEmpty(annotation.document_path))
                    sb.Append(" (").Append(annotation.document_path).Append(')');
                sb.Append('\n');
            }

            if (item.SourceSegments is not null)
            {
                foreach (var segment in item.SourceSegments)
                {
                    sb.Append("source ").Append(segment.DocumentPath)
                      .Append(':').Append(segment.StartLine.ToString(CultureInfo.InvariantCulture))
                      .Append('-').Append(segment.EndLine.ToString(CultureInfo.InvariantCulture))
                      .Append(":\n");
                    McpTextPrimitives.AppendNumberedSource(sb, segment.Text, segment.StartLine);
                }
            }

            if (item.SourceTruncated)
            {
                sb.Append("source_truncated: true\n");
                sb.Append(McpTextPrimitives.FormatContinue("lurp_get_symbol", [
                    ("file", item.ContinueDocument ?? string.Empty),
                    ("start_line", item.ContinueStartLine ?? 1)
                ])).Append('\n');
            }
        }

        sb.Append(McpTextPrimitives.FormatPageLine(page));
        return McpTextPrimitives.Finish(sb);
    }

    internal static string FormatOutline(
        string snapshotId,
        FreshnessStamp freshness,
        bool isActive,
        string document,
        IReadOnlyList<DeclarationOutlineEntry> declarations,
        PageEnvelope page,
        IReadOnlySet<string>? collidingDocIds)
    {
        var sb = new StringBuilder();
        sb.Append("outline");
        McpTextPrimitives.AppendFreshnessHeader(sb, snapshotId, freshness, isActive);
        sb.Append(" file=").Append(McpTextPrimitives.QuoteIfNeeded(document)).Append('\n');
        foreach (var declaration in declarations)
        {
            sb.Append(declaration.Kind).Append(' ')
              .Append(McpTextPrimitives.FormatSymbolId(declaration.SymbolId, collidingDocIds))
              .Append(' ').Append(declaration.StartLine.ToString(CultureInfo.InvariantCulture))
              .Append('-').Append(declaration.EndLine.ToString(CultureInfo.InvariantCulture));
            if (declaration.SignatureStartLine is { } sig && sig != declaration.StartLine)
                sb.Append(" sig=").Append(sig.ToString(CultureInfo.InvariantCulture));
            if (declaration.NameStartLine is { } name && name != declaration.StartLine)
                sb.Append(" name=").Append(name.ToString(CultureInfo.InvariantCulture));
            if (declaration.IsPartial)
                sb.Append(" partial");
            if (declaration.IsGenerated)
                sb.Append(" [gen]");
            sb.Append('\n');
        }
        sb.Append(McpTextPrimitives.FormatPageLine(page));
        return McpTextPrimitives.Finish(sb);
    }

    internal static string FormatLineWindow(
        string snapshotId,
        FreshnessStamp freshness,
        bool isActive,
        string document,
        int startLine,
        int endLine,
        int totalLines,
        string sourceText,
        bool truncated,
        int? continueStartLine,
        int? continueEndLine)
    {
        var sb = new StringBuilder();
        sb.Append("source");
        McpTextPrimitives.AppendFreshnessHeader(sb, snapshotId, freshness, isActive);
        sb.Append(" file=").Append(McpTextPrimitives.QuoteIfNeeded(document))
          .Append(" lines=").Append(startLine.ToString(CultureInfo.InvariantCulture))
          .Append('-').Append(endLine.ToString(CultureInfo.InvariantCulture))
          .Append('/').Append(totalLines.ToString(CultureInfo.InvariantCulture));
        if (truncated)
            sb.Append(" truncated");
        sb.Append('\n');
        McpTextPrimitives.AppendNumberedSource(sb, sourceText, startLine);
        if (truncated)
        {
            if (sb.Length > 0 && sb[^1] != '\n')
                sb.Append('\n');
            var arguments = new List<(string Key, object? Value)>
            {
                ("file", document),
                ("start_line", continueStartLine ?? endLine + 1)
            };
            if (continueEndLine.HasValue)
                arguments.Add(("end_line", continueEndLine.Value));
            sb.Append(McpTextPrimitives.FormatContinue("lurp_get_symbol", arguments)).Append('\n');
        }
        return McpTextPrimitives.Finish(sb);
    }

    private static void AppendMetadata(StringBuilder sb, string? metadataJson, string symbolId)
    {
        var metadata = SymbolMetadata.Parse(metadataJson, symbolId);
        if (metadata is not { ValueKind: JsonValueKind.Object } obj)
            return;

        var signature = string.Empty;
        if (obj.TryGetProperty(SymbolMetadataKeys.Signature, out var sig)
            && sig.ValueKind == JsonValueKind.String)
            signature = sig.GetString() ?? string.Empty;
        if (!string.IsNullOrEmpty(signature))
            sb.Append("  sig: ").Append(McpTextPrimitives.SanitizeInline(McpTextPrimitives.StripGlobal(signature))).Append('\n');

        var accessibility = obj.TryGetProperty(SymbolMetadataKeys.Accessibility, out var acc) && acc.ValueKind == JsonValueKind.String
            ? acc.GetString()
            : null;

        var meta = new StringBuilder();
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, SymbolMetadataKeys.Signature, StringComparison.Ordinal))
                continue;
            var value = prop.Value;
            if (value.ValueKind == JsonValueKind.False)
                continue;
            if (value.ValueKind == JsonValueKind.True)
            {
                meta.Append(' ').Append(prop.Name);
                continue;
            }
            if (value.ValueKind == JsonValueKind.Null)
            {
                if (string.Equals(prop.Name, SymbolMetadataKeys.ConstantValue, StringComparison.Ordinal))
                    meta.Append(' ').Append(prop.Name).Append("=null");
                continue;
            }
            if (value.ValueKind == JsonValueKind.Array)
            {
                var count = 0;
                foreach (var _ in value.EnumerateArray())
                    count++;
                if (count == 0)
                    continue;
                var items = value.EnumerateArray().Select(static e =>
                    McpTextPrimitives.StripGlobal(e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()));
                meta.Append(' ').Append(prop.Name).Append('=')
                    .Append(McpTextPrimitives.QuoteIfNeeded(string.Join(",", items)));
                continue;
            }
            if (string.Equals(prop.Name, SymbolMetadataKeys.EffectiveAccessibility, StringComparison.Ordinal)
                && value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString(), accessibility, StringComparison.Ordinal))
                continue;
            var rendered = value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : value.GetRawText();
            meta.Append(' ').Append(prop.Name).Append('=')
                .Append(McpTextPrimitives.QuoteIfNeeded(McpTextPrimitives.StripGlobal(rendered)));
        }

        if (meta.Length > 0)
            sb.Append("  meta:").Append(meta).Append('\n');
    }
}
