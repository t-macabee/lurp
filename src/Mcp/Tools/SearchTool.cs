using System.ComponentModel;
using System.Text.Json.Serialization;
using Lurp.Handlers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class SearchTool
{
    private readonly McpSessionContext _session;

    public SearchTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_search", Title = "Lurp Search", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(SearchResponse))]
    [Description("Search source or symbols in the pinned snapshot. Type picks the store: source, symbol, or all. Symbol search ranks exact simple names first, followed by name tokens or prefixes, name substrings, and containing or fully qualified names. The cursor continues across these tiers. Source snippets keep the whole first match, even if it exceeds snippet_tokens.")]
    public CallToolResult LurpSearch(
        [McpRequired] string? query = null,
        string? type = null,
        string? kind = null,
        int? limit = null,
        int? snippet_tokens = null,
        string? cursor = null,
        bool? include_generated = null,
        string? snapshot_id = null,
        [Description("Ceiling in UTF-8 bytes for the compact JSON payload. Omitted or null means no ceiling; at most 400000. Over the ceiling the call fails naming the actual and allowed bytes.")] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var ceiling = McpLimits.RequireOptionalPositiveAtMost(max_bytes, McpLimits.MaxPayloadBytes, "max_bytes");
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            if (string.IsNullOrEmpty(query))
                throw new McpProtocolException("query is required.", McpErrorCode.InvalidParams);

            var typeArg = string.IsNullOrEmpty(type) ? "all" : type.ToLowerInvariant();
            if (typeArg is not ("source" or "symbol" or "all"))
                throw new McpProtocolException("type must be one of: source, symbol, all.", McpErrorCode.InvalidParams);

            string? canonicalKind = null;
            if (!string.IsNullOrEmpty(kind) && !DeadCandidateLiveness.TryGetCandidateKind(kind, out canonicalKind))
                throw new McpProtocolException($"kind must be one of: {DeadCandidateLiveness.CandidateKindsText}. Got '{kind}'.", McpErrorCode.InvalidParams);

            var includeGenerated = include_generated ?? false;
            var limitVal = McpLimits.RequirePositiveAtMost(limit, SearchHandler.DefaultLimit, McpLimits.MaxLimit, "limit");

            var snippetTokens = McpLimits.RequirePositiveAtMost(snippet_tokens, SearchHandler.DefaultSnippetTokens, McpLimits.MaxSnippetTokens, "snippet_tokens");

            if (!string.IsNullOrEmpty(cursor) && typeArg != "symbol")
                throw new McpProtocolException("cursor is only supported with type=symbol.", McpErrorCode.InvalidParams);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);

            var cursorObj = McpSessionContext.DecodeCursor(cursor, SearchCursor.TryDecode);

            SearchHandler.CombinedResult combined;
            try
            {
                combined = SearchHandler.RunCombined(store, snapshotId, query, typeArg, canonicalKind, limitVal, includeGenerated, snippetTokens, cursorObj);
            }
            catch (ArgumentException ex)
            {
                throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
            }

            var results = new List<object>();
            foreach (var r in combined.Sources)
            {
                results.Add(new { type = "source", document_path = r.DocumentPath, snippet = r.Snippet });
            }
            foreach (var r in combined.Symbols)
            {
                results.Add(new { type = "symbol", symbol_id = r.SymbolId, fully_qualified_name = r.FullyQualifiedName, kind = r.Kind, doc_comment_id = r.DocCommentId });
            }

            var pageEnvelope = PageEnvelope.Keyset(results.Count, null, combined.NextCursor,
                combined.NextCursor != null || combined.Truncated == true ? PageEnds.Limit : null);
            var envelope = new SearchResponse(snapshotId, freshness, pinned: true, query, typeArg, results, pageEnvelope);

            return McpToolResult.Success(envelope, ceiling);
        }, cancellationToken);
    }
}

internal sealed record SearchResponse(
    string snapshot_id, object freshness, bool pinned, string query, string type,
    IReadOnlyList<object> results, PageEnvelope page);
