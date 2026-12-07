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
    /// <param name="seedConventionScans">
    ///     True to seed the frontier with <see cref="BindingIncompletenessReason.ConventionScan" />
    ///     rows. A scan's match set changes only when a type is added to the scanned assembly,
    ///     and only a declaration-level change adds a type. The caller passes true only when the
    ///     run has a declaration-level trigger. The other frontier reasons always seed.
    /// </param>
    internal DocumentClosureResult FindAffectedDocPaths(string previousSnapshotId, HashSet<string> changedPaths,
        IReadOnlyDictionary<string, IReadOnlyList<string>> projectDocuments,
        IReadOnlyDictionary<string, IReadOnlyList<string>> previousProjectDocuments,
        bool seedConventionScans,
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
            if (!seedConventionScans && record.Reason == BindingIncompletenessReason.ConventionScan)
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
            foreach (var path in ResolveWaveSourcePaths(previousSnapshotId, symbolIds))
            {
                if (!visitedPaths.Add(path))
                    continue;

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

    /// <summary>
    ///     The source document paths of every incoming edge of one wave's symbols, in at most
    ///     three queries. Each edge resolves to its stored source document path; else to the
    ///     non-generated declaration paths of its source symbol; else to those of the source's
    ///     containing type. The wave result is a set, so the batch order does not matter.
    /// </summary>
    private IEnumerable<string> ResolveWaveSourcePaths(string previousSnapshotId, IReadOnlyCollection<string> symbolIds)
    {
        var unlocatedSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (sourceSymbolId, sourceDocumentPath) in store.GetIncomingEdgeSources(previousSnapshotId, symbolIds))
        {
            if (sourceDocumentPath != null)
                yield return sourceDocumentPath;
            else if (!string.IsNullOrEmpty(sourceSymbolId))
                unlocatedSources.Add(sourceSymbolId);
        }

        if (unlocatedSources.Count == 0)
            yield break;

        var sourcePaths = store.GetDeclarationDocumentPaths(previousSnapshotId, unlocatedSources);
        var containingTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sourceSymbolId in unlocatedSources)
        {
            if (sourcePaths.TryGetValue(sourceSymbolId, out var paths))
            {
                foreach (var path in paths)
                    yield return path;
            }
            else if (SymbolId.DeriveContainingTypeSymbolId(sourceSymbolId) is { } containingTypeSymbolId)
            {
                containingTypes.Add(containingTypeSymbolId);
            }
        }

        foreach (var paths in store.GetDeclarationDocumentPaths(previousSnapshotId, containingTypes).Values)
            foreach (var path in paths)
                yield return path;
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
