namespace Lurp.Workspace;

internal sealed record ContextTierCandidate(
    string SymbolId,
    string EdgeKind,
    string Provenance,
    string? InclusionReason = null,
    string? Relationship = null,
    bool? Direct = null,
    bool ExternalContract = false);
