using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurp.Workspace;

internal static class SnapshotManifestJson
{
    private const string BindingRowsPart = "completeness.binding_incompleteness";
    private const string FittedDocumentVersionsNote = "document_versions summarized to document_count to fit the response size cap; see omitted_note.";
    private const string FittedReferencesNote = "metadata_reference_identities summarized to metadata_reference_counts to fit the response size cap; see omitted_note.";

    private static readonly string[] _summarizableParts =
    [
        "document_versions",
        "project_documents",
        "metadata_reference_identities",
        BindingRowsPart
    ];

    private static readonly string[] _removableParts =
    [
        "project_graph",
        "compilation_options_fingerprints",
        "assembly_names",
        "internals_visible_to",
        "metadata_reference_counts",
        "completeness.active_tfms",
        "completeness.binding_incompleteness_summary"
    ];

    internal static SnapshotManifest WithBindingCompleteness(IBindingIncompletenessStore store, SnapshotRow snapshot, bool includeDetail, IReadOnlySet<string>? projects = null)
    {
        var manifest = SnapshotManifest.FromStorageManifest(snapshot, projects);
        var records = store.GetBindingIncompleteness(snapshot.SnapshotId);
        if (projects != null)
            records = [.. records.Where(record => projects.Contains(record.ProjectName))];
        manifest.Completeness = manifest.Completeness?.WithBindingIncompleteness(records, includeDetail);
        return manifest;
    }

    /// <summary>
    ///     Renders the manifest for JSON output. Unless the caller asks for documents with
    ///     <paramref name="includeDocuments" />, the two per-document maps are summarized:
    ///     <c>document_count</c> replaces <c>document_versions</c>, and
    ///     <c>project_document_counts</c> (project name to document count) replaces
    ///     <c>project_documents</c>. The two maps are the largest parts of the status output
    ///     (one entry per document) and are rarely what the caller wanted. They are
    ///     summarized, not dropped, so the output never looks like a snapshot with no
    ///     documents. Serializing through a node keeps every other manifest field bound to the
    ///     model rather than to a hand-copied field list. The caller passes the hint text, and
    ///     both surfaces call it (B17).
    /// </summary>
    internal static JsonNode? Render(SnapshotManifest manifest, bool includeDocuments, bool includeReferences, string documentsHint, string referencesHint)
    {
        var node = JsonSerializer.SerializeToNode(manifest, LurpJsonOptions.CompactIgnoreNull);
        if (node is not JsonObject obj)
            return node;

        if (!includeDocuments)
        {
            SummarizeDocumentVersions(obj, $"Per-document versions (document_versions) and per-project document paths (project_documents) omitted; pass {documentsHint} to include them.");
            SummarizeProjectDocuments(obj);
        }

        if (!includeReferences)
            SummarizeReferences(obj, $"Full identities omitted; pass {referencesHint} to include them.");

        return node;
    }

    private static void SummarizeDocumentVersions(JsonObject manifest, string note)
    {
        var documentCount = (manifest["document_versions"] as JsonObject)?.Count ?? 0;
        manifest.Remove("document_versions");
        manifest["document_count"] = documentCount;
        manifest["documents_note"] = note;
    }

    /// <summary>
    ///     Replaces <c>project_documents</c> with <c>project_document_counts</c>, in the
    ///     same project order. Touches no other property, so the fitter can summarize each
    ///     document map on its own.
    /// </summary>
    private static void SummarizeProjectDocuments(JsonObject manifest)
    {
        if (manifest["project_documents"] is not JsonObject projectDocuments)
            return;

        var counts = new JsonObject();
        foreach (var kvp in projectDocuments)
            counts[kvp.Key] = (kvp.Value as JsonArray)?.Count ?? 0;

        manifest.Remove("project_documents");
        manifest["project_document_counts"] = counts;
    }

    private static void SummarizeReferences(JsonObject manifest, string note)
    {
        if (manifest["metadata_reference_identities"] is not JsonObject refsObj)
            return;

        var counts = new JsonObject();
        int total = 0;
        foreach (var kvp in refsObj)
        {
            var count = (kvp.Value as JsonArray)?.Count ?? 0;
            counts[kvp.Key] = count;
            total += count;
        }

        manifest.Remove("metadata_reference_identities");
        manifest["metadata_reference_counts"] = counts;
        manifest["metadata_reference_total"] = total;
        manifest["metadata_reference_note"] = note;
    }

    /// <summary>
    ///     Shrinks a rendered manifest until <paramref name="fits" /> returns true: the largest
    ///     part still in full form is summarized or removed, then recorded in
    ///     <c>omitted_fields</c>, and this repeats until the manifest fits or no part is left,
    ///     with <paramref name="note" /> written to <c>omitted_note</c> on the first entry (B21).
    ///     The caller invokes this only when the response is already over its size cap, so
    ///     <paramref name="fits" /> is first evaluated after the first part changed and the
    ///     caller's own serialization is not repeated for a manifest that already fits. No
    ///     property outside the summarizable and removable parts is touched.
    /// </summary>
    internal static IReadOnlyList<TruncationEntry> FitToSize(JsonObject manifest, Func<bool> fits, string note)
    {
        var entries = new List<TruncationEntry>();
        while (true)
        {
            var candidate = FindLargestPart(manifest);
            if (candidate is null)
                break;

            var (path, summarizable) = candidate.Value;
            if (summarizable)
            {
                SummarizePart(manifest, path);
                entries.Add(new TruncationEntry(path, "summarized"));
            }
            else
            {
                RemoveProperty(manifest, path);
                entries.Add(new TruncationEntry(path, "budget_exhausted"));
            }

            manifest["omitted_fields"] = JsonSerializer.SerializeToNode(entries, LurpJsonOptions.CompactIgnoreNull);
            if (entries.Count == 1)
                manifest["omitted_note"] = note;

            if (fits())
                break;
        }

        return entries;
    }

    private static void SummarizePart(JsonObject manifest, string path)
    {
        if (path == BindingRowsPart)
        {
            ((JsonObject)manifest["completeness"]!)["binding_incompleteness"] = new JsonArray();
            return;
        }

        switch (path)
        {
            case "document_versions":
                SummarizeDocumentVersions(manifest, FittedDocumentVersionsNote);
                break;
            case "project_documents":
                SummarizeProjectDocuments(manifest);
                break;
            default:
                SummarizeReferences(manifest, FittedReferencesNote);
                break;
        }
    }

    private static (string Path, bool Summarizable)? FindLargestPart(JsonObject manifest)
    {
        (string Path, bool Summarizable)? best = null;
        var bestLength = -1;

        void Consider(string path, bool summarizable)
        {
            var node = ResolveProperty(manifest, path);
            if (node is null)
                return;
            if (path == BindingRowsPart && node is not JsonArray { Count: > 0 })
                return;

            var length = node.ToJsonString().Length;
            if (best is null
                || length > bestLength
                || (length == bestLength && string.CompareOrdinal(path, best.Value.Path) < 0))
            {
                best = (path, summarizable);
                bestLength = length;
            }
        }

        foreach (var path in _summarizableParts)
            Consider(path, true);
        foreach (var path in _removableParts)
            Consider(path, false);

        return best;
    }

    private static JsonNode? ResolveProperty(JsonObject manifest, string path)
    {
        var dot = path.IndexOf('.');
        return dot < 0
            ? manifest[path]
            : (manifest[path[..dot]] as JsonObject)?[path[(dot + 1)..]];
    }

    private static void RemoveProperty(JsonObject manifest, string path)
    {
        var dot = path.IndexOf('.');
        if (dot < 0)
            manifest.Remove(path);
        else
            (manifest[path[..dot]] as JsonObject)?.Remove(path[(dot + 1)..]);
    }
}
