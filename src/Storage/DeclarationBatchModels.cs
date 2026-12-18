namespace Lurp.Storage;

public sealed record DeclarationPart(
    string SymbolId,
    string DocumentVersionId,
    string DocumentPath,
    bool IsGenerated,
    int? FullStart,
    int? FullEnd,
    int? ViewStart = null,
    int? ViewEnd = null,
    int? DocumentBytes = null,
    byte[]? Content = null,
    int[]? LineStarts = null);

public sealed record DeclarationDocument(
    string DocumentVersionId,
    byte[]? Content,
    int[]? LineStarts);

public sealed record SnapshotDocumentInfo(
    string DocumentPath,
    string DocumentVersionId,
    int? DocumentBytes);
