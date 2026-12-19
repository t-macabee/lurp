using Lurp.Storage;
using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class DeclarationRequestCache
{
    private readonly IDeclarationStore? _store;
    private readonly string _snapshotId;
    private readonly bool _includeGenerated;
    private readonly Dictionary<string, IndexedSymbolInfo?> _symbols = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedSymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement?> _metadata = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>> _accessors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedAccessors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationPart>> _parts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedParts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeclarationDocument?> _documents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationSourceSpan>> _sourceSpans = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedSourceSpans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationLocation>> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string SymbolId, ViewKind View, bool IncludeContent), List<DeclarationPart>> _viewedParts = new();
    private readonly HashSet<(string SymbolId, ViewKind View, bool IncludeContent)> _loadedViewedParts = new();
    private readonly Dictionary<string, SnapshotDocumentInfo> _documentInfos = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedDocumentInfos = new(StringComparer.Ordinal);

    internal DeclarationRequestCache(IDeclarationStore? store, string snapshotId, bool includeGenerated)
    {
        _store = store;
        _snapshotId = snapshotId;
        _includeGenerated = includeGenerated;
    }

    internal bool HasStore => _store != null;

    internal bool IncludeGenerated => _includeGenerated;

    internal void PrepareSymbols(IEnumerable<string> symbolIds, CancellationToken cancellationToken)
    {
        var missing = Missing(symbolIds, _loadedSymbols);
        if (missing.Count == 0)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = _store?.GetSymbolInfos(_snapshotId, missing, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var id in missing)
        {
            _symbols[id] = loaded != null && loaded.TryGetValue(id, out var info) ? info : null;
            _loadedSymbols.Add(id);
        }
    }

    internal IndexedSymbolInfo? GetSymbolInfo(string symbolId, CancellationToken cancellationToken)
    {
        if (!_loadedSymbols.Contains(symbolId))
            PrepareSymbols([symbolId], cancellationToken);
        return _symbols.GetValueOrDefault(symbolId);
    }

    internal IndexedSymbolInfo? GetLoadedSymbolInfo(string symbolId) => _symbols.GetValueOrDefault(symbolId);

    internal JsonElement? GetMetadata(string symbolId, CancellationToken cancellationToken)
    {
        if (!_metadata.TryGetValue(symbolId, out var metadata))
        {
            var info = GetSymbolInfo(symbolId, cancellationToken);
            _metadata[symbolId] = metadata = SymbolMetadata.Parse(info?.MetadataJson, symbolId);
        }
        return metadata;
    }

    internal void PrepareAccessors(IEnumerable<string> symbolIds, CancellationToken cancellationToken)
    {
        var missing = Missing(symbolIds, _loadedAccessors);
        if (missing.Count == 0)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = _store?.GetAccessorsBySymbol(_snapshotId, missing, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var id in missing)
        {
            _accessors[id] = loaded != null && loaded.TryGetValue(id, out var accessors) ? accessors : [];
            _loadedAccessors.Add(id);
        }
    }

    internal List<(string SymbolId, string AccessorKind)> GetAccessors(string symbolId, CancellationToken cancellationToken)
    {
        if (!_loadedAccessors.Contains(symbolId))
            PrepareAccessors([symbolId], cancellationToken);
        return _accessors.TryGetValue(symbolId, out var accessors) ? accessors : [];
    }

    internal void PrepareParts(IEnumerable<string> symbolIds, CancellationToken cancellationToken)
    {
        var missing = Missing(symbolIds, _loadedParts);
        if (missing.Count == 0)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = _store?.GetDeclarationParts(_snapshotId, missing, _includeGenerated, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var id in missing)
        {
            _parts[id] = loaded != null && loaded.TryGetValue(id, out var parts) ? parts : [];
            _loadedParts.Add(id);
        }
    }

    internal List<DeclarationPart> GetParts(string symbolId, CancellationToken cancellationToken)
    {
        if (!_loadedParts.Contains(symbolId))
            PrepareParts([symbolId], cancellationToken);
        return _parts.TryGetValue(symbolId, out var parts) ? parts : [];
    }

    internal void PrepareDocuments(IEnumerable<string> documentVersionIds, CancellationToken cancellationToken)
    {
        var missing = Missing(documentVersionIds, _loadedDocuments);
        if (missing.Count == 0)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = _store?.GetDeclarationDocuments(_snapshotId, missing, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var id in missing)
        {
            _documents[id] = loaded != null && loaded.TryGetValue(id, out var document) ? document : null;
            _loadedDocuments.Add(id);
        }
    }

    internal DeclarationDocument? GetDocument(string documentVersionId, CancellationToken cancellationToken)
    {
        if (!_loadedDocuments.Contains(documentVersionId))
            PrepareDocuments([documentVersionId], cancellationToken);
        return _documents.GetValueOrDefault(documentVersionId);
    }

    internal void PrepareDeclarationFacts(IEnumerable<string> symbolIds, CancellationToken cancellationToken)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        PrepareParts(ids, cancellationToken);
        var versions = new List<string>();
        foreach (var id in ids)
            foreach (var part in GetParts(id, cancellationToken))
                versions.Add(part.DocumentVersionId);
        PrepareDocuments(versions, cancellationToken);
    }

    internal string? GetSource(string symbolId, CancellationToken cancellationToken)
    {
        if (_sources.TryGetValue(symbolId, out var cached))
            return cached;
        var parts = GetParts(symbolId, cancellationToken);
        PrepareDocuments(parts.Select(static part => part.DocumentVersionId), cancellationToken);
        var result = DeclarationReadStore.ComposeSymbolSource(parts.Select(part =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = GetDocument(part.DocumentVersionId, cancellationToken);
            return (document?.Content, part.FullStart, part.FullEnd, part.DocumentVersionId);
        }));
        _sources[symbolId] = result;
        return result;
    }

    internal List<DeclarationLocation> GetLocations(string symbolId, CancellationToken cancellationToken)
    {
        // The same symbol recurs across tiers (direct callers, second-degree
        // context, registered implementations, change sites); memoize per
        // symbol so the declaration-location lookup is not repeated per item.
        if (_locations.TryGetValue(symbolId, out var cached))
            return cached;
        var parts = GetParts(symbolId, cancellationToken);
        PrepareDocuments(parts.Select(static part => part.DocumentVersionId), cancellationToken);
        var locations = new List<DeclarationLocation>();
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = GetDocument(part.DocumentVersionId, cancellationToken);
            var location = SourceLineMap.MapDeclaration(
                part.DocumentPath,
                part.FullStart,
                part.FullEnd,
                document?.LineStarts,
                document?.Content,
                part.IsGenerated,
                part.DocumentVersionId,
                symbolId);
            if (location != null)
                locations.Add(location);
        }
        _locations[symbolId] = locations;
        return locations;
    }


    internal void PrepareViewedParts(IEnumerable<string> symbolIds, ViewKind view, bool includeContent, CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        foreach (var id in symbolIds)
            if (!_loadedViewedParts.Contains((id, view, includeContent)) && !missing.Contains(id, StringComparer.Ordinal))
                missing.Add(id);
        if (missing.Count == 0)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = _store?.GetDeclarationParts(_snapshotId, missing, _includeGenerated, view, includeContent, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var id in missing)
        {
            _viewedParts[(id, view, includeContent)] = loaded != null && loaded.TryGetValue(id, out var parts) ? parts : [];
            _loadedViewedParts.Add((id, view, includeContent));
        }
    }

    internal Dictionary<string, List<DeclarationPart>> GetViewedParts(IEnumerable<string> symbolIds, ViewKind view, bool includeContent, CancellationToken cancellationToken)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        PrepareViewedParts(ids, view, includeContent, cancellationToken);
        return ids.ToDictionary(id => id, id => _viewedParts.GetValueOrDefault((id, view, includeContent), []), StringComparer.Ordinal);
    }

    internal Dictionary<string, DeclarationDocument> GetDocuments(IEnumerable<string> documentVersionIds, CancellationToken cancellationToken)
    {
        var ids = documentVersionIds.Distinct(StringComparer.Ordinal).ToList();
        PrepareDocuments(ids, cancellationToken);
        var result = new Dictionary<string, DeclarationDocument>(StringComparer.Ordinal);
        foreach (var id in ids)
            if (_documents.GetValueOrDefault(id) is { } document)
                result[id] = document;
        return result;
    }

    internal Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(IEnumerable<string> paths)
    {
        var requested = paths.Distinct(StringComparer.Ordinal).ToList();
        var missing = Missing(requested, _loadedDocumentInfos);
        if (missing.Count > 0 && _store != null)
        {
            var loaded = _store.LookupSnapshotDocuments(_snapshotId, missing);
            foreach (var path in missing)
            {
                if (loaded.TryGetValue(path, out var info))
                    _documentInfos[path] = info;
                _loadedDocumentInfos.Add(path);
            }
        }
        return requested.Where(_documentInfos.ContainsKey).ToDictionary(path => path, path => _documentInfos[path], StringComparer.Ordinal);
    }

    internal Dictionary<string, List<DeclarationSourceSpan>> GetSourceSpans(IEnumerable<string> symbolIds, CancellationToken cancellationToken)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        var missing = Missing(ids, _loadedSourceSpans);
        if (missing.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loaded = _store?.GetDeclarationSourceSpans(_snapshotId, missing, _includeGenerated);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var id in missing)
            {
                _sourceSpans[id] = loaded != null && loaded.TryGetValue(id, out var spans) ? spans : [];
                _loadedSourceSpans.Add(id);
            }
        }
        return ids.Where(_sourceSpans.ContainsKey).ToDictionary(id => id, id => _sourceSpans[id], StringComparer.Ordinal);
    }

    internal IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(IEnumerable<string> symbolIds, CancellationToken cancellationToken)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0 || _store == null)
            return new HashSet<string>(StringComparer.Ordinal);
        cancellationToken.ThrowIfCancellationRequested();
        var result = _store.GetGeneratedOnlySourceSymbolIds(_snapshotId, ids);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static List<string> Missing(IEnumerable<string> ids, HashSet<string> loaded)
    {
        var missing = new List<string>();
        foreach (var id in ids)
            if (!loaded.Contains(id) && !missing.Contains(id, StringComparer.Ordinal))
                missing.Add(id);
        return missing;
    }
}
