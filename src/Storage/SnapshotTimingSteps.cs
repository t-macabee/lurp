namespace Lurp.Storage;

public static class SnapshotTimingSteps
{
    public const string SemanticDiff = "semantic_diff";
    public const string FtsBuild = "fts_build";
    public const string PlannerStatistics = "planner_statistics";
    public const string PruneSnapshots = "prune_snapshots";
    public const string WorkspaceInfo = "workspace_info";
    public const string RestoreGate = "restore_gate";
    public const string IncrementalPrecheck = "incremental_precheck";
    public const string ConfigurationCheck = "configuration_check";

    /// <summary>
    ///     Incremental only: prune of unlinked symbols from the extraction-scope documents,
    ///     and the symbol and path sets that the FTS rebuild and the semantic diff share.
    /// </summary>
    public const string ChangeScope = "change_scope";

    public const string OrphanEdgeCleanup = "orphan_edge_cleanup";

    /// <summary>
    ///     Zero-duration marker rows recording which path ReverseEdgeClosure.FindAffectedDocPaths
    ///     took for a given incremental run: narrowed document scope, or the
    ///     project-scope fallback when the reverse-edge closure outgrew its ratio
    ///     cutoff. Presence/absence of the fallback row across runs makes the
    ///     fallback rate visible in snapshot_timings instead of inferred.
    /// </summary>
    public const string ClosureNarrowed = "closure_narrowed_document_scope";

    public const string ClosureFallback = "closure_fallback_project_scope";

    /// <summary>
    ///     Zero-duration marker row recorded when an incremental run widens its
    ///     extraction scope to the affected projects and their dependents because
    ///     at least one document was added, deleted, or edited outside member bodies (D43).
    /// </summary>
    public const string ClosureWidened = "closure_widened_declaration_change";
}
