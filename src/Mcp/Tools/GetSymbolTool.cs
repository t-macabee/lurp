using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class GetSymbolTool
{
    private readonly McpSessionContext _session;

    public GetSymbolTool(McpSessionContext session)
    {
        _session = session;
    }

    [McpServerTool(Name = "lurp_get_symbol", Title = "Lurp Get Symbol", ReadOnly = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(McpGetSymbolResponse))]
    [Description("Get symbol metadata and optional source for one symbol or up to 50 symbols. Pass exactly one of symbol or symbols. " + HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. View summary|source|signature|body|declaration|surrounding controls payload; the `metadata` and `containing-type` views are CLI-only; every reply carries the `metadata` object. context_lines is at most 475; source over max_bytes is cut at a line boundary with source_truncated=true and continue_with naming lurp_get_source and the next line.")]
    public CallToolResult LurpGetSymbol(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. Pass exactly one of symbol or symbols.")] string? symbol = null,
        [Description("1 to 50 symbol identifiers to resolve in first-request order.")] string[]? symbols = null,
        [Description("Payload view: summary (default), source, signature, body, declaration or surrounding. The metadata and containing-type views are CLI-only.")] string? view = null,
        [Description("Lines of context for source or surrounding views (default 3, max 475).")] int? context_lines = null,
        [Description("Include source-generated symbols.")] bool? include_generated = null,
        [Description("Continue from a previous page's page.next_cursor.")] string? cursor = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, (store, snapshotId) =>
        {
            var singleMode = symbol is not null;
            var batchMode = symbols is not null;
            if (singleMode == batchMode)
                throw new McpProtocolException("Provide exactly one of symbol or symbols.", McpErrorCode.InvalidParams);
            if (singleMode && string.IsNullOrEmpty(symbol))
                throw new McpProtocolException("symbol must be a non-empty string.", McpErrorCode.InvalidParams);
            if (batchMode)
            {
                if (symbols!.Length < 1)
                    throw new McpProtocolException("symbols must contain at least 1 entry.", McpErrorCode.InvalidParams);
                McpLimits.RequireAtMost(symbols.Length, McpLimits.MaxSymbols, "symbols");
                if (symbols.Any(static entry => string.IsNullOrEmpty(entry)))
                    throw new McpProtocolException("symbols entries must be non-empty strings.", McpErrorCode.InvalidParams);
            }

            var viewArg = string.IsNullOrEmpty(view) ? "summary" : view.ToLowerInvariant();
            if (RetiredSurfaces.ParameterMessage("lurp_get_symbol", "view", viewArg) is { } retiredView)
                throw new McpProtocolException(retiredView, McpErrorCode.InvalidParams);
            if (!GetSymbolHandler.McpViewNames.Contains(viewArg, StringComparer.Ordinal))
                throw new McpProtocolException($"view must be one of: {string.Join(", ", GetSymbolHandler.McpViewNames)}.", McpErrorCode.InvalidParams);

            if (context_lines.HasValue && context_lines.Value < 0)
                throw new McpProtocolException("context_lines must be a non-negative integer.", McpErrorCode.InvalidParams);
            McpLimits.RequireAtMost(context_lines, McpLimits.MaxContextLines, "context_lines");

            var includeGenerated = include_generated ?? false;
            var contextLines = context_lines ?? GetSymbolHandler.DefaultContextLines;
            var cursorObj = McpSessionContext.DecodeCursor(cursor, SymbolBatchCursor.TryDecode);
            if (cursorObj is not null && !string.Equals(cursorObj.SnapshotId, snapshotId, StringComparison.Ordinal))
                throw new McpProtocolException(
                    $"Cursor was issued for snapshot '{cursorObj.SnapshotId}', not '{snapshotId}'. Omit cursor to start again on this snapshot.", McpErrorCode.InvalidParams);

            var isSurrounding = false;
            var partsView = ViewKind.Declaration;
            var effectiveContextLines = contextLines;
            if (viewArg == "source")
            {
                if (context_lines.HasValue)
                    isSurrounding = true;
            }
            else if (viewArg != "summary")
            {
                var selection = GetSymbolHandler.TrySelectView(viewArg, contextLines)
                                ?? throw new McpProtocolException($"view must be one of: {string.Join(", ", GetSymbolHandler.McpViewNames)}.", McpErrorCode.InvalidParams);
                if (selection.IsSurrounding)
                {
                    isSurrounding = true;
                    effectiveContextLines = selection.ContextLines;
                }
                else
                {
                    partsView = selection.ViewKind;
                }
            }

            var requests = singleMode ? [symbol!] : symbols!.ToList();
            var entries = new List<BatchEntry>();
            var byId = new Dictionary<string, BatchEntry>(StringComparer.Ordinal);
            for (var index = 0; index < requests.Count; index++)
            {
                var requested = requests[index];
                try
                {
                    var resolved = HandlerBootstrap.ResolveSymbolInfo(store, requested, snapshotId, includeGenerated);
                    var id = resolved.SymbolId.Value;
                    if (byId.TryGetValue(id, out var existing))
                    {
                        existing.Requested.Add(requested);
                        continue;
                    }

                    var entry = new BatchEntry(id, requested, resolved);
                    byId[id] = entry;
                    entries.Add(entry);
                }
                catch (CliExitException ex) when (batchMode)
                {
                    entries.Add(new BatchEntry($"~error:{index}:{requested}", requested, error: McpErrorMapper.Map(ex).Message));
                }
            }

            var keyList = entries.Select(static entry => entry.Key).ToList();
            var listHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u0001", keyList)))).ToLowerInvariant();
            var fingerprint = SymbolBatchCursor.ComputeFingerprint(listHash, viewArg, contextLines, includeGenerated);
            var start = 0;
            if (cursorObj is not null)
            {
                try
                {
                    cursorObj.Validate(snapshotId, fingerprint);
                }
                catch (ArgumentException ex)
                {
                    throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
                }

                start = keyList.FindIndex(key => string.Equals(key, cursorObj.LastKey, StringComparison.Ordinal));
                if (start < 0)
                    throw new McpProtocolException("cursor is not a valid continuation token.", McpErrorCode.InvalidParams);
                start++;
            }

            var visibleEntries = start < entries.Count ? entries.GetRange(start, entries.Count - start) : [];
            var resolvedIds = visibleEntries.Where(static entry => entry.Info is not null).Select(static entry => entry.Key).ToList();
            var cache = new DeclarationRequestCache(store, snapshotId, includeGenerated);
            cache.PrepareSymbols(resolvedIds, cancellationToken);

            var annotationsBySymbol = new Dictionary<string, List<SurfacePayloads.AnnotationPayload>>(StringComparer.Ordinal);
            if (resolvedIds.Count > 0)
            {
                foreach (var annotation in store.GetAnnotations(snapshotId, resolvedIds))
                {
                    if (!annotationsBySymbol.TryGetValue(annotation.SymbolId, out var list))
                        annotationsBySymbol[annotation.SymbolId] = list = [];
                    list.Add(SurfacePayloads.AnnotationRow(annotation));
                }
            }

            var parts = resolvedIds.Count == 0
                ? []
                : store.GetDeclarationParts(snapshotId, resolvedIds, includeGenerated: true, partsView, includeContent: true, cancellationToken);

            foreach (var entry in visibleEntries)
            {
                if (entry.Info is null)
                    continue;
                try
                {
                    var info = cache.GetLoadedSymbolInfo(entry.Key)
                               ?? throw new McpProtocolException($"Symbol '{entry.Key}' not found in snapshot '{snapshotId}'.", McpErrorCode.InvalidParams);
                    var symbolParts = parts.TryGetValue(entry.Key, out var list) ? list : [];
                    entry.Locations = BuildLocations(symbolParts, entry.Key);
                    entry.Annotations = annotationsBySymbol.TryGetValue(entry.Key, out var annotations) ? annotations : [];
                    if (viewArg != "summary")
                    {
                        var sourceParts = includeGenerated ? symbolParts : symbolParts.Where(static part => !part.IsGenerated).ToList();
                        var source = BuildSource(sourceParts, isSurrounding, effectiveContextLines);
                        if (viewArg == "source")
                        {
                            if (source is null && isSurrounding)
                            {
                                var declared = BuildSource(sourceParts, isSurrounding: false, effectiveContextLines);
                                source = declared;
                            }
                        }
                        else if (source is null)
                        {
                            var message = isSurrounding
                                ? $"Surrounding lines not found for symbol '{info.SymbolId.Value}' with view '{viewArg}'."
                                : $"Source not found for symbol '{info.SymbolId.Value}' with view '{viewArg}'.";
                            throw new McpProtocolException(message, McpErrorCode.InvalidParams);
                        }

                        entry.Source = source;
                    }
                }
                catch (McpProtocolException ex) when (batchMode)
                {
                    entry.Error = ex.Message;
                    entry.Info = null;
                }
            }

            var freshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
            var fullItems = new JsonElement[entries.Count];
            for (var i = start; i < entries.Count; i++)
                fullItems[i] = BuildFullItem(entries[i]);
            var total = entries.Count;

            JsonElement ComposeItems(int returned, JsonElement? cutItem = null)
            {
                if (returned == 0)
                    return JsonSerializer.SerializeToElement(new McpGetSymbolResponse(snapshotId, freshness, true, [], BuildPage(start, 0, total)), LurpJsonOptions.Compact);
                var items = new List<JsonElement>(returned);
                for (var i = start; i < start + returned - 1; i++)
                    items.Add(fullItems[i]);
                items.Add(cutItem ?? fullItems[start + returned - 1]);
                return JsonSerializer.SerializeToElement(new McpGetSymbolResponse(snapshotId, freshness, true, items, BuildPage(start, returned, total)), LurpJsonOptions.Compact);
            }

            PageEnvelope BuildPage(int startIndex, int returned, int count)
            {
                var hasMore = startIndex + returned < count && returned > 0;
                var nextCursor = hasMore
                    ? new SymbolBatchCursor(snapshotId, fingerprint, entries[startIndex + returned - 1].Key).Encode()
                    : null;
                return PageEnvelope.Keyset(returned, count, nextCursor, nextCursor is null ? null : PageEnds.Size, startIndex);
            }

            int Measure(JsonElement element) => PageByteCap.Utf8Bytes(element.GetRawText());

            if (start >= total)
                return McpToolResult.Success(ComposeItems(0), budget);

            var available = total - start;
            bool FitsWhole(int n) => Measure(ComposeItems(n)) <= budget;
            var whole = PageByteCap.LargestFitting(0, available, FitsWhole);
            if (whole == available)
                return McpToolResult.Success(ComposeItems(available), budget);
            if (whole is { } wholeCount && wholeCount > 0)
            {
                if (TryCutItem(start + wholeCount, wholeCount, out var cutElement))
                    return McpToolResult.Success(cutElement, budget);
                return McpToolResult.Success(ComposeItems(wholeCount), budget);
            }

            if (TryCutItem(start, 0, out var firstCut))
                return McpToolResult.Success(firstCut, budget);

            return McpToolResult.Success(SmallestCutItem(start) ?? ComposeItems(1), budget);

            JsonElement? SmallestCutItem(int entryIndex)
            {
                var entry = entries[entryIndex];
                if (entry.Error is not null || entry.Source is null)
                    return null;
                var cuts = BuildCutCandidates(entry.Source);
                if (cuts.Count == 0)
                    return null;
                return ComposeWithCut(0, BuildCutItem(entry, CutAt(entry.Source, cuts[0])));
            }

            bool TryCutItem(int entryIndex, int itemsBefore, out JsonElement composed)
            {
                composed = default;
                if (entryIndex >= total)
                    return false;
                var entry = entries[entryIndex];
                if (entry.Error is not null || entry.Source is null)
                    return false;
                var cuts = BuildCutCandidates(entry.Source);
                if (cuts.Count == 0)
                    return false;
                var best = PageByteCap.LargestFitting(0, cuts.Count - 1,
                    candidateIndex => Measure(ComposeWithCut(itemsBefore, BuildCutItem(entry, CutAt(entry.Source, cuts[candidateIndex])))) <= budget);
                if (best is null)
                    return false;
                composed = ComposeWithCut(itemsBefore, BuildCutItem(entry, CutAt(entry.Source, cuts[best.Value])));
                return true;
            }

            JsonElement ComposeWithCut(int itemsBefore, JsonElement cutItem)
            {
                var returned = itemsBefore + 1;
                var items = new List<JsonElement>(returned);
                for (var i = start; i < start + itemsBefore; i++)
                    items.Add(fullItems[i]);
                items.Add(cutItem);
                return JsonSerializer.SerializeToElement(new McpGetSymbolResponse(snapshotId, freshness, true, items, BuildPage(start, returned, total)), LurpJsonOptions.Compact);
            }
        }, cancellationToken);
    }

    private static List<DeclarationLocation> BuildLocations(List<DeclarationPart> parts, string symbolId)
    {
        var locations = new List<DeclarationLocation>();
        foreach (var part in parts)
        {
            var location = SourceLineMap.MapDeclaration(part.DocumentPath, part.FullStart, part.FullEnd,
                part.LineStarts, part.Content, part.IsGenerated, part.DocumentVersionId, symbolId);
            if (location is not null)
                locations.Add(location);
        }
        return locations;
    }

    private static SymbolSource? BuildSource(List<DeclarationPart> parts, bool isSurrounding, int contextLines)
    {
        var segments = new List<SourceSegment>();
        foreach (var part in parts)
        {
            if (part.Content is null || part.ViewStart is null || part.ViewEnd is null)
                continue;

            string text;
            int startLine;
            if (isSurrounding)
            {
                if (part.LineStarts is not { Length: > 0 })
                    continue;
                var startIndex = SourceLineMap.FindLineIndex(part.LineStarts, part.ViewStart.Value);
                var endIndex = SourceLineMap.FindEndLineIndex(part.LineStarts, part.ViewStart.Value, part.ViewEnd.Value);
                var (byteStart, byteEnd, firstLine, _) = SourceLineMap.ExpandLineWindow(
                    part.LineStarts, startIndex, endIndex, contextLines, part.Content.Length);
                text = SourceLineMap.SliceUtf8(part.Content, byteStart, byteEnd, part.DocumentVersionId);
                startLine = LineNumbers.ToOneBased(firstLine);
            }
            else
            {
                text = SourceLineMap.SliceUtf8(part.Content, part.ViewStart.Value, part.ViewEnd.Value, part.DocumentVersionId);
                startLine = part.LineStarts is { Length: > 0 }
                    ? LineNumbers.ToOneBased(SourceLineMap.FindLineIndex(part.LineStarts, part.ViewStart.Value))
                    : 1;
            }

            if (segments.Any(segment => string.Equals(segment.Text, text, StringComparison.Ordinal)))
                continue;
            segments.Add(new SourceSegment(text, part.DocumentPath, startLine));
        }

        return segments.Count == 0
            ? null
            : new SymbolSource(string.Join("\n\n", segments.Select(static segment => segment.Text)), segments);
    }

    private static List<CutPoint> BuildCutCandidates(SymbolSource source)
    {
        var candidates = new List<CutPoint>();
        var offset = 0;
        for (var segmentIndex = 0; segmentIndex < source.Segments.Count; segmentIndex++)
        {
            var segment = source.Segments[segmentIndex];
            if (segmentIndex > 0)
                offset += 2;
            var newlines = 0;
            for (var index = 0; index < segment.Text.Length; index++)
            {
                if (segment.Text[index] != '\n')
                    continue;
                newlines++;
                var cutOffset = offset + index + 1;
                if (cutOffset == source.Text.Length)
                    continue;
                var document = segment.DocumentPath;
                var startLine = segment.StartLine + newlines;
                if (index == segment.Text.Length - 1 && segmentIndex + 1 < source.Segments.Count)
                {
                    var next = source.Segments[segmentIndex + 1];
                    document = next.DocumentPath;
                    startLine = next.StartLine;
                }
                candidates.Add(new CutPoint(cutOffset, document, startLine));
            }
            offset += segment.Text.Length;
        }
        return candidates;
    }

    private static CutCandidate CutAt(SymbolSource source, CutPoint point) =>
        new(source.Text[..point.Offset], point.DocumentPath, point.StartLine);

    private static JsonElement BuildFullItem(BatchEntry entry) =>
        entry.Error is not null
            ? BuildErrorItem(entry.Requested, entry.Error)
            : BuildSymbolItem(entry, entry.Source?.Text, null);

    private static JsonElement BuildCutItem(BatchEntry entry, CutCandidate cut) =>
        BuildSymbolItem(entry, cut.Text, cut);

    private static JsonElement BuildErrorItem(IReadOnlyList<string> requested, string error)
    {
        var item = new JsonObject
        {
            ["requested"] = new JsonArray(requested.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["error"] = error
        };
        return JsonSerializer.SerializeToElement(item);
    }

    private static JsonElement BuildSymbolItem(BatchEntry entry, string? source, CutCandidate? cut)
    {
        var data = McpSymbolEnvelope.Build(entry.Info!, entry.Locations);
        var item = JsonSerializer.SerializeToNode(data, LurpJsonOptions.Compact)!.AsObject();
        item["source"] = source is null ? null : JsonValue.Create(source);
        item["annotations"] = JsonSerializer.SerializeToNode(entry.Annotations, LurpJsonOptions.Compact);
        item["requested"] = new JsonArray(entry.Requested.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray());
        if (cut is not null)
        {
            item["source_truncated"] = true;
            item["continue_with"] = new JsonObject
            {
                ["tool"] = "lurp_get_source",
                ["document"] = cut.DocumentPath,
                ["start_line"] = cut.StartLine
            };
        }
        return JsonSerializer.SerializeToElement(item);
    }

    private sealed class BatchEntry(string key, string requested, IndexedSymbolInfo? info = null, string? error = null)
    {
        public string Key { get; } = key;
        public List<string> Requested { get; } = [requested];
        public IndexedSymbolInfo? Info { get; set; } = info;
        public string? Error { get; set; } = error;
        public List<DeclarationLocation> Locations { get; set; } = [];
        public List<SurfacePayloads.AnnotationPayload> Annotations { get; set; } = [];
        public SymbolSource? Source { get; set; }
    }

    private sealed record SourceSegment(string Text, string DocumentPath, int StartLine);

    private sealed record SymbolSource(string Text, IReadOnlyList<SourceSegment> Segments);

    private sealed record CutCandidate(string Text, string DocumentPath, int StartLine);
    private sealed record CutPoint(int Offset, string DocumentPath, int StartLine);
}
