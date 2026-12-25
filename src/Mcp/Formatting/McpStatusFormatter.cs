using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Workspace;

namespace Lurp.Mcp.Formatting;

internal sealed record StatusDocumentFreshness(string Document, string State);

internal sealed record StatusDetailInfo(
    string? DatabasePath,
    int? SchemaVersion,
    string? LatestSnapshotId,
    JsonNode? Manifest,
    string[]? FilterProjects,
    int MaxBytes,
    string? SolutionRoot,
    string? SolutionPath,
    string? Error,
    string? ErrorMessage,
    string? Note);

internal static class McpStatusFormatter
{
    internal static string FormatUnindexed(int contractVersion, string note, StatusDetailInfo? detail)
    {
        var sb = new StringBuilder();
        sb.Append("status indexed=false contract=").Append(contractVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("note: ").Append(McpTextPrimitives.SanitizeInline(note)).Append('\n');
        if (detail is not null)
            AppendDetail(sb, detail);
        return McpTextPrimitives.Finish(sb);
    }

    internal static string FormatIndexed(
        string snapshotId,
        int contractVersion,
        bool isActive,
        bool analyzersSkipped,
        bool truncated,
        JsonElement root,
        StatusDetailInfo? detail,
        IReadOnlyList<StatusDocumentFreshness>? documentFreshness)
    {
        var state = GetString(root, "state") ?? string.Empty;
        var changedCount = GetInt(root, "changed_document_count") ?? 0;
        var freshnessTag = state == "stale" && changedCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"stale ({changedCount} modified)")
            : state;

        var sb = new StringBuilder();
        sb.Append("status snapshot=").Append(snapshotId)
          .Append(" contract=").Append(contractVersion.ToString(CultureInfo.InvariantCulture))
          .Append(" freshness=").Append(freshnessTag);
        if (!isActive)
            sb.Append(" historical");
        if (analyzersSkipped)
            sb.Append(" analyzers_skipped");
        if (truncated)
            sb.Append(" truncated");
        sb.Append('\n');

        sb.Append("freshness_detail: state=").Append(state)
          .Append(" method=").Append(GetString(root, "method") ?? string.Empty)
          .Append(" scope=").Append(GetString(root, "scope") ?? string.Empty);
        if (root.TryGetProperty("is_fresh", out var isFresh)
            && isFresh.ValueKind is JsonValueKind.True or JsonValueKind.False)
            sb.Append(" is_fresh=").Append(isFresh.GetBoolean() ? "true" : "false");
        sb.Append(" changed=").Append(changedCount.ToString(CultureInfo.InvariantCulture));
        if (root.TryGetProperty("mismatches_total", out var mismatchesTotal)
            && mismatchesTotal.ValueKind == JsonValueKind.Number)
            sb.Append(" mismatches_total=").Append(mismatchesTotal.GetInt32().ToString(CultureInfo.InvariantCulture));
        if (root.TryGetProperty("changed_documents_sample_truncated", out var sampleTruncated)
            && sampleTruncated.ValueKind == JsonValueKind.True)
            sb.Append(" sample_truncated");
        if (root.TryGetProperty("mismatches_truncated", out var mismatchesTruncated)
            && mismatchesTruncated.ValueKind == JsonValueKind.True)
            sb.Append(" mismatches_truncated");
        sb.Append('\n');

        if (root.TryGetProperty("full_check_error", out var fullCheckError)
            && fullCheckError.ValueKind == JsonValueKind.String)
            sb.Append("full_check_error: ").Append(McpTextPrimitives.SanitizeInline(fullCheckError.GetString())).Append('\n');

        if (root.TryGetProperty("changed_documents_sample", out var sample)
            && sample.ValueKind == JsonValueKind.Array
            && sample.GetArrayLength() > 0)
        {
            sb.Append("changed_documents:\n");
            foreach (var document in sample.EnumerateArray())
            {
                if (document.ValueKind == JsonValueKind.String)
                    sb.Append("  ").Append(document.GetString()).Append('\n');
            }
        }

        if (root.TryGetProperty("mismatches", out var mismatches)
            && mismatches.ValueKind == JsonValueKind.Array
            && mismatches.GetArrayLength() > 0)
        {
            sb.Append("mismatches:\n");
            foreach (var mismatch in mismatches.EnumerateArray())
            {
                var kind = GetString(mismatch, "kind") ?? string.Empty;
                var document = GetString(mismatch, "document");
                var description = GetString(mismatch, "description") ?? string.Empty;
                var detailText = GetString(mismatch, "detail");
                sb.Append("  ").Append(kind);
                if (!string.IsNullOrEmpty(document))
                    sb.Append(' ').Append(document);
                sb.Append(": ").Append(McpTextPrimitives.SanitizeInline(description));
                if (!string.IsNullOrEmpty(detailText))
                    sb.Append(" (").Append(McpTextPrimitives.SanitizeInline(detailText)).Append(')');
                sb.Append('\n');
            }
        }

        if (documentFreshness is { Count: > 0 })
        {
            sb.Append("document_freshness:\n");
            foreach (var entry in documentFreshness)
                sb.Append("  ").Append(entry.Document).Append(": ").Append(entry.State).Append('\n');
        }

        if (detail is not null)
            AppendDetail(sb, detail);

        return McpTextPrimitives.Finish(sb);
    }

    private static void AppendDetail(StringBuilder sb, StatusDetailInfo detail)
    {
        sb.Append("detail:\n");
        if (detail.DatabasePath is not null)
            sb.Append("  db: ").Append(detail.DatabasePath).Append('\n');
        if (detail.SchemaVersion.HasValue)
            sb.Append("  schema: ").Append(detail.SchemaVersion.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrEmpty(detail.LatestSnapshotId))
            sb.Append("  latest_snapshot: ").Append(detail.LatestSnapshotId).Append('\n');
        if (!string.IsNullOrEmpty(detail.SolutionPath))
            sb.Append("  solution: ").Append(detail.SolutionPath).Append('\n');
        if (!string.IsNullOrEmpty(detail.SolutionRoot))
            sb.Append("  solution_root: ").Append(detail.SolutionRoot).Append('\n');
        sb.Append("  filters: max_bytes=").Append(detail.MaxBytes.ToString(CultureInfo.InvariantCulture));
        if (detail.FilterProjects is { Length: > 0 })
            sb.Append(" projects=").Append(McpTextPrimitives.QuoteIfNeeded(string.Join(",", detail.FilterProjects)));
        sb.Append('\n');
        if (!string.IsNullOrEmpty(detail.Error))
        {
            sb.Append("  error: ").Append(detail.Error);
            if (!string.IsNullOrEmpty(detail.ErrorMessage))
                sb.Append(": ").Append(McpTextPrimitives.SanitizeInline(detail.ErrorMessage));
            sb.Append('\n');
        }
        if (!string.IsNullOrEmpty(detail.Note))
            sb.Append("  note: ").Append(McpTextPrimitives.SanitizeInline(detail.Note)).Append('\n');
        if (detail.Manifest is not null)
        {
            sb.Append("manifest:\n");
            if (detail.Manifest is JsonObject manifestObject)
                AppendManifestObject(sb, manifestObject, 2);
            else
                AppendNodeValue(sb, detail.Manifest, 2);
        }
    }

    private static void AppendManifestObject(StringBuilder sb, JsonObject obj, int indent)
    {
        foreach (var property in obj)
        {
            if (property.Value is null)
                continue;
            if (string.Equals(property.Key, "omitted_fields", StringComparison.Ordinal)
                && property.Value is JsonArray omitted)
            {
                var entries = new List<(string Category, string Reason)>();
                foreach (var item in omitted)
                {
                    if (item is JsonObject entry
                        && entry.TryGetPropertyValue("category", out var categoryNode)
                        && entry.TryGetPropertyValue("reason", out var reasonNode))
                    {
                        entries.Add((ScalarText(categoryNode), ScalarText(reasonNode)));
                    }
                }
                if (entries.Count == 0)
                    continue;
                sb.Append(' ', indent).Append("omitted_fields:\n");
                foreach (var (category, reason) in entries)
                    sb.Append(' ', indent + 2).Append(category).Append(": ").Append(reason).Append('\n');
                continue;
            }
            AppendNodeProperty(sb, property.Key, property.Value, indent);
        }
    }

    private static void AppendNodeProperty(StringBuilder sb, string key, JsonNode node, int indent)
    {
        if (node is JsonValue value)
        {
            sb.Append(' ', indent).Append(key).Append(": ").Append(ScalarText(value)).Append('\n');
            return;
        }
        if (node is JsonObject obj)
        {
            if (obj.Count == 0)
                return;
            sb.Append(' ', indent).Append(key).Append(":\n");
            AppendManifestObject(sb, obj, indent + 2);
            return;
        }
        if (node is JsonArray array)
        {
            if (array.Count == 0)
                return;
            sb.Append(' ', indent).Append(key).Append(":\n");
            AppendArrayItems(sb, array, indent + 2);
        }
    }

    private static void AppendArrayItems(StringBuilder sb, JsonArray array, int indent)
    {
        foreach (var item in array)
        {
            if (item is null)
                continue;
            if (item is JsonValue value)
            {
                sb.Append(' ', indent).Append("- ").Append(ScalarText(value)).Append('\n');
            }
            else if (item is JsonObject obj)
            {
                if (obj.Count == 0)
                    continue;
                sb.Append(' ', indent).Append("-\n");
                AppendManifestObject(sb, obj, indent + 2);
            }
            else if (item is JsonArray nested)
            {
                if (nested.Count == 0)
                    continue;
                sb.Append(' ', indent).Append("-\n");
                AppendArrayItems(sb, nested, indent + 2);
            }
        }
    }

    private static void AppendNodeValue(StringBuilder sb, JsonNode node, int indent)
    {
        if (node is JsonValue value)
        {
            sb.Append(' ', indent).Append(ScalarText(value)).Append('\n');
        }
        else if (node is JsonObject obj)
        {
            AppendManifestObject(sb, obj, indent);
        }
        else if (node is JsonArray array)
        {
            AppendArrayItems(sb, array, indent);
        }
    }

    private static string ScalarText(JsonNode? node)
    {
        if (node is null)
            return string.Empty;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text))
                return McpTextPrimitives.SanitizeInline(McpTextPrimitives.StripGlobal(text));
            return value.ToJsonString();
        }
        return node.ToJsonString();
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;
}
