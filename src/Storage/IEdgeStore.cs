namespace Lurp.Storage;

public interface IEdgeStore
{
    List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default);
    List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default);
    Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
        string snapshotId,
        IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges);
    Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetNonGeneratedEdgesAtSites(
        string snapshotId,
        IEnumerable<EdgeRecord> edges);
    List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null);
    List<EdgeRecord> GetIncomingEdges(string snapshotId, string symbolId);
    List<EdgeRecord> GetOutgoingEdges(string snapshotId, string symbolId);
}
