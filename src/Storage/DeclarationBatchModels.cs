namespace Lurp.Storage;

public sealed record DeclarationPart(
    string SymbolId,
    string DocumentVersionId,
    string DocumentPath,
    bool IsGenerated,
    int? FullStart,
    int? FullEnd);

public sealed record DeclarationDocument(
    string DocumentVersionId,
    byte[]? Content,
    int[]? LineStarts);
