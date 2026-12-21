using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal static class SearchHandler
{
    internal const int DefaultLimit = 20;
    internal const int DefaultSnippetTokens = 64;

    public static void Run(string[] args, IOutputSink output)
    {
        var queryArg = HandlerBootstrap.RequireFlag(args, FlagCatalog.Query, "search");

        var typeArg = (HandlerBootstrap.GetArgValue(args, "--type=") ?? "all").ToLowerInvariant();
        if (typeArg is not ("all" or "source" or "symbol")) HandlerBootstrap.Fail("ERROR: --type must be one of: all, source, symbol.");
        var kindArg = HandlerBootstrap.GetArgValue(args, "--kind=");
        string? canonicalKind = null;
        if (!string.IsNullOrEmpty(kindArg) && !DeadCandidateLiveness.TryGetCandidateKind(kindArg, out canonicalKind))
            HandlerBootstrap.Fail($"ERROR: --kind must be one of: {DeadCandidateLiveness.CandidateKindsText} (case-insensitive). Got '{kindArg}'.");
        var includeGenerated = args.Contains("--include-generated");
        var cursorArg = HandlerBootstrap.GetArgValue(args, "--cursor=");
        var outputMode = HandlerBootstrap.ParseOutputMode(args);

        var limit = HandlerBootstrap.ParsePositiveIntArg(args, "--limit=", DefaultLimit);
        var snippetTokens = HandlerBootstrap.ParsePositiveIntArg(args, "--snippet-tokens=", DefaultSnippetTokens);

        if (!string.IsNullOrEmpty(cursorArg) && typeArg != "symbol") HandlerBootstrap.Fail("ERROR: --cursor is only supported with --type=symbol.");

        HandlerBootstrap.WithStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            var cursor = HandlerBootstrap.DecodeCursor(cursorArg, SearchCursor.TryDecode);

            CombinedResult combined;
            try
            {
                combined = RunCombined(store, snapshotId, queryArg, typeArg, canonicalKind, limit, includeGenerated, snippetTokens, cursor);
            }
            catch (ArgumentException ex)
            {
                HandlerBootstrap.Fail($"ERROR: {ex.Message}");
                return;
            }

            var results = new List<object>();
            var summaryLines = new List<string>();
            foreach (var r in combined.Sources)
            {
                results.Add(new { type = "source", document_path = r.DocumentPath, snippet = r.Snippet });
                summaryLines.Add($"source  {r.DocumentPath}");
            }
            foreach (var r in combined.Symbols)
            {
                results.Add(SymbolResult(r));
                var where = r.DocumentPath == null ? "" : r.StartLine is { } line ? $"  {r.DocumentPath}:{line}" : $"  {r.DocumentPath}";
                summaryLines.Add($"symbol  {r.SymbolId}  {r.FullyQualifiedName}  ({r.Kind}){where}");
            }

            var nextCursor = combined.NextCursor;
            var freshness = HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output);
            var pageEnvelope = PageEnvelope.Keyset(results.Count, null, nextCursor,
                nextCursor != null || combined.Truncated == true ? PageEnds.Limit : null);

            var meta = new SearchMetaPayload(snapshotId, queryArg, typeArg, pageEnvelope, FreshnessJson.Cheap(freshness));

            CliOutputWriter.Write(outputMode, output, () =>
            {
                foreach (var line in summaryLines)
                    output.WriteLine(line);
                var suffix = nextCursor != null
                    ? "; more available (--cursor)"
                    : combined.Truncated == true ? "; truncated (more results exist)" : "";
                output.WriteLine($"-- {results.Count} result(s){suffix}");
            },
            () => new SearchJsonPayload(snapshotId, queryArg, typeArg, results, pageEnvelope, FreshnessJson.Cheap(freshness)),
            () => meta,
            CliOutputWriter.JsonlItemTypes["search"],
            results);

        }, output);
    }

    internal sealed record CombinedResult(
        IReadOnlyList<SourceSearchResult> Sources,
        IReadOnlyList<SymbolSearchResult> Symbols,
        string? NextCursor,
        bool? Truncated,
        IReadOnlyList<SearchCursor>? SymbolCursors = null);

    internal static CombinedResult RunCombined(
        SqliteIndexStore store,
        string snapshotId,
        string query,
        string typeArg,
        string? canonicalKind,
        int limit,
        bool includeGenerated,
        int snippetTokens,
        SearchCursor? cursor)
    {
        var sources = new List<SourceSearchResult>();
        var sourceOverflow = false;
        if (typeArg is "source" or "all")
        {
            if (typeArg == "all")
            {
                var fetchLimit = limit == int.MaxValue ? limit : limit + 1;
                var fetched = store.SearchSource(query, snapshotId, fetchLimit, includeGenerated, snippetTokens);
                if (fetched.Count > limit)
                {
                    sourceOverflow = true;
                    sources = fetched.Take(limit).ToList();
                }
                else
                {
                    sources = fetched;
                }
            }
            else
            {
                sources = store.SearchSource(query, snapshotId, limit, includeGenerated, snippetTokens);
            }
        }

        var symbols = new List<SymbolSearchResult>();
        IReadOnlyList<SearchCursor> symbolCursors = [];
        var symbolOverflow = false;
        string? nextCursor = null;
        if (typeArg is "symbol" or "all")
        {
            var page = store.SearchSymbolsPage(
                query,
                snapshotId,
                limit,
                includeGenerated,
                canonicalKind,
                typeArg == "symbol" ? cursor : null);
            var locations = store.GetFirstDeclarationLocations(snapshotId, page.Items.Select(static item => item.SymbolId).ToList());
            symbols = page.Items
                .Select(item => item.WithLocation(locations.GetValueOrDefault(item.SymbolId)))
                .ToList();
            symbolCursors = page.ItemCursors;
            symbolOverflow = page.NextCursor != null;
            if (typeArg == "symbol")
                nextCursor = page.NextCursor;
        }

        bool? truncated = typeArg == "all" ? sourceOverflow || symbolOverflow : null;
        return new CombinedResult(sources, symbols, nextCursor, truncated, symbolCursors);
    }

    internal static object SymbolResult(SymbolSearchResult r) => new
    {
        type = "symbol",
        symbol_id = r.SymbolId,
        fully_qualified_name = r.FullyQualifiedName,
        kind = r.Kind,
        doc_comment_id = r.DocCommentId,
        document_path = r.DocumentPath,
        start_line = r.StartLine
    };

    private sealed record SearchJsonPayload(
        string snapshot_id,
        string query,
        string type,
        IReadOnlyList<object> results,
        PageEnvelope page,
        object freshness);

    private sealed record SearchMetaPayload(
        string snapshot_id,
        string query,
        string type,
        PageEnvelope page,
        object freshness);
}
