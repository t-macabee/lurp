using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests.Mcp;

internal static class McpReplyReader
{
    internal sealed record NavigateTargetFact(string SymbolId, string DocumentPath, int StartLine, int EndLine);

    internal sealed record SymbolLocationFact(string DocumentPath, int StartLine, int EndLine, bool IsGenerated);

    internal sealed record SymbolSummaryFact(
        string SymbolId, string DocCommentId, string FullyQualifiedName, string Kind,
        int DeclarationCount, bool IsPartial, SymbolLocationFact[] Locations)
    {
        public bool Equals(SymbolSummaryFact? other) =>
            other is not null
            && SymbolId == other.SymbolId
            && DocCommentId == other.DocCommentId
            && FullyQualifiedName == other.FullyQualifiedName
            && Kind == other.Kind
            && DeclarationCount == other.DeclarationCount
            && IsPartial == other.IsPartial
            && Locations.SequenceEqual(other.Locations);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(SymbolId);
            hash.Add(DocCommentId);
            hash.Add(FullyQualifiedName);
            hash.Add(Kind);
            hash.Add(DeclarationCount);
            hash.Add(IsPartial);
            foreach (var location in Locations)
                hash.Add(location);
            return hash.ToHashCode();
        }
    }

    internal sealed record SearchHitFact(string SymbolId, string FullyQualifiedName, string Kind);

    internal sealed record ImpactHopFact(string SourceSymbolId, string TargetSymbolId, string EdgeKind, string Provenance);

    internal sealed record ImpactSymbolFact(string SymbolId, int Depth, int ShortestPathCount, ImpactHopFact[] WitnessHops)
    {
        public bool Equals(ImpactSymbolFact? other) =>
            other is not null
            && SymbolId == other.SymbolId
            && Depth == other.Depth
            && ShortestPathCount == other.ShortestPathCount
            && WitnessHops.SequenceEqual(other.WitnessHops);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(SymbolId);
            hash.Add(Depth);
            hash.Add(ShortestPathCount);
            foreach (var hop in WitnessHops)
                hash.Add(hop);
            return hash.ToHashCode();
        }
    }

    internal sealed record ImpactGroupFact(
        string FirstHopSourceSymbolId, string FirstHopTargetSymbolId, string EdgeKind,
        string Provenance, int SymbolCount, int MaxDepth);

    internal sealed record ImpactImplementerFact(string SymbolId, string Provenance, string Document, int Line);

    internal sealed record ImpactFacts(
        string SnapshotId, string SymbolId, string Direction, int FrontierCount, int Returned,
        ImpactSymbolFact[] Symbols, ImpactGroupFact[] Groups, ImpactImplementerFact[] Implementers, int ImplementersTotal);

    internal sealed record AnnotationFact(long AnnotationId, string SymbolId, string Kind, string Value, string? DocumentPath);

    internal sealed record ContextFacts(
        string SnapshotId, int EnvelopeBytes, int CapsuleBytes, int Budget,
        string AnchorSymbolId, string AnchorFqn, string AnchorKind, string Intent,
        string[] DirectCallers, string[] Contracts, string[] DirectCallees, string[] RelevantTests,
        string[] RegisteredImplementations, string[] AffectedPublicSurfaces, (string Category, string Reason)[] OmittedTiers);

    internal sealed record QueryFacetFact(string Direction, string Relation, int Symbols, int Relationships, int Sites);

    internal sealed record QueryRowFact(
        string Direction, string DispatchRoute, string Relation, string Provenance, string SymbolId, int SiteCount);

    internal sealed record QueryGroupFact(
        string Direction, string DispatchRoute, string Project, int Symbols, int Relationships, int Sites);

    internal sealed record QuerySourceFact(string Id, string Document, int StartLine, int EndLine, string Text);

    internal sealed record QueryFacts(
        string SnapshotId, bool Pinned, string FreshnessState, string AnchorSymbolId, string AnchorFqn, string AnchorKind,
        QueryFacetFact[]? Facets, QueryRowFact[]? Rows, QueryGroupFact[]? Groups, QuerySourceFact[]? Sources);

    internal static (string SnapshotId, string Source) ReadSource(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        return (root.GetProperty("snapshot_id").GetString()!, root.GetProperty("source").GetString()!);
    }

    internal static (string SnapshotId, NavigateTargetFact? Target) ReadNavigate(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var snapshotId = root.GetProperty("snapshot_id").GetString()!;
        if (!root.TryGetProperty("target", out var target) || target.ValueKind == JsonValueKind.Null)
            return (snapshotId, null);
        return (snapshotId, new NavigateTargetFact(
            target.GetProperty("symbol_id").GetString()!,
            target.GetProperty("document_path").GetString()!,
            target.GetProperty("start_line").GetInt32(),
            target.GetProperty("end_line").GetInt32()));
    }

    internal static (string SnapshotId, bool Pinned, SymbolSummaryFact Item) ReadSymbolSummary(CallToolResult result) =>
        ReadSymbolSummary(McpToolText.Of(result));

    internal static (string SnapshotId, bool Pinned, SymbolSummaryFact Item) ReadSymbolSummary(string text)
    {
        var root = Parse(text);
        var item = root.GetProperty("items")[0];
        var locations = item.GetProperty("locations").EnumerateArray()
            .Select(location => new SymbolLocationFact(
                location.GetProperty("document_path").GetString()!,
                location.GetProperty("start_line").GetInt32(),
                location.GetProperty("end_line").GetInt32(),
                location.GetProperty("is_generated").GetBoolean()))
            .ToArray();
        var summary = new SymbolSummaryFact(
            item.GetProperty("symbol_id").GetString()!,
            item.GetProperty("doc_comment_id").GetString()!,
            item.GetProperty("fully_qualified_name").GetString()!,
            item.GetProperty("kind").GetString()!,
            item.GetProperty("declaration_count").GetInt32(),
            item.GetProperty("is_partial").GetBoolean(),
            locations);
        return (root.GetProperty("snapshot_id").GetString()!, GetBool(root, "pinned"), summary);
    }

    internal static (string SnapshotId, SearchHitFact[] Results, int Returned, bool HasNextCursor) ReadSearch(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var results = root.GetProperty("results").EnumerateArray()
            .Select(row => new SearchHitFact(
                row.GetProperty("symbol_id").GetString()!,
                row.GetProperty("fully_qualified_name").GetString()!,
                row.GetProperty("kind").GetString()!))
            .ToArray();
        var page = root.GetProperty("page");
        return (root.GetProperty("snapshot_id").GetString()!,
            results,
            page.GetProperty("returned").GetInt32(),
            HasString(page, "next_cursor"));
    }

    internal static ImpactFacts ReadImpact(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var symbols = root.GetProperty("symbols").EnumerateArray()
            .Select(symbol => new ImpactSymbolFact(
                symbol.GetProperty("symbol_id").GetString()!,
                symbol.GetProperty("depth").GetInt32(),
                symbol.GetProperty("shortest_path_count").GetInt32(),
                ImpactJson.WitnessHops(root, symbol)
                    .Select(hop => new ImpactHopFact(
                        hop.GetProperty("source_symbol_id").GetString()!,
                        hop.GetProperty("target_symbol_id").GetString()!,
                        hop.GetProperty("edge_kind").GetString()!,
                        hop.GetProperty("provenance").GetString()!))
                    .ToArray()))
            .ToArray();
        var groups = ReadArray(root, "groups", element => new ImpactGroupFact(
            element.GetProperty("first_hop_source_symbol_id").GetString()!,
            element.GetProperty("first_hop_target_symbol_id").GetString()!,
            element.GetProperty("edge_kind").GetString()!,
            element.GetProperty("provenance").GetString()!,
            element.GetProperty("symbol_count").GetInt32(),
            element.GetProperty("max_depth").GetInt32()));
        var implementers = ReadArray(root, "implementers", element => new ImpactImplementerFact(
            element.GetProperty("symbol_id").GetString()!,
            element.GetProperty("provenance").GetString()!,
            GetStringOrEmpty(element, "document"),
            GetIntOrZero(element, "line")));
        var implementersTotal = root.TryGetProperty("implementers_total", out var total)
                                && total.ValueKind != JsonValueKind.Null
            ? total.GetInt32()
            : 0;
        return new ImpactFacts(
            root.GetProperty("snapshot_id").GetString()!,
            root.GetProperty("symbol_id").GetString()!,
            root.GetProperty("direction").GetString()!,
            root.GetProperty("frontier_count").GetInt32(),
            root.GetProperty("page").GetProperty("returned").GetInt32(),
            symbols,
            groups,
            implementers,
            implementersTotal);
    }

    internal static (string FromSnapshot, string ToSnapshot, int SkippedComparisons, int Returned, (string ChangeType, string SymbolId)[] Changes) ReadDiff(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var changes = root.GetProperty("changes").EnumerateArray()
            .Select(change => (change.GetProperty("change_type").GetString()!, change.GetProperty("symbol_id").GetString()!))
            .ToArray();
        return (root.GetProperty("from_snapshot").GetString()!,
            root.GetProperty("to_snapshot").GetString()!,
            root.GetProperty("skipped_comparisons").GetInt32(),
            root.GetProperty("page").GetProperty("returned").GetInt32(),
            changes);
    }

    internal static (string SnapshotId, int Returned, int Total, AnnotationFact[] Annotations) ReadAnnotations(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var annotations = root.GetProperty("annotations").EnumerateArray()
            .Select(annotation => new AnnotationFact(
                annotation.GetProperty("annotation_id").GetInt64(),
                annotation.GetProperty("symbol_id").GetString()!,
                annotation.GetProperty("kind").GetString()!,
                annotation.GetProperty("value").GetString()!,
                TryGetString(annotation, "document_path")))
            .ToArray();
        var page = root.GetProperty("page");
        return (root.GetProperty("snapshot_id").GetString()!,
            page.GetProperty("returned").GetInt32(),
            page.GetProperty("total").GetInt32(),
            annotations);
    }

    internal static (string SnapshotId, long TotalMs, (string Step, long ElapsedMs, double Percent)[] Steps, Dictionary<string, string> Metrics) ReadTimings(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var steps = root.GetProperty("steps").EnumerateArray()
            .Select(step => (step.GetProperty("step").GetString()!,
                step.GetProperty("elapsed_ms").GetInt64(),
                step.GetProperty("percent").GetDouble()))
            .ToArray();
        var metrics = root.GetProperty("metrics").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetRawText(), StringComparer.Ordinal);
        return (root.GetProperty("snapshot_id").GetString()!,
            root.GetProperty("total_ms").GetInt64(),
            steps,
            metrics);
    }

    internal static ContextFacts ReadContext(CallToolResult result)
    {
        var text = McpToolText.Of(result);
        var root = Parse(text);
        var capsule = root.GetProperty("capsule");
        var anchor = capsule.GetProperty("anchor");
        var sections = new[] { "direct_callers", "contracts", "direct_callees", "registered_implementations" };
        var mapped = sections.ToDictionary(name => name, name => ReadSectionSymbolIds(capsule, name), StringComparer.Ordinal);
        var omitted = capsule.TryGetProperty("omitted_tiers", out var tiers) && tiers.ValueKind == JsonValueKind.Array
            ? tiers.EnumerateArray()
                .Select(tier => (tier.GetProperty("category").GetString()!, tier.GetProperty("reason").GetString()!))
                .ToArray()
            : [];
        return new ContextFacts(
            capsule.GetProperty("snapshot_id").GetString()!,
            Encoding.UTF8.GetByteCount(text),
            Encoding.UTF8.GetByteCount(capsule.GetRawText()),
            capsule.GetProperty("budget").GetInt32(),
            anchor.GetProperty("symbol_id").GetString()!,
            anchor.GetProperty("fully_qualified_name").GetString()!,
            anchor.GetProperty("kind").GetString()!,
            anchor.GetProperty("intent").GetString()!,
            mapped["direct_callers"],
            mapped["contracts"],
            mapped["direct_callees"],
            ReadItemSymbolIds(capsule, "relevant_tests"),
            mapped["registered_implementations"],
            ReadItemSymbolIds(capsule, "affected_public_surfaces"),
            omitted);
    }

    internal static QueryFacts ReadQuery(string text)
    {
        var root = Parse(text);
        var anchor = root.GetProperty("anchor");
        return new QueryFacts(
            root.GetProperty("snapshot_id").GetString()!,
            GetBool(root, "pinned"),
            root.GetProperty("freshness").GetProperty("state").GetString()!,
            anchor.GetProperty("symbol_id").GetString()!,
            anchor.GetProperty("fqn").GetString()!,
            anchor.GetProperty("kind").GetString()!,
            ReadNullableArray(root, "facets", facet => new QueryFacetFact(
                facet.GetProperty("direction").GetString()!,
                facet.GetProperty("relation").GetString()!,
                facet.GetProperty("symbols").GetInt32(),
                facet.GetProperty("relationships").GetInt32(),
                facet.GetProperty("sites").GetInt32())),
            ReadNullableArray(root, "rows", row => new QueryRowFact(
                row.GetProperty("direction").GetString()!,
                row.GetProperty("dispatch_route").GetString()!,
                row.GetProperty("relation").GetString()!,
                row.GetProperty("provenance").GetString()!,
                row.GetProperty("symbol").GetProperty("symbol_id").GetString()!,
                row.GetProperty("site_count").GetInt32())),
            ReadNullableArray(root, "groups", group => new QueryGroupFact(
                group.GetProperty("direction").GetString()!,
                GetStringOrEmpty(group, "dispatch_route"),
                GetStringOrEmpty(group, "project"),
                group.GetProperty("symbols").GetInt32(),
                group.GetProperty("relationships").GetInt32(),
                group.GetProperty("sites").GetInt32())),
            ReadNullableArray(root, "sources", source => new QuerySourceFact(
                source.GetProperty("id").GetString()!,
                source.GetProperty("document").GetString()!,
                source.GetProperty("start_line").GetInt32(),
                source.GetProperty("end_line").GetInt32(),
                source.GetProperty("text").GetString()!)));
    }

    internal static (string SnapshotId, int DeadCount, int UncertainCount, int UnresolvedCount, int Total, (string SymbolId, string Status, string Reason)[] Candidates) ReadDeadCandidates(CallToolResult result)
    {
        var root = Parse(McpToolText.Of(result));
        var candidates = ReadArray(root, "candidates", candidate => (
            candidate.GetProperty("symbol_id").GetString()!,
            candidate.GetProperty("status").GetString()!,
            candidate.GetProperty("reason").GetString()!));
        return (root.GetProperty("snapshot_id").GetString()!,
            root.GetProperty("dead_count").GetInt32(),
            root.GetProperty("uncertain_count").GetInt32(),
            root.GetProperty("unresolved_count").GetInt32(),
            root.GetProperty("page").GetProperty("total").GetInt32(),
            candidates);
    }

    internal static ImpactSymbolFact[] CliImpactSymbols(JsonElement root) =>
        root.GetProperty("symbols").EnumerateArray()
            .Select(symbol => new ImpactSymbolFact(
                symbol.GetProperty("symbol_id").GetString()!,
                symbol.GetProperty("depth").GetInt32(),
                symbol.GetProperty("shortest_path_count").GetInt32(),
                ImpactJson.WitnessHops(root, symbol)
                    .Select(hop => new ImpactHopFact(
                        hop.GetProperty("source_symbol_id").GetString()!,
                        hop.GetProperty("target_symbol_id").GetString()!,
                        hop.GetProperty("edge_kind").GetString()!,
                        hop.GetProperty("provenance").GetString()!))
                    .ToArray()))
            .ToArray();

    internal static ImpactGroupFact[] CliImpactGroups(JsonElement root) =>
        root.GetProperty("groups").EnumerateArray()
            .Select(group => new ImpactGroupFact(
                group.GetProperty("first_hop_source_symbol_id").GetString()!,
                group.GetProperty("first_hop_target_symbol_id").GetString()!,
                group.GetProperty("edge_kind").GetString()!,
                group.GetProperty("provenance").GetString()!,
                group.GetProperty("symbol_count").GetInt32(),
                group.GetProperty("max_depth").GetInt32()))
            .ToArray();

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string[] ReadSectionSymbolIds(JsonElement capsule, string sectionName)
    {
        if (!capsule.TryGetProperty(sectionName, out var section) || section.ValueKind != JsonValueKind.Object)
            return [];
        if (!section.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return [];
        return rows.EnumerateArray()
            .Where(row => row.ValueKind == JsonValueKind.Object
                          && row.TryGetProperty("symbol", out var symbol)
                          && symbol.ValueKind == JsonValueKind.Object
                          && symbol.TryGetProperty("symbol_id", out var id)
                          && id.ValueKind == JsonValueKind.String)
            .Select(row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!)
            .ToArray();
    }

    private static string[] ReadItemSymbolIds(JsonElement capsule, string propertyName)
    {
        if (!capsule.TryGetProperty(propertyName, out var items) || items.ValueKind != JsonValueKind.Array)
            return [];
        return items.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object
                           && item.TryGetProperty("symbol_id", out var id)
                           && id.ValueKind == JsonValueKind.String)
            .Select(item => item.GetProperty("symbol_id").GetString()!)
            .ToArray();
    }

    private static T[] ReadArray<T>(JsonElement root, string name, Func<JsonElement, T> map)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null)
            return [];
        return array.EnumerateArray().Select(map).ToArray();
    }

    private static T[]? ReadNullableArray<T>(JsonElement root, string name, Func<JsonElement, T> map)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null)
            return null;
        return array.EnumerateArray().Select(map).ToArray();
    }

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool HasString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String;

    private static string? TryGetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string GetStringOrEmpty(JsonElement element, string name) =>
        TryGetString(element, name) ?? string.Empty;

    private static int GetIntOrZero(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;
}
