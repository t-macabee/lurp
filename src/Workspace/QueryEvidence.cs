using System.Text;

namespace Lurp.Workspace;

internal static class QueryEvidenceLevels
{
    internal const string None = "none";
    internal const string Signature = "signature";
    internal const string SiteLine = "site_line";
    internal const string MemberBody = "member_body";

    internal static readonly string[] Values = [None, Signature, SiteLine, MemberBody];
}

internal sealed class QueryEvidence
{
    internal const long MaxSourceBytes = 4_000_000;

    private readonly IDeclarationStore? _store;
    private readonly DeclarationRequestCache? _cache;
    private readonly string _snapshotId;
    private readonly bool _includeGenerated;
    private readonly string _level;

    internal QueryEvidence(IDeclarationStore store, string snapshotId, bool includeGenerated, string level)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _snapshotId = snapshotId ?? throw new ArgumentNullException(nameof(snapshotId));
        _includeGenerated = includeGenerated;
        _level = level;
    }

    internal QueryEvidence(DeclarationRequestCache cache, string level)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _snapshotId = string.Empty;
        _includeGenerated = cache.IncludeGenerated;
        _level = level;
    }

    internal string Level => _level;

    internal QueryEvidencePrepared Prepare(IReadOnlyList<QueryRow> rows, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var signatureParts = new Dictionary<string, List<DeclarationPart>>(StringComparer.Ordinal);
        var bodyParts = new Dictionary<string, List<DeclarationPart>>(StringComparer.Ordinal);
        var pathInfos = new Dictionary<string, SnapshotDocumentInfo>(StringComparer.Ordinal);
        var rowDocuments = new List<List<(string VersionId, long Bytes)>>(rows.Count);

        if (_level is QueryEvidenceLevels.Signature or QueryEvidenceLevels.MemberBody)
        {
            var symbolIds = rows.Select(static row => row.symbol.symbol_id).Distinct(StringComparer.Ordinal).ToList();
            if (symbolIds.Count > 0)
            {
                if (_cache != null)
                {
                    signatureParts = _cache.GetViewedParts(symbolIds, ViewKind.Signature, false, token);
                    if (_level == QueryEvidenceLevels.MemberBody)
                        bodyParts = _cache.GetViewedParts(symbolIds, ViewKind.Body, false, token);
                }
                else
                {
                    signatureParts = _store!.GetDeclarationParts(_snapshotId, symbolIds, _includeGenerated,
                        ViewKind.Signature, includeContent: false, token);
                    if (_level == QueryEvidenceLevels.MemberBody)
                        bodyParts = _store.GetDeclarationParts(_snapshotId, symbolIds, _includeGenerated,
                            ViewKind.Body, includeContent: false, token);
                }
            }

            foreach (var row in rows)
            {
                var rowDocs = new List<(string, long)>();
                foreach (var parts in new[] { signatureParts, bodyParts })
                {
                    if (!parts.TryGetValue(row.symbol.symbol_id, out var list))
                        continue;
                    foreach (var part in list)
                    {
                        rowDocs.Add((part.DocumentVersionId, part.DocumentBytes ?? 0));
                    }
                }

                rowDocuments.Add(rowDocs);
            }
        }
        else if (_level == QueryEvidenceLevels.SiteLine)
        {
            var paths = rows.SelectMany(static row => row.sites)
                .Select(static site => site.document)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (paths.Count > 0)
                pathInfos = _cache != null
                    ? _cache.LookupSnapshotDocuments(paths)
                    : _store!.LookupSnapshotDocuments(_snapshotId, paths);

            foreach (var row in rows)
            {
                var rowDocs = new List<(string, long)>();
                foreach (var site in row.sites)
                {
                    if (!pathInfos.TryGetValue(site.document, out var info))
                        continue;
                    rowDocs.Add((info.DocumentVersionId, info.DocumentBytes ?? 0));
                }

                rowDocuments.Add(rowDocs);
            }
        }
        else
        {
            foreach (var _ in rows)
                rowDocuments.Add([]);
        }

        var allowed = 0;
        var sourceCapStop = false;
        var seenDocs = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;
        for (var index = 0; index < rows.Count; index++)
        {
            var newDocs = new List<(string VersionId, long Bytes)>();
            var seenInRow = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (versionId, bytes) in rowDocuments[index])
            {
                if (!seenInRow.Add(versionId) || seenDocs.Contains(versionId))
                    continue;
                newDocs.Add((versionId, bytes));
            }

            var add = newDocs.Sum(static item => item.Bytes);
            if (allowed > 0 && totalBytes + add > MaxSourceBytes)
            {
                sourceCapStop = true;
                break;
            }

            foreach (var (versionId, _) in newDocs)
            {
                seenDocs.Add(versionId);
            }

            totalBytes += add;
            allowed++;
        }

        var documents = seenDocs.Count == 0
            ? new Dictionary<string, DeclarationDocument>(StringComparer.Ordinal)
            : _cache != null
                ? _cache.GetDocuments(seenDocs, token)
                : _store!.GetDeclarationDocuments(_snapshotId, seenDocs, token);

        return new QueryEvidencePrepared(_level, signatureParts, bodyParts, pathInfos, documents,
            allowed, sourceCapStop);
    }
}

internal sealed class QueryEvidencePrepared
{
    internal static readonly AsyncLocal<Action<string>?> RenderObserver = new();

    private readonly string _level;
    private readonly Dictionary<string, List<DeclarationPart>> _signatureParts;
    private readonly Dictionary<string, List<DeclarationPart>> _bodyParts;
    private readonly Dictionary<string, SnapshotDocumentInfo> _pathInfos;
    private readonly Dictionary<string, DeclarationDocument> _documents;

    internal QueryEvidencePrepared(
        string level,
        Dictionary<string, List<DeclarationPart>> signatureParts,
        Dictionary<string, List<DeclarationPart>> bodyParts,
        Dictionary<string, SnapshotDocumentInfo> pathInfos,
        Dictionary<string, DeclarationDocument> documents,
        int allowedRowCount,
        bool sourceCapStop)
    {
        _level = level;
        _signatureParts = signatureParts;
        _bodyParts = bodyParts;
        _pathInfos = pathInfos;
        _documents = documents;
        AllowedRowCount = allowedRowCount;
        SourceCapStop = sourceCapStop;
    }

    internal int AllowedRowCount { get; }
    internal bool SourceCapStop { get; }

    private sealed record BodyPart(
        int Index,
        DeclarationPart Part,
        DeclarationDocument Document,
        int ViewStart,
        int ViewEnd,
        int StartLine,
        int EndLine);

    private List<BodyPart> BodyParts(QueryRow row)
    {
        var result = new List<BodyPart>();
        if (!_bodyParts.TryGetValue(row.symbol.symbol_id, out var parts))
            return result;
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (part.ViewStart is not { } start || part.ViewEnd is not { } end)
                continue;
            if (!_documents.TryGetValue(part.DocumentVersionId, out var document) ||
                document.Content is not { } content || document.LineStarts is not { Length: > 0 } lineStarts)
                continue;
            var startLine = LineNumbers.ToOneBased(SourceLineMap.FindLineIndex(lineStarts, start));
            var endLine = LineNumbers.ToOneBased(SourceLineMap.FindEndLineIndex(lineStarts, start, end));
            result.Add(new BodyPart(index, part, document, start, end, startLine, endLine));
        }
        return result;
    }

    internal int BodyLineCount(QueryRow row, int? resumePart, int? resumeLine)
    {
        var parts = BodyParts(row);
        var startPart = resumePart ?? 0;
        var startLine = resumeLine ?? 1;
        var total = 0;
        foreach (var part in parts)
        {
            if (part.Index < startPart)
                continue;
            var from = part.Index == startPart ? Math.Max(part.StartLine, startLine) : part.StartLine;
            if (from > part.EndLine)
                continue;
            total += part.EndLine - from + 1;
        }
        return total;
    }

    internal QueryEvidenceRender Render(
        QueryRow row,
        QuerySourceTable table,
        int? resumePart,
        int? resumeLine,
        int? maxBodyLines)
    {
        RenderObserver.Value?.Invoke(row.symbol.symbol_id);
        if (_level == QueryEvidenceLevels.SiteLine)
            return RenderSiteLines(row, table);
        var entries = new List<QueryEvidenceEntry>();
        var includeSignature = resumeLine == null && _level == QueryEvidenceLevels.MemberBody ||
                               _level == QueryEvidenceLevels.Signature;
        if (includeSignature)
        {
            var signatureIds = new List<string>();
            if (_signatureParts.TryGetValue(row.symbol.symbol_id, out var parts))
            {
                foreach (var part in parts)
                {
                    if (part.ViewStart is not { } start || part.ViewEnd is not { } end)
                        continue;
                    if (!_documents.TryGetValue(part.DocumentVersionId, out var document) ||
                        document.Content is not { } content || document.LineStarts is not { Length: > 0 } lineStarts)
                        continue;
                    var text = SourceLineMap.SliceUtf8(content, start, end, part.DocumentVersionId);
                    var startLine = LineNumbers.ToOneBased(SourceLineMap.FindLineIndex(lineStarts, start));
                    var endLine = LineNumbers.ToOneBased(SourceLineMap.FindEndLineIndex(lineStarts, start, end));
                    signatureIds.Add(table.Add(part.DocumentVersionId, start, end, part.DocumentPath,
                        startLine, endLine, text, null));
                }
            }

            if (signatureIds.Count > 0)
                entries.Add(new QueryEvidenceEntry(QueryEvidenceLevels.Signature, signatureIds, null, null));
        }

        if (_level == QueryEvidenceLevels.Signature)
            return new QueryEvidenceRender(entries, false, null, null);

        var bodyParts = BodyParts(row);
        if (bodyParts.Count == 0)
        {
            entries.Add(new QueryEvidenceEntry("body", null, "no_body", null));
            return new QueryEvidenceRender(entries, false, null, null);
        }

        var startPartIndex = resumePart ?? 0;
        var startLineConstraint = resumeLine ?? 1;
        var totalRemaining = BodyLineCount(row, resumePart, resumeLine);
        var shortenedByLimit = maxBodyLines != null && maxBodyLines.Value < totalRemaining;
        var remaining = maxBodyLines ?? int.MaxValue;
        var sourceIds = new List<string>();
        int? nextPart = null;
        int? nextLine = null;

        foreach (var part in bodyParts)
        {
            if (part.Index < startPartIndex)
                continue;
            var fromLine = part.Index == startPartIndex
                ? Math.Max(part.StartLine, startLineConstraint)
                : part.StartLine;
            if (fromLine > part.EndLine)
                continue;

            var available = part.EndLine - fromLine + 1;
            var take = Math.Min(available, remaining);
            if (take == 0)
            {
                nextPart = part.Index;
                nextLine = fromLine;
                if (shortenedByLimit && sourceIds.Count == 0)
                {
                    var pendingLineStarts = part.Document.LineStarts!;
                    var pendingByteStart = fromLine == part.StartLine ? part.ViewStart : pendingLineStarts[fromLine - 1];
                    if (pendingByteStart < part.ViewStart)
                        pendingByteStart = part.ViewStart;
                    var pendingRanges = new List<QuerySourceRange>
                    {
                        new(fromLine, part.EndLine, false)
                    };
                    sourceIds.Add(table.Add(part.Part.DocumentVersionId, pendingByteStart, pendingByteStart,
                        part.Part.DocumentPath, fromLine, fromLine, string.Empty, pendingRanges));
                }
                break;
            }

            var content = part.Document.Content!;
            var lineStarts = part.Document.LineStarts!;
            var byteStart = fromLine == part.StartLine ? part.ViewStart : lineStarts[fromLine - 1];
            if (byteStart < part.ViewStart)
                byteStart = part.ViewStart;
            var lastLine = fromLine + take - 1;
            int byteEnd;
            if (lastLine >= part.EndLine)
            {
                byteEnd = part.ViewEnd;
            }
            else
            {
                byteEnd = lineStarts[lastLine];
                if (byteEnd > part.ViewEnd)
                    byteEnd = part.ViewEnd;
                if (byteEnd < byteStart)
                    byteEnd = byteStart;
            }

            var text = SourceLineMap.SliceUtf8(content, byteStart, byteEnd, part.Part.DocumentVersionId);
            IReadOnlyList<QuerySourceRange>? ranges = null;
            if (shortenedByLimit)
            {
                var rangeList = new List<QuerySourceRange>
                {
                    new(fromLine, lastLine, true)
                };
                if (lastLine < part.EndLine)
                    rangeList.Add(new QuerySourceRange(lastLine + 1, part.EndLine, false));
                ranges = rangeList;
            }

            sourceIds.Add(table.Add(part.Part.DocumentVersionId, byteStart, byteEnd, part.Part.DocumentPath,
                fromLine, lastLine, text, ranges));
            remaining -= take;

            if (remaining == 0)
            {
                if (lastLine < part.EndLine)
                {
                    nextPart = part.Index;
                    nextLine = lastLine + 1;
                }
                else
                {
                    var next = bodyParts.FirstOrDefault(candidate => candidate.Index > part.Index);
                    if (next != null)
                    {
                        nextPart = next.Index;
                        nextLine = next.StartLine;
                    }
                }
                break;
            }
        }

        if (maxBodyLines == 0 || shortenedByLimit)
        {
            if (nextPart == null && shortenedByLimit && bodyParts.Count > 0)
            {
                var first = bodyParts.FirstOrDefault(candidate => candidate.Index >= startPartIndex);
                if (first != null)
                {
                    nextPart = first.Index;
                    nextLine = first.Index == startPartIndex
                        ? Math.Max(first.StartLine, startLineConstraint)
                        : first.StartLine;
                }
            }
        }

        var shortened = shortenedByLimit && nextPart != null;
        entries.Add(new QueryEvidenceEntry("body", sourceIds, null, null));
        return new QueryEvidenceRender(entries, shortened, shortened ? nextPart : null, shortened ? nextLine : null);
    }

    private QueryEvidenceRender RenderSiteLines(QueryRow row, QuerySourceTable table)
    {
        var entries = new List<QueryEvidenceEntry>();
        for (var index = 0; index < row.sites.Count; index++)
        {
            var site = row.sites[index];
            if (!_pathInfos.TryGetValue(site.document, out var info) ||
                !_documents.TryGetValue(info.DocumentVersionId, out var document) ||
                document.Content is not { } content ||
                document.LineStarts is not { Length: > 0 } lineStarts)
            {
                entries.Add(new QueryEvidenceEntry(QueryEvidenceLevels.SiteLine, null, "document_not_indexed", index));
                continue;
            }

            var startLine = Math.Clamp(site.line, 1, lineStarts.Length);
            var endLine = Math.Clamp(site.end_line, startLine, lineStarts.Length);
            var (byteStart, byteEnd, first, last) = SourceLineMap.ExpandLineWindow(
                lineStarts, startLine - 1, endLine - 1, 0, content.Length);
            var text = SourceLineMap.SliceUtf8(content, byteStart, byteEnd, info.DocumentVersionId);
            var id = table.Add(info.DocumentVersionId, byteStart, byteEnd, site.document,
                LineNumbers.ToOneBased(first), LineNumbers.ToOneBased(last), text, null);
            entries.Add(new QueryEvidenceEntry(QueryEvidenceLevels.SiteLine, [id], null, index));
        }

        return new QueryEvidenceRender(entries, false, null, null);
    }
}

internal sealed class QuerySourceTable
{
    private readonly Dictionary<(string DocumentVersionId, int Start, int End), QuerySource> _byKey = new();
    private readonly List<QuerySource> _sources = [];

    internal IReadOnlyList<QuerySource> Sources => _sources;

    internal string Add(string documentVersionId, int byteStart, int byteEnd, string document,
        int startLine, int endLine, string text, IReadOnlyList<QuerySourceRange>? ranges)
    {
        var key = (documentVersionId, byteStart, byteEnd);
        if (_byKey.TryGetValue(key, out var existing))
            return existing.id;
        var source = new QuerySource($"s{_sources.Count + 1}", document, startLine, endLine, text, ranges);
        _sources.Add(source);
        _byKey[key] = source;
        return source.id;
    }
}

internal sealed record QueryEvidenceRender(
    IReadOnlyList<QueryEvidenceEntry> Entries,
    bool Shortened,
    int? ResumePartIndex,
    int? ResumeLine);
