namespace Lurp.Storage;

public sealed record ScopedEvidenceSymbol(string SymbolId, bool IsRoot, bool IsAnchorNeighbor);

public sealed record ScopedEvidenceEdge(
    string SourceSymbolId,
    string TargetSymbolId,
    string Kind,
    string Provenance,
    string? ReceiverTypeConstraintsJson,
    bool IsCrossGenerated,
    bool SourceIsRoot,
    bool TargetIsRoot,
    bool HasVisibleDispatchTarget);

public sealed record ScopedEvidence(
    IReadOnlyList<ScopedEvidenceSymbol> Scope,
    IReadOnlyList<ScopedEvidenceEdge> Edges);
