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
    [Description("Inspect symbols, resolve a file+line(+column) declaration, list a file's declaration outline, or read a stored line window (for ~generated/... files or truncated source continuations). Pass exactly one of symbol, symbols (1 to 50), or file. " + HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. File alone returns a paged declaration outline (limit default 100, max 500; compiler-generated record members excluded); file+line(+0-based column) resolves the containing declaration (empty items when none contains the position); file+start_line/end_line reads stored source lines. View summary|source|signature|body|declaration|surrounding controls symbol payload; the `metadata` and `containing-type` views are CLI-only; every symbol reply carries the `metadata` object. context_lines is at most 475; source over max_bytes is cut at a line boundary with source_truncated=true and continue_with naming lurp_get_symbol with file and start_line.")]
    public CallToolResult LurpGetSymbol(
        [Description(HandlerBootstrap.AcceptedSymbolFormsText + " More than one match is an error. Mutually exclusive with symbols and file.")] string? symbol = null,
        [Description("1 to 50 symbol identifiers to resolve in first-request order. Mutually exclusive with symbol and file.")] string[]? symbols = null,
        [Description("Document path relative to the directory containing the solution, with forward slashes (including ~generated/... paths). Alone: paged declaration outline. With line: resolve declaration at location. With start_line/end_line: read stored source lines. Mutually exclusive with symbol and symbols.")] string? file = null,
        [Description("1-based line number in file to resolve the containing declaration.")] int? line = null,
        [Description("0-based character column on line to disambiguate multiple declarations on the same line (requires file and line).")] int? column = null,
        [Description("1-based inclusive start line in file for stored source window reads (mutually exclusive with line).")] int? start_line = null,
        [Description("1-based inclusive end line in file for stored source window reads (mutually exclusive with line).")] int? end_line = null,
        [Description("Payload view for symbol, symbols, or file+line: summary (default), source, signature, body, declaration or surrounding. The metadata and containing-type views are CLI-only.")] string? view = null,
        [Description("Lines of context for source/surrounding views or start_line/end_line windows (default 3 for symbol views, 0 for line windows; max 475).")] int? context_lines = null,
        [Description("Include source-generated symbols and declarations.")] bool? include_generated = null,
        [Description("Max declarations per page in file outline mode (default 100, max 500).")] int? limit = null,
        [Description("Continue from a previous page's page.next_cursor (symbols batch or file outline mode).")] string? cursor = null,
        string? snapshot_id = null,
        [Description(McpLimits.MaxBytesDescription)] int? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var budget = McpLimits.ResolvePayloadBudget(max_bytes);
        return _session.RunReadTool(snapshot_id, budget, (store, snapshotId, contentBudget) =>
        {
            var isActive = _session.IsActiveSnapshot(snapshotId);
            var hasSymbol = symbol is not null;
            var hasSymbols = symbols is not null;
            var hasFile = file is not null;
            var selectorCount = (hasSymbol ? 1 : 0) + (hasSymbols ? 1 : 0) + (hasFile ? 1 : 0);
            if (selectorCount > 1)
                throw new McpProtocolException("Provide exactly one of symbol, symbols, or file.", McpErrorCode.InvalidParams);
            if (!hasFile)
            {
                if (line.HasValue)
                    throw new McpProtocolException("line requires file.", McpErrorCode.InvalidParams);
                if (column.HasValue)
                    throw new McpProtocolException("column requires file and line.", McpErrorCode.InvalidParams);
                if (start_line.HasValue || end_line.HasValue)
                    throw new McpProtocolException("start_line and end_line require file.", McpErrorCode.InvalidParams);
            }

            if (selectorCount == 0)
                throw new McpProtocolException("Provide exactly one of symbol, symbols, or file.", McpErrorCode.InvalidParams);

            if (hasFile)
            {
                var normalized = HandlerBootstrap.NormalizeDocumentPath(file);
                if (string.IsNullOrWhiteSpace(normalized))
                    throw new McpProtocolException("file must be a non-empty string.", McpErrorCode.InvalidParams);

                var hasLine = line.HasValue;
                var hasLineWindow = start_line.HasValue || end_line.HasValue;
                if (hasLine && hasLineWindow)
                    throw new McpProtocolException("line cannot be combined with start_line or end_line.", McpErrorCode.InvalidParams);
                if (column.HasValue && !hasLine)
                    throw new McpProtocolException("column requires line.", McpErrorCode.InvalidParams);

                if (hasLine)
                {
                    if (limit.HasValue)
                        throw new McpProtocolException("limit is only valid in file outline mode (file without line, start_line, or end_line).", McpErrorCode.InvalidParams);
                    if (!string.IsNullOrEmpty(cursor))
                        throw new McpProtocolException("cursor is only valid with symbols or file outline mode.", McpErrorCode.InvalidParams);
                    if (line!.Value < 1)
                        throw new McpProtocolException("line must be a positive integer.", McpErrorCode.InvalidParams);
                    if (column.HasValue && column.Value < 0)
                        throw new McpProtocolException("column must be a non-negative integer.", McpErrorCode.InvalidParams);

                    var parsed = ParseViewAndContext(view, context_lines);
                    if (!store.DocumentExists(normalized, snapshotId))
                        throw new McpProtocolException(DocumentMessages.NotFound(normalized, snapshotId), McpErrorCode.InvalidParams);

                    var includeGenerated = include_generated ?? false;
                    var target = store.NavigateToLocation(normalized, line.Value, snapshotId, includeGenerated, column);
                    var locFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
                    if (target is null)
                        return McpToolResult.Success(new McpGetSymbolResponse(snapshotId, locFreshness, pinned: isActive, items: [], page: PageEnvelope.Keyset(0, 0, null, null, 0), document: normalized));

                    var info = store.GetSymbolInfo(target.SymbolId, snapshotId)
                               ?? throw new McpProtocolException($"Symbol '{target.SymbolId}' not found in snapshot '{snapshotId}'.", McpErrorCode.InvalidParams);
                    var requested = column.HasValue ? $"{normalized}:{line.Value}:{column.Value}" : $"{normalized}:{line.Value}";
                    var entry = new BatchEntry(info.SymbolId.Value, requested, info);
                    var ids = new List<string> { info.SymbolId.Value };
                    cancellationToken.ThrowIfCancellationRequested();

                    var annotations = store.GetAnnotations(snapshotId, ids).Select(SurfacePayloads.AnnotationRow).ToList();
                    var partsBySymbol = store.GetDeclarationParts(snapshotId, ids, includeGenerated: true, parsed.PartsView, includeContent: true, cancellationToken);
                    var symbolParts = partsBySymbol.TryGetValue(entry.Key, out var list) ? list : [];
                    AssignEntryPayload(parsed, includeGenerated, entry, symbolParts, annotations);

                    var fullItem = BuildFullItem(entry);
                    JsonElement ComposeLocation(JsonElement item) => JsonSerializer.SerializeToElement(
                        new McpGetSymbolResponse(snapshotId, locFreshness, pinned: isActive, items: [item], page: PageEnvelope.Keyset(1, 1, null, null, 0), document: normalized, target: target), LurpJsonOptions.Compact);

                    var fullResponse = ComposeLocation(fullItem);
                    if (PageByteCap.Utf8Bytes(fullResponse.GetRawText()) <= contentBudget)
                        return McpToolResult.Success(fullResponse);
                    if (entry.Source is not null)
                    {
                        var cuts = BuildCutCandidates(entry.Source);
                        if (cuts.Count > 0)
                        {
                            var best = PageByteCap.LargestFitting(0, cuts.Count - 1,
                                candidateIndex => PageByteCap.Utf8Bytes(ComposeLocation(BuildCutItem(entry, CutAt(entry.Source, cuts[candidateIndex]))).GetRawText()) <= contentBudget);
                            if (best is not null)
                                return McpToolResult.Success(ComposeLocation(BuildCutItem(entry, CutAt(entry.Source, cuts[best.Value]))));
                            return McpToolResult.Success(ComposeLocation(BuildCutItem(entry, CutAt(entry.Source, cuts[0]))));
                        }
                    }

                    return McpToolResult.Success(fullResponse);
                }

                if (hasLineWindow)
                {
                    if (limit.HasValue)
                        throw new McpProtocolException("limit is only valid in file outline mode (file without line, start_line, or end_line).", McpErrorCode.InvalidParams);
                    if (!string.IsNullOrEmpty(cursor))
                        throw new McpProtocolException("cursor is only valid with symbols or file outline mode.", McpErrorCode.InvalidParams);
                    if (!string.IsNullOrEmpty(view))
                        throw new McpProtocolException("view cannot be combined with start_line or end_line.", McpErrorCode.InvalidParams);
                    if (start_line.HasValue && start_line.Value < 1)
                        throw new McpProtocolException("start_line must be a positive integer (>=1).", McpErrorCode.InvalidParams);
                    if (end_line.HasValue && end_line.Value < 1)
                        throw new McpProtocolException("end_line must be a positive integer (>=1).", McpErrorCode.InvalidParams);
                    if (start_line.HasValue && end_line.HasValue && start_line.Value > end_line.Value)
                        throw new McpProtocolException("start_line must be <= end_line.", McpErrorCode.InvalidParams);
                    if (context_lines.HasValue && context_lines.Value < 0)
                        throw new McpProtocolException("context_lines must be a non-negative integer.", McpErrorCode.InvalidParams);
                    McpLimits.RequireAtMost(context_lines, McpLimits.MaxContextLines, "context_lines");

                    SourceSlice? slice;
                    try
                    {
                        slice = store.GetSourceSlice(normalized, snapshotId, start_line, end_line, context_lines);
                    }
                    catch (SourceLineOutOfRangeException ex)
                    {
                        throw new McpProtocolException(
                            $"start_line {ex.RequestedStartLine} is beyond the last line ({ex.TotalLines}) of '{normalized}'.",
                            McpErrorCode.InvalidParams);
                    }

                    if (slice is null)
                        throw new McpProtocolException(DocumentMessages.NotFound(normalized, snapshotId), McpErrorCode.InvalidParams);

                    var windowFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
                    var lineEnds = new List<int>();
                    for (var i = 0; i < slice.Source.Length; i++)
                    {
                        if (slice.Source[i] == '\n')
                            lineEnds.Add(i + 1);
                    }
                    if (lineEnds.Count == 0 || lineEnds[^1] < slice.Source.Length)
                        lineEnds.Add(slice.Source.Length);

                    McpGetSymbolResponse ComposeLines(int lineCount)
                    {
                        var full = lineCount == lineEnds.Count;
                        var text = slice.Source[..lineEnds[lineCount - 1]];
                        var actualEndLine = full ? slice.EndLine : slice.StartLine + lineCount - 1;
                        var continuation = full
                            ? null
                            : new SymbolSourceContinuation("lurp_get_symbol", normalized, actualEndLine + 1, end_line.HasValue ? slice.EndLine : null);
                        return new McpGetSymbolResponse(snapshotId, windowFreshness, pinned: isActive,
                            document: normalized, source: text, start_line: slice.StartLine, end_line: actualEndLine,
                            total_lines: slice.TotalLines, truncated: !full, continue_with: continuation);
                    }

                    var keptLines = PageByteCap.LargestFitting(1, lineEnds.Count,
                        count => PageByteCap.Utf8Bytes(JsonSerializer.Serialize(ComposeLines(count), LurpJsonOptions.Compact)) <= contentBudget) ?? 1;
                    return McpToolResult.Success(ComposeLines(keptLines));
                }

                if (!string.IsNullOrEmpty(view))
                    throw new McpProtocolException("view cannot be used in file outline mode (pass line, symbol, or symbols).", McpErrorCode.InvalidParams);
                if (context_lines.HasValue)
                    throw new McpProtocolException("context_lines cannot be used in file outline mode.", McpErrorCode.InvalidParams);

                var outlineIncludeGenerated = include_generated ?? false;
                var limitVal = McpLimits.RequirePositiveAtMost(limit, OutlineHandler.DefaultLimit, McpLimits.MaxLimit, "limit");
                var cursorObjOutline = McpSessionContext.DecodeCursor(cursor, OutlineCursor.TryDecode);
                DeclarationOutlinePage? page;
                try
                {
                    page = store.GetDeclarationsOutline(normalized, snapshotId, outlineIncludeGenerated, limitVal, cursorObjOutline);
                }
                catch (ArgumentException ex)
                {
                    throw new McpProtocolException(ex.Message, McpErrorCode.InvalidParams);
                }

                if (page is null)
                    throw new McpProtocolException(DocumentMessages.NotFound(normalized, snapshotId), McpErrorCode.InvalidParams);

                var outlineFreshness = _session.GetFreshnessJson(store, snapshotId, cancellationToken: cancellationToken);
                var declarations = page.Items.Select(SurfacePayloads.OutlineDeclaration).ToList();

                McpGetSymbolResponse ComposeOutline(int kept)
                {
                    var next = page.CursorAfter(kept, snapshotId, normalized, outlineIncludeGenerated);
                    var pageEnd = next is null ? null : kept < page.Items.Count ? PageEnds.Size : PageEnds.Limit;
                    return new McpGetSymbolResponse(snapshotId, outlineFreshness, pinned: isActive,
                        page: PageEnvelope.Keyset(kept, page.TotalCount, next, pageEnd, page.ConsumedBefore),
                        document: normalized, declarations: declarations.Take(kept).ToList());
                }

                return McpToolResult.Paged(page.Items.Count, ComposeOutline, contentBudget, enforceCeiling: false);
            }

            var singleMode = hasSymbol;
            var batchMode = hasSymbols;
            if (limit.HasValue)
                throw new McpProtocolException("limit is only valid in file outline mode (file without line, start_line, or end_line).", McpErrorCode.InvalidParams);
            if (singleMode && string.IsNullOrEmpty(symbol))
                throw new McpProtocolException("symbol must be a non-empty string.", McpErrorCode.InvalidParams);
            if (singleMode && !string.IsNullOrEmpty(cursor))
                throw new McpProtocolException("cursor is only valid with symbols or file outline mode.", McpErrorCode.InvalidParams);
            if (batchMode)
            {
                if (symbols!.Length < 1)
                    throw new McpProtocolException("symbols must contain at least 1 entry.", McpErrorCode.InvalidParams);
                McpLimits.RequireAtMost(symbols.Length, McpLimits.MaxSymbols, "symbols");
                if (symbols.Any(static entry => string.IsNullOrEmpty(entry)))
                    throw new McpProtocolException("symbols entries must be non-empty strings.", McpErrorCode.InvalidParams);
            }

            var parsedView = ParseViewAndContext(view, context_lines);
            var viewArg = parsedView.ViewArg;
            var contextLines = parsedView.ContextLines;
            var isSurrounding = parsedView.IsSurrounding;
            var partsView = parsedView.PartsView;
            var effectiveContextLines = parsedView.EffectiveContextLines;

            var includeGen = include_generated ?? false;
            var cursorObj = McpSessionContext.DecodeCursor(cursor, SymbolBatchCursor.TryDecode);
            if (cursorObj is not null && !string.Equals(cursorObj.SnapshotId, snapshotId, StringComparison.Ordinal))
                throw new McpProtocolException(
                    $"Cursor was issued for snapshot '{cursorObj.SnapshotId}', not '{snapshotId}'. Omit cursor to start again on this snapshot.", McpErrorCode.InvalidParams);

            var requests = singleMode ? [symbol!] : symbols!.ToList();
            var entries = new List<BatchEntry>();
            var byId = new Dictionary<string, BatchEntry>(StringComparer.Ordinal);
            for (var index = 0; index < requests.Count; index++)
            {
                var requested = requests[index];
                try
                {
                    var resolved = HandlerBootstrap.ResolveSymbolInfo(store, requested, snapshotId, includeGen);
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
            var fingerprint = SymbolBatchCursor.ComputeFingerprint(listHash, viewArg, contextLines, includeGen);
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
            cancellationToken.ThrowIfCancellationRequested();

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
                    var symbolParts = parts.TryGetValue(entry.Key, out var list) ? list : [];
                    var annotations = annotationsBySymbol.TryGetValue(entry.Key, out var rows) ? rows : [];
                    AssignEntryPayload(parsedView, includeGen, entry, symbolParts, annotations);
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
                    return JsonSerializer.SerializeToElement(new McpGetSymbolResponse(snapshotId, freshness, isActive, [], BuildPage(start, 0, total)), LurpJsonOptions.Compact);
                var items = new List<JsonElement>(returned);
                for (var i = start; i < start + returned - 1; i++)
                    items.Add(fullItems[i]);
                items.Add(cutItem ?? fullItems[start + returned - 1]);
                return JsonSerializer.SerializeToElement(new McpGetSymbolResponse(snapshotId, freshness, isActive, items, BuildPage(start, returned, total)), LurpJsonOptions.Compact);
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
                return McpToolResult.Success(ComposeItems(0));

            var available = total - start;
            bool FitsWhole(int n) => Measure(ComposeItems(n)) <= contentBudget;
            var whole = PageByteCap.LargestFitting(0, available, FitsWhole);
            if (whole == available)
                return McpToolResult.Success(ComposeItems(available));
            if (whole is { } wholeCount && wholeCount > 0)
            {
                if (TryCutItem(start + wholeCount, wholeCount, out var cutElement))
                    return McpToolResult.Success(cutElement);
                return McpToolResult.Success(ComposeItems(wholeCount));
            }

            if (TryCutItem(start, 0, out var firstCut))
                return McpToolResult.Success(firstCut);

            return McpToolResult.Success(SmallestCutItem(start) ?? ComposeItems(1));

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
                    candidateIndex => Measure(ComposeWithCut(itemsBefore, BuildCutItem(entry, CutAt(entry.Source, cuts[candidateIndex])))) <= contentBudget);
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
                return JsonSerializer.SerializeToElement(new McpGetSymbolResponse(snapshotId, freshness, isActive, items, BuildPage(start, returned, total)), LurpJsonOptions.Compact);
            }
        }, cancellationToken);
    }

    private static ParsedView ParseViewAndContext(string? view, int? context_lines)
    {
        var viewArg = string.IsNullOrEmpty(view) ? "summary" : view.ToLowerInvariant();
        if (RetiredSurfaces.ParameterMessage("lurp_get_symbol", "view", viewArg) is { } retiredView)
            throw new McpProtocolException(retiredView, McpErrorCode.InvalidParams);
        if (!GetSymbolHandler.McpViewNames.Contains(viewArg, StringComparer.Ordinal))
            throw new McpProtocolException($"view must be one of: {string.Join(", ", GetSymbolHandler.McpViewNames)}.", McpErrorCode.InvalidParams);
        if (context_lines.HasValue && context_lines.Value < 0)
            throw new McpProtocolException("context_lines must be a non-negative integer.", McpErrorCode.InvalidParams);
        McpLimits.RequireAtMost(context_lines, McpLimits.MaxContextLines, "context_lines");

        var contextLines = context_lines ?? GetSymbolHandler.DefaultContextLines;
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

        return new ParsedView(viewArg, contextLines, isSurrounding, partsView, effectiveContextLines);
    }

    private static void AssignEntryPayload(ParsedView parsed, bool includeGenerated, BatchEntry entry,
        List<DeclarationPart> symbolParts, List<SurfacePayloads.AnnotationPayload> annotations)
    {
        entry.Locations = BuildLocations(symbolParts, entry.Key);
        entry.Annotations = annotations;
        if (parsed.ViewArg == "summary")
            return;

        var sourceParts = includeGenerated ? symbolParts : symbolParts.Where(static part => !part.IsGenerated).ToList();
        var source = BuildSource(sourceParts, parsed.IsSurrounding, parsed.EffectiveContextLines);
        if (parsed.ViewArg == "source")
        {
            if (source is null && parsed.IsSurrounding)
            {
                var declared = BuildSource(sourceParts, isSurrounding: false, parsed.EffectiveContextLines);
                source = declared;
            }
        }
        else if (source is null)
        {
            var message = parsed.IsSurrounding
                ? $"Surrounding lines not found for symbol '{entry.Info!.SymbolId.Value}' with view '{parsed.ViewArg}'."
                : $"Source not found for symbol '{entry.Info!.SymbolId.Value}' with view '{parsed.ViewArg}'.";
            throw new McpProtocolException(message, McpErrorCode.InvalidParams);
        }

        entry.Source = source;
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
            item["continue_with"] = JsonSerializer.SerializeToNode(
                new SymbolSourceContinuation("lurp_get_symbol", cut.DocumentPath, cut.StartLine),
                LurpJsonOptions.Compact);
        }
        return JsonSerializer.SerializeToElement(item);
    }

    private sealed record ParsedView(string ViewArg, int ContextLines, bool IsSurrounding, ViewKind PartsView, int EffectiveContextLines);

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
