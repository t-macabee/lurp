using System.ComponentModel;
using Lurp.Handlers;
using Lurp.Mcp.Formatting;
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

    [McpServerTool(Name = "lurp_search", Title = "Lurp Search", ReadOnly = true, OpenWorld = false)]
    [Description("Search source or symbols in the active snapshot (type: all, source, or symbol). Symbol search ranks exact names, prefixes/tokens, substrings, qualified names, then referenced external types (ExternalType); cursor continues across tiers. Source snippets keep the full first match.")]
    public CallToolResult LurpSearch(
        [McpRequired, Description("Search text.")] string? query = null,
        [Description("Search scope: all (default), source or symbol.")] string? type = null,
        [Description("Filter symbol results by kind (case-insensitive); ExternalType matches types outside the solution.")] string? kind = null,
        [Description("Max results per scope (default 20, max 500); type=all returns up to twice limit.")] int? limit = null,
        [Description("Source snippet window tokens around first match (default 64, max 2000).")] int? snippet_tokens = null,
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

            var freshness = _session.GetFreshness(store, snapshotId, cancellationToken);
            var isActive = _session.IsActiveSnapshot(snapshotId);
            var collidingDocIds = _session.GetCollidingDocIds(store, snapshotId);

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

            var sourceCount = combined.Sources.Count;
            var totalCount = sourceCount + combined.Symbols.Count;

            string? CursorAfter(int kept)
            {
                if (kept < totalCount)
                {
                    if (typeArg == "symbol")
                    {
                        var index = kept - sourceCount - 1;
                        if (index >= 0 && combined.SymbolCursors != null && index < combined.SymbolCursors.Count)
                            return combined.SymbolCursors[index]?.Encode();
                    }
                    return null;
                }
                return combined.NextCursor;
            }

            string Compose(int kept)
            {
                var next = CursorAfter(kept);
                var cut = kept < totalCount;
                var pageEnd = cut
                    ? next != null ? PageEnds.Size : PageEnds.Truncated
                    : next != null || combined.Truncated == true ? PageEnds.Limit : null;
                var page = PageEnvelope.Keyset(kept, null, next, pageEnd);
                return McpSearchFormatter.Format(snapshotId, freshness, isActive, query, typeArg,
                    combined.Sources, combined.Symbols, kept, page, collidingDocIds);
            }

            return McpToolResult.Paged(totalCount, Compose, contentBudget, enforceCeiling: false);
        }, cancellationToken);
    }
}
