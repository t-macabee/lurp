namespace Lurp.Workspace;

internal static class EdgeSiteSelection
{
    internal readonly record struct Relationship(
        string SourceSymbolId,
        string TargetSymbolId,
        string Kind,
        string Provenance,
        string? SourceDocumentPath);

    internal static Dictionary<(string Source, string Target, string Kind), IReadOnlyList<EdgeSite>> Read(
        IEdgeStore store, string snapshotId, bool includeGenerated, IEnumerable<Relationship> relationships)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshotId);

        var located = relationships.Where(static relationship => relationship.SourceDocumentPath != null).ToList();
        var result = new Dictionary<(string Source, string Target, string Kind), IReadOnlyList<EdgeSite>>();
        if (located.Count == 0)
            return result;

        if (includeGenerated)
        {
            var triples = new HashSet<(string Source, string Target, string Kind)>();
            foreach (var relationship in located)
                triples.Add((relationship.SourceSymbolId, relationship.TargetSymbolId, relationship.Kind));

            foreach (var (triple, sites) in store.GetEdgeSites(snapshotId, triples))
                if (sites.Count > 0)
                    result[triple] = sites;
            return result;
        }

        var records = located.Select(relationship => new EdgeRecord
        {
            SourceSymbolId = relationship.SourceSymbolId,
            TargetSymbolId = relationship.TargetSymbolId,
            Kind = relationship.Kind,
            Provenance = relationship.Provenance,
            SnapshotId = snapshotId,
            ExtractorVersion = string.Empty,
            SourceDocumentPath = relationship.SourceDocumentPath
        }).ToList();

        var byTriple = store.GetEdgesAtSites(snapshotId, records, includeGenerated: false);
        foreach (var relationship in located)
        {
            var key = (relationship.SourceSymbolId, relationship.TargetSymbolId, relationship.Kind);
            if (result.ContainsKey(key))
                continue;
            if (!byTriple.TryGetValue(key, out var siteRecords) || siteRecords.Count == 0)
                continue;
            result[key] = EdgeMerge.CollapseBatch(siteRecords)[0].Sites;
        }

        return result;
    }
}
