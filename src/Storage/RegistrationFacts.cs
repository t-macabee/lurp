using System.Text.Json;

namespace Lurp.Storage;

internal static class RegistrationFacts
{
    private const string Legacy = "runtime:unknown";

    internal static bool IsNeighbor(EdgeRecord edge) => edge.Kind != nameof(EdgeKind.Registers) ||
        (edge.SourceSymbolId != edge.TargetSymbolId && edge.TargetSymbolId != Legacy);

    internal static int Visibility(EdgeRecord edge)
    {
        if (IsNeighbor(edge))
            return 0;
        if (edge.MarkerVisibility is { } visibility)
            return visibility;
        if (edge.TargetSymbolId == Legacy || edge.Evidence.Count == 0)
            return edge.Provenance == Provenance.RuntimeUnknown ? edge.IsCrossGenerated ? 1 : 2 : 0;
        return edge.Evidence.Where(site => site.Provenance == Provenance.RuntimeUnknown)
            .Select(site => site.IsCrossGenerated ? 1 : 2).DefaultIfEmpty().Max();
    }

    internal static string NeighborSql(string prefix = "") =>
        $"({prefix}kind <> 'Registers' OR ({prefix}source_symbol_id <> {prefix}target_symbol_id AND {prefix}target_symbol_id <> '{Legacy}'))";

    internal static string VisibilitySql(string prefix) => $"""
        CASE WHEN {NeighborSql(prefix)} THEN 0
             WHEN {prefix}target_symbol_id = '{Legacy}' OR NOT EXISTS (SELECT 1 FROM edge_sites s WHERE s.edge_id = {prefix}edge_id)
             THEN CASE WHEN {prefix}provenance = 'runtime_unknown' THEN 2 - {prefix}is_cross_generated ELSE 0 END
             WHEN EXISTS (SELECT 1 FROM edge_sites s WHERE s.edge_id = {prefix}edge_id AND s.provenance = 'runtime_unknown' AND s.is_cross_generated = 0) THEN 2
             WHEN EXISTS (SELECT 1 FROM edge_sites s WHERE s.edge_id = {prefix}edge_id AND s.provenance = 'runtime_unknown') THEN 1
             ELSE 0 END
        """;

    internal static IReadOnlyList<string> Forms(string? registrationJson)
    {
        if (string.IsNullOrWhiteSpace(registrationJson))
            return [];
        try
        {
            using var document = JsonDocument.Parse(registrationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];
            var forms = new List<string>();
            foreach (var item in document.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("form", out var form) &&
                    form.ValueKind == JsonValueKind.String)
                    forms.Add(form.GetString()!);
            return forms;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string? Merge(string? left, string? right)
    {
        if (left == null || left == right)
            return right;
        if (right == null)
            return left;
        using var a = JsonDocument.Parse(left);
        using var b = JsonDocument.Parse(right);
        var values = a.RootElement.EnumerateArray().Concat(b.RootElement.EnumerateArray())
            .Select(item => item.GetRawText()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return "[" + string.Join(",", values) + "]";
    }
}
