using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

public sealed class DocumentChangeDetector(IOutputSink output)
{
    public enum DocumentChangeKind
    {
        Unchanged,
        Changed,
        New,
        Deleted
    }

    private readonly IOutputSink _output = output ?? ConsoleOutputSink.Instance;

    public (List<DocumentChangeInfo> ChangedDocs, HashSet<string> ChangedPaths) DetectAndLogChanges(
        WorkspaceInfo workspaceInfo, SnapshotManifest previousRichManifest)
    {
        var changes = DetectChanges(workspaceInfo, previousRichManifest);
        return (LogChanges(changes), ChangedPaths(changes));
    }

    internal List<DocumentChangeInfo> LogChanges(List<DocumentChangeInfo> changes)
    {
        _output.Write("Hashing documents and detecting changes... ");
        var changedDocs = changes.Where(c => c.ChangeKind != DocumentChangeKind.Unchanged).ToList();
        _output.WriteLine($"done ({changedDocs.Count} changed, {changes.Count - changedDocs.Count} unchanged).");

        if (changedDocs.Count == 0)
            _output.WriteLine("No changes detected. Skipping incremental index.");
        else
            foreach (var change in changedDocs)
                _output.WriteLine($"  {change.ChangeKind}: {change.RelativePath}");

        return changedDocs;
    }

    internal static HashSet<string> ChangedPaths(IEnumerable<DocumentChangeInfo> changes) =>
        changes.Where(c => c.ChangeKind != DocumentChangeKind.Unchanged)
            .Select(c => c.RelativePath)
            .ToHashSet(PathNormalizer.PathComparer);

    internal static HashSet<string> IdentifyAffectedProjects(
        Solution solution,
        HashSet<string> changedPaths,
        IReadOnlyDictionary<string, IReadOnlyList<string>> projectDocuments,
        IReadOnlyDictionary<string, IReadOnlyList<string>> previousProjectDocuments,
        bool includeDependents = true)
    {
        var affectedIds = solution.Projects
            .Where(project => OwnsChangedDocument(project.Name, projectDocuments)
                || OwnsChangedDocument(project.Name, previousProjectDocuments))
            .Select(project => project.Id)
            .ToHashSet();

        bool OwnsChangedDocument(string project, IReadOnlyDictionary<string, IReadOnlyList<string>> membership) =>
            membership.TryGetValue(project, out var paths) && paths.Any(changedPaths.Contains);

        if (includeDependents)
        {
            var dependencyGraph = solution.GetProjectDependencyGraph();
            var queue = new Queue<ProjectId>(affectedIds);
            while (queue.Count > 0)
            {
                var referencedProject = queue.Dequeue();
                foreach (var dependent in dependencyGraph.GetProjectsThatDirectlyDependOnThisProject(referencedProject))
                    if (affectedIds.Add(dependent))
                        queue.Enqueue(dependent);
            }
        }

        return affectedIds
            .Select(solution.GetProject)
            .Where(static project => project != null)
            .Select(static project => project!.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    public static List<DocumentChangeInfo> DetectChanges(WorkspaceInfo workspaceInfo, SnapshotManifest previousManifest) =>
        DetectChanges(workspaceInfo.Documents.Where(pair => !workspaceInfo.GeneratorOriginDocuments.Contains(pair.Key)),
            previousManifest.DocumentVersions.Where(pair => !previousManifest.GeneratorOriginDocuments.Contains(pair.Key))
                .ToDictionary());

    internal static List<DocumentChangeInfo> DetectChanges(
        IEnumerable<KeyValuePair<DocumentId, DocumentVersionId>> currentDocs,
        IReadOnlyDictionary<DocumentId, DocumentVersionId> previousDocs)
    {
        var results = new List<DocumentChangeInfo>();
        var processed = new HashSet<DocumentId>();

        foreach (var (docId, currentHash) in currentDocs)
        {
            processed.Add(docId);

            if (!previousDocs.TryGetValue(docId, out var previousHash))
                results.Add(new DocumentChangeInfo(docId.ToString(), DocumentChangeKind.New));
            else if (currentHash != previousHash)
                results.Add(new DocumentChangeInfo(docId.ToString(), DocumentChangeKind.Changed));
            else
                results.Add(new DocumentChangeInfo(docId.ToString(), DocumentChangeKind.Unchanged));
        }

        foreach (var (docId, _) in previousDocs)
            if (!processed.Contains(docId))
                results.Add(new DocumentChangeInfo(docId.ToString(), DocumentChangeKind.Deleted));

        return results;
    }

    public sealed record DocumentChangeInfo(string RelativePath, DocumentChangeKind ChangeKind);
}