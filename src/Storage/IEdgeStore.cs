namespace Lurp.Storage;

public interface IEdgeStore
{
    List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default);
    List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default);
    Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
        string snapshotId,
        IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges);
    Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
        string snapshotId,
        IEnumerable<EdgeRecord> edges,
        bool includeGenerated);
    List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null);
    List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds);
    IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default);
    OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default);
    long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default);
    long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default);
    ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds, bool includeGenerated, CancellationToken cancellationToken = default);
}
