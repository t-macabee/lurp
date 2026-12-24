using System.Text.Json;
using System.Text.Json.Serialization;
using Lurp.Handlers;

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

internal sealed record SymbolSourceContinuation(
    string tool,
    string file,
    int start_line,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? end_line = null);

internal sealed record McpGetSymbolResponse(
    string snapshot_id,
    object freshness,
    bool pinned,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JsonElement>? items = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PageEnvelope? page = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? document = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NavigationTarget? target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SurfacePayloads.OutlineDeclarationPayload>? declarations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? source = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? start_line = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? end_line = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? total_lines = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? truncated = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SymbolSourceContinuation? continue_with = null);
