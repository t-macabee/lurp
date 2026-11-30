namespace Lurp.Workspace;

internal sealed class ReverseEdgeClosure(SqliteIndexStore store)
{
    /// <summary>
    ///     Ratio of a project's document count past which the reverse-edge closure
    ///     stops paying for itself: bookkeeping the narrowed set costs more than the
    ///     extraction it would have saved, so <see cref="FindAffectedDocPaths" />
    ///     abandons the BFS and widens to project scope instead.
    /// </summary>
    private const double DefaultFallbackRatio = 0.6;

    /// <remarks>
    ///     The BFS follows persisted edges, so it can only reach a dependent that
    ///     already had one. A document whose reference did not bind in the previous
    ///     snapshot produced no edge at all, so an edit that makes it bind leaves the
    ///     BFS with no arc to follow (§1.4 scenario 4, and the same shape as scenarios
    ///     3 and 6). Those documents are exactly the ones that recorded binding
    ///     incompleteness, which is persisted separately — seeding the frontier with
    ///     them turns an absence the BFS cannot see into one it can.
    /// </remarks>
    internal DocumentClosureResult FindAffectedDocPaths(string previousSnapshotId, HashSet<string> changedPaths,
        IReadOnlyDictionary<string, IReadOnlyList<string>> projectDocuments,
        IReadOnlyDictionary<string, IReadOnlyList<string>> previousProjectDocuments,
        double fallbackRatio = DefaultFallbackRatio)
    {
        var affectedPaths = new HashSet<string>(PathNormalizer.PathComparer);
        var visitedPaths = new HashSet<string>(changedPaths, PathNormalizer.PathComparer);
        var frontier = new HashSet<string>(changedPaths, PathNormalizer.PathComparer);
        var owners = projectDocuments.Concat(previousProjectDocuments)
            .SelectMany(project => project.Value.Select(path => (Path: path, Project: project.Key)))
            .ToLookup(entry => entry.Path, entry => entry.Project, PathNormalizer.PathComparer);
        var touchedProjects = changedPaths.SelectMany(path => owners[path]).ToHashSet(StringComparer.Ordinal);
        var fellBack = false;

        foreach (var record in store.GetBindingIncompleteness(previousSnapshotId))
        {
            if (record.DocumentPath == null)
                continue;
            if (!BindingIncompletenessReason.IncrementalFrontierReasons.Contains(record.Reason))
                continue;
            if (!visitedPaths.Add(record.DocumentPath))
                continue;

            affectedPaths.Add(record.DocumentPath);
            touchedProjects.UnionWith(owners[record.DocumentPath]);
            frontier.Add(record.DocumentPath);
        }

        while (frontier.Count > 0)
        {
            var oldDocVersionIds = store.GetDocumentVersionIdsForDocuments(previousSnapshotId, frontier);
            var symbolIds = store.GetSymbolIdsByDocumentVersionIds(previousSnapshotId, oldDocVersionIds);
            var next = new HashSet<string>(PathNormalizer.PathComparer);
            foreach (var symbolId in symbolIds)
                foreach (var edge in store.GetIncomingEdges(previousSnapshotId, symbolId))
                    foreach (var path in ResolveSourceDocumentPaths(previousSnapshotId, edge, visitedPaths))
                    {
                        affectedPaths.Add(path);
                        touchedProjects.UnionWith(owners[path]);
                        next.Add(path);
                    }

            frontier = next;

            // A cycle in the call graph drags its whole strongly-connected
            // component into the closure with no natural stopping point. Once the
            // closure has outgrown the projects it has touched so far, document
            // scope costs more in bookkeeping than it would save in extraction —
            // stop the BFS here rather than let a cycle walk the entire solution.
            var documentCount = touchedProjects.Sum(project => projectDocuments.GetValueOrDefault(project)?.Count ?? 0);
            if (documentCount > 0 && affectedPaths.Count > fallbackRatio * documentCount)
            {
                fellBack = true;
                break;
            }
        }

        if (fellBack)
            foreach (var project in touchedProjects)
                if (projectDocuments.TryGetValue(project, out var paths))
                    affectedPaths.UnionWith(paths);

        return new DocumentClosureResult(affectedPaths, fellBack);
    }

    private IEnumerable<string> ResolveSourceDocumentPaths(string previousSnapshotId, EdgeRecord edge, HashSet<string> visitedPaths)
    {
        if (edge.SourceDocumentPath != null)
        {
            if (visitedPaths.Add(edge.SourceDocumentPath))
                yield return edge.SourceDocumentPath;
            yield break;
        }

        if (string.IsNullOrEmpty(edge.SourceSymbolId))
            yield break;

        var locs = store.GetDeclarationLocations(edge.SourceSymbolId, previousSnapshotId);
        if (locs.Count > 0)
        {
            foreach (var loc in locs.Where(loc => visitedPaths.Add(loc.DocumentPath)))
                yield return loc.DocumentPath;
            yield break;
        }

        var containingTypeSymbolId = SymbolId.DeriveContainingTypeSymbolId(edge.SourceSymbolId);
        if (containingTypeSymbolId == null)
            yield break;

        var typeLocs = store.GetDeclarationLocations(containingTypeSymbolId, previousSnapshotId);
        foreach (var loc in typeLocs.Where(loc => visitedPaths.Add(loc.DocumentPath)))
            yield return loc.DocumentPath;
    }

    /// <param name="AffectedPaths">
    ///     The closure result: a narrowed document set when the BFS ran to
    ///     completion, or every document in every project the closure touched when
    ///     it hit <see cref="FellBackToProjectScope" />.
    /// </param>
    /// <param name="FellBackToProjectScope">
    ///     True when the BFS abandoned itself because the closure exceeded
    ///     <see cref="DefaultFallbackRatio" /> of the documents in the projects it
    ///     had touched so far. Callers that narrow extraction scope on
    ///     <see cref="AffectedPaths" /> must skip that narrowing in this case — the
    ///     widened set already is project scope, so extraction and deletion stay in
    ///     lockstep with the pre-narrowing behavior instead of drifting apart.
    /// </param>
    internal readonly record struct DocumentClosureResult(HashSet<string> AffectedPaths, bool FellBackToProjectScope);
}
