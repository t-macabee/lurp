using System.ComponentModel;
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
    [Description("Search source or symbols in the active snapshot. Type picks the store: source, symbol, or all. Symbol search ranks exact simple names first, followed by name tokens or prefixes, name substrings, and containing or fully qualified names. External types referenced by the code match last, by exact simple or fully qualified name, with kind ExternalType. The cursor continues across these tiers. Source snippets keep the whole first match, even if it exceeds snippet_tokens.")]
    public CallToolResult LurpSearch(
        [McpRequired, Description("Search text.")] string? query = null,
        [Description("Search scope: all (default), source or symbol.")] string? type = null,
        [Description("Filter symbol results by kind (case-insensitive); ExternalType matches types outside the solution.")] string? kind = null,
        [Description("Most results per scope (default 20, max 500); type=all can return up to twice the limit, once per scope.")] int? limit = null,
        [Description("Tokens in the source snippet window around the first match (default 64, max 2000).")] int? snippet_tokens = null,
        string? cursor = null,
        bool? include_generated = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            if (string.IsNullOrEmpty(query))
                throw new McpProtocolException("query is required.", McpErrorCode.InvalidParams);

            var typeArg = string.IsNullOrEmpty(type) ? "all" : type.ToLowerInvariant();
            if (typeArg is not ("source" or "symbol" or "all"))
                throw new McpProtocolException("type must be one of: source, symbol, all.", McpErrorCode.InvalidParams);

            string? canonicalKind = null;
            if (!string.IsNullOrEmpty(kind) && !SearchKinds.TryParse(kind, out canonicalKind))
                throw new McpProtocolException($"kind must be one of: {SearchKinds.Text}. Got '{kind}'.", McpErrorCode.InvalidParams);

            var includeGenerated = include_generated ?? false;
            var limitVal = McpLimits.RequirePositiveAtMost(limit, SearchHandler.DefaultLimit, McpLimits.MaxLimit, "limit");

            var snippetTokens = McpLimits.RequirePositiveAtMost(snippet_tokens, SearchHandler.DefaultSnippetTokens, McpLimits.MaxSnippetTokens, "snippet_tokens");

            if (!string.IsNullOrEmpty(cursor) && typeArg != "symbol")
                throw new McpProtocolException("cursor is only supported with type=symbol.", McpErrorCode.InvalidParams);

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var isActive = _session.IsActiveSnapshot(snapshotId);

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
            var resultCursors = new List<SearchCursor?>();
            foreach (var r in combined.Sources)
            {
                results.Add(new { type = "source", document_path = r.DocumentPath, snippet = r.Snippet });
                resultCursors.Add(null);
            }
            for (var i = 0; i < combined.Symbols.Count; i++)
            {
                var r = combined.Symbols[i];
                results.Add(SearchHandler.SymbolResult(r));
                resultCursors.Add(i < (combined.SymbolCursors?.Count ?? 0) ? combined.SymbolCursors![i] : null);
            }

            string? CursorAfter(int kept)
            {
                if (kept < results.Count)
                    return typeArg == "symbol" && resultCursors[kept - 1] is { } cursorKey ? cursorKey.Encode() : null;
                return combined.NextCursor;
            }

            SearchResponse Compose(int kept)
            {
                var next = CursorAfter(kept);
                var cut = kept < results.Count;
                var pageEnd = cut
                    ? next != null ? PageEnds.Size : PageEnds.Truncated
                    : next != null || combined.Truncated == true ? PageEnds.Limit : null;
                return new SearchResponse(snapshotId, freshness, pinned: isActive, query, typeArg,
                    results.Take(kept).ToList(), PageEnvelope.Keyset(kept, null, next, pageEnd));
            }

            return McpToolResult.Paged(results.Count, Compose, contentBudget, enforceCeiling: false);
        }, cancellationToken);
    }
}

internal sealed record SearchResponse(
    string snapshot_id, object freshness, bool pinned, string query, string type,
    IReadOnlyList<object> results, PageEnvelope page);
