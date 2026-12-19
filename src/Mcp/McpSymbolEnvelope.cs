using System.Text.Json;

namespace Lurp.Mcp;

internal static class McpSymbolEnvelope
{
    internal static McpSymbolData Build(IndexedSymbolInfo info, IReadOnlyList<DeclarationLocation> locations) =>
        new(info.SymbolId.Value, info.SymbolId.DocCommentId, info.SymbolId.AssemblyIdentity, info.Kind.ToString(),
            info.FullyQualifiedName, SymbolMetadata.Parse(info.MetadataJson, info.SymbolId.Value),
            info.DeclarationCount, info.IsPartial, locations);
}

internal record McpSymbolData(
    string symbol_id, string doc_comment_id, string assembly_identity, string kind, string? fully_qualified_name,
    JsonElement? metadata, int declaration_count, bool is_partial, IReadOnlyList<DeclarationLocation> locations);

internal sealed record McpGetSymbolResponse(
    string snapshot_id, object freshness, bool pinned,
    IReadOnlyList<JsonElement> items, PageEnvelope page);
