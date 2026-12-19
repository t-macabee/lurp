using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
namespace Lurp.Tests;
using System.Text.Json;
internal sealed class FakeCapsuleEdgeStore(List<EdgeRecord> edges, List<AnnotationRecord>? annotations = null) : IEdgeStore
{
    public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default)
    {
        var filtered = edges.Where(edge => edge.SnapshotId == snapshotId);
        if (symbolId != null)
            filtered = filtered.Where(edge => edge.SourceSymbolId == symbolId || edge.TargetSymbolId == symbolId);
        return [.. filtered];
    }

    public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
        FakeEdgePages.ReadIncomingPage(edges, snapshotId, ownerIds, kinds, after, cancellationToken);

    public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
        FakeEdgePages.ReadOutgoingPage(edges, snapshotId, ownerIds, kinds, after, cancellationToken);

    public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
        FakeEdgePages.CountIncoming(edges, snapshotId, ownerIds, kinds);

    public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
        FakeEdgePages.CountOutgoing(edges, snapshotId, ownerIds, kinds);

    public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
        bool includeGenerated, CancellationToken cancellationToken = default) =>
        FakeEdgePages.ReadScopedEvidence(edges, snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
        string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples)
    {
        var wanted = edgeTriples.ToHashSet();
        return edges
            .Where(edge => edge.SnapshotId == snapshotId && wanted.Contains((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)))
            .GroupBy(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))
            .ToDictionary(group => group.Key, group => group.SelectMany(edge => edge.Sites).ToList());
    }

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
        string snapshotId, IEnumerable<EdgeRecord> records, bool includeGenerated)
    {
        var wanted = records.Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToHashSet();
        var result = new Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>>();
        foreach (var edge in edges.Where(edge => edge.SnapshotId == snapshotId &&
                     wanted.Contains((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))))
        {
            var evidences = new List<EdgeSiteEvidence>();
            if (edge.Evidence.Count > 0)
                evidences.AddRange(edge.Evidence.Where(evidence => includeGenerated || !evidence.IsCrossGenerated));
            else if (edge.Sites.Count > 0)
            {
                if (includeGenerated || !edge.IsCrossGenerated)
                    evidences.AddRange(edge.Sites.Select(site =>
                        new EdgeSiteEvidence(site, edge.Provenance ?? string.Empty, edge.ExtractorVersion ?? string.Empty, false)));
            }
            else if ((includeGenerated || !edge.IsCrossGenerated) && edge.SourceDocumentPath != null &&
                     edge.SourceStartLine.HasValue && edge.SourceStartColumn.HasValue &&
                     edge.SourceEndLine.HasValue && edge.SourceEndColumn.HasValue)
            {
                evidences.Add(new EdgeSiteEvidence(
                    new EdgeSite(edge.SourceDocumentPath, edge.SourceStartLine.Value, edge.SourceStartColumn.Value,
                        edge.SourceEndLine.Value, edge.SourceEndColumn.Value),
                    edge.Provenance ?? string.Empty, edge.ExtractorVersion ?? string.Empty, false));
            }

            foreach (var evidence in evidences)
            {
                var hydrated = evidence with
                {
                    TypeArgumentsJson = evidence.TypeArgumentsJson ?? edge.TypeArgumentsJson,
                    ReceiverTypeConstraintsJson = evidence.ReceiverTypeConstraintsJson ?? edge.ReceiverTypeConstraintsJson
                };
                var record = edge.WithSites([hydrated.Site], hydrated.TypeArgumentsJson,
                    hydrated.ReceiverTypeConstraintsJson, [hydrated], hydrated);
                var key = (record.SourceSymbolId, record.TargetSymbolId, record.Kind);
                if (!result.TryGetValue(key, out var list))
                    result[key] = list = [];
                list.Add(record);
            }
        }
        return result;
    }

    public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) => annotations ?? [];

    public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds)
    {
        if (annotations is null)
            return [];
        var wanted = symbolIds.ToHashSet(StringComparer.Ordinal);
        return annotations.Where(annotation => wanted.Contains(annotation.SymbolId)).ToList();
    }

    public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        var wanted = symbolIds.ToHashSet(StringComparer.Ordinal);
        return [.. edges.Where(edge => edge.SnapshotId == snapshotId &&
            (wanted.Contains(edge.SourceSymbolId) || wanted.Contains(edge.TargetSymbolId)))];
    }
}

internal sealed class FakeCapsuleDeclarationStore : IDeclarationStore
{
    private readonly Dictionary<string, IndexedSymbolInfo> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>> _accessors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationLocation>> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationSourceSpan>> _spans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationPart>> _parts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeclarationDocument> _documents = new(StringComparer.Ordinal);

    internal HashSet<string> GeneratedOnly { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ThrowOnParts { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ThrowOnDocumentVersions { get; } = new(StringComparer.Ordinal);
    internal List<List<string>> PartsRequests { get; } = [];
    internal List<List<string>> DocumentRequests { get; } = [];

    internal int SymbolInfoReads { get; private set; }

    internal void Add(string symbolId, string fullyQualifiedName, IndexedSymbolKind kind = IndexedSymbolKind.Method,
        string? source = null, string? metadataJson = null, string? document = null, int line = 1)
    {
        var parsed = SymbolId.TryParse(symbolId, out var symbol) ? symbol! : new SymbolId(symbolId, "fake");
        _symbols[symbolId] = new IndexedSymbolInfo(parsed, kind, fullyQualifiedName, metadataJson, 1, false);
        _sources[symbolId] = source;
        _locations[symbolId] = document == null ? [] : [new DeclarationLocation(document, line, 0, line, 10, false)];
        if (source == null && document == null)
            return;
        var versionId = "fake:" + symbolId;
        var prefix = document == null ? string.Empty : new string('\n', Math.Max(0, line - 1));
        var content = System.Text.Encoding.UTF8.GetBytes(prefix + (source ?? string.Empty));
        var lineStarts = document == null ? null : Enumerable.Range(0, Math.Max(1, line)).ToArray();
        var start = System.Text.Encoding.UTF8.GetByteCount(prefix);
        var end = start + System.Text.Encoding.UTF8.GetByteCount(source ?? string.Empty);
        _parts[symbolId] = [new DeclarationPart(symbolId, versionId, document ?? string.Empty, false, start, end)];
        _documents[versionId] = new DeclarationDocument(versionId, content, lineStarts);
    }

    internal void AddPart(string symbolId, string source, string document, int line)
    {
        var versionId = $"fake:{symbolId}:{_parts.GetValueOrDefault(symbolId)?.Count ?? 0}";
        var prefix = new string('\n', Math.Max(0, line - 1));
        var content = System.Text.Encoding.UTF8.GetBytes(prefix + source);
        var lineStarts = Enumerable.Range(0, Math.Max(1, line)).ToArray();
        var start = System.Text.Encoding.UTF8.GetByteCount(prefix);
        var end = start + System.Text.Encoding.UTF8.GetByteCount(source);
        if (!_parts.TryGetValue(symbolId, out var parts))
            _parts[symbolId] = parts = [];
        parts.Add(new DeclarationPart(symbolId, versionId, document, false, start, end));
        _documents[versionId] = new DeclarationDocument(versionId, content, lineStarts);
    }

    internal void SetAccessors(string symbolId, List<(string SymbolId, string AccessorKind)> accessors) =>
        _accessors[symbolId] = accessors;

    public void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations) =>
        throw new NotSupportedException();

    public IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId)
    {
        SymbolInfoReads++;
        return _symbols.GetValueOrDefault(symbolId);
    }

    public Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, IndexedSymbolInfo>(StringComparer.Ordinal);
        foreach (var symbolId in symbolIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SymbolInfoReads++;
            if (_symbols.TryGetValue(symbolId, out var info))
                result[symbolId] = info;
        }
        return result;
    }

    public Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId,
        IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, List<(string SymbolId, string AccessorKind)>>(StringComparer.Ordinal);
        foreach (var symbolId in associatedSymbolIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result[symbolId] = _accessors.TryGetValue(symbolId, out var accessors) ? [.. accessors] : [];
        }
        return result;
    }

    public string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false) =>
        _sources.GetValueOrDefault(symbolId);

    public IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds) =>
        symbolIds.Where(GeneratedOnly.Contains).ToHashSet(StringComparer.Ordinal);

    public Dictionary<string, List<DeclarationSourceSpan>> GetDeclarationSourceSpans(
        string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated) =>
        symbolIds.Where(_spans.ContainsKey).ToDictionary(id => id, id => _spans[id], StringComparer.Ordinal);

    public Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds,
        bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        PartsRequests.Add(ids);
        if (ids.Any(ThrowOnParts.Contains))
            throw new InvalidOperationException("materialized a later candidate");
        var result = new Dictionary<string, List<DeclarationPart>>(StringComparer.Ordinal);
        foreach (var symbolId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_symbols.ContainsKey(symbolId) || (!includeGenerated && GeneratedOnly.Contains(symbolId)))
                continue;
            if (_parts.TryGetValue(symbolId, out var parts))
                result[symbolId] = [.. parts];
        }
        return result;
    }

    public Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId,
        IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default)
    {
        var ids = documentVersionIds.Distinct(StringComparer.Ordinal).ToList();
        DocumentRequests.Add(ids);
        if (ids.Any(ThrowOnDocumentVersions.Contains))
            throw new InvalidOperationException("materialized a later document");
        var result = new Dictionary<string, DeclarationDocument>(StringComparer.Ordinal);
        foreach (var versionId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_documents.TryGetValue(versionId, out var document))
                result[versionId] = document;
        }
        return result;
    }

    public Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths)
    {
        var result = new Dictionary<string, SnapshotDocumentInfo>(StringComparer.Ordinal);
        foreach (var path in documentPaths.Distinct(StringComparer.Ordinal))
        {
            foreach (var pair in _documents)
            {
                if (_locations.Values.SelectMany(locations => locations).Any(location => location.DocumentPath == path) &&
                    pair.Value.Content != null)
                {
                    result[path] = new SnapshotDocumentInfo(path, pair.Key, pair.Value.Content.Length);
                    break;
                }
            }
        }
        return result;
    }

    public string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated) => null;

    public string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated) => null;

    public List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false) =>
        _locations.GetValueOrDefault(symbolId) ?? [];

    public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default) => [];

    public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) => [];

    public Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default) => [];

    public List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds) =>
        throw new NotSupportedException();

    public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false) => null;
}
