namespace Lurp.Storage;

public interface IDeclarationStore
{
    void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations);
    IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId);
    Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default);
    Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId, IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default);
    string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false);
    Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default);
    Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId, IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default);
    Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths);

    /// <summary>
    ///     The listed symbols whose declaration source is generated only: <see cref="GetSymbolSource" />
    ///     with <c>includeGenerated</c> returns source and without it returns <see langword="null" />.
    ///     Reads no document content.
    /// </summary>
    IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds);

    /// <summary>
    ///     For each listed symbol, the full spans of the declarations that
    ///     <see cref="GetSymbolSource" /> joins into its declaration source with the same
    ///     <paramref name="includeGenerated" />. A symbol without such a declaration has no entry.
    ///     Reads no document content.
    /// </summary>
    Dictionary<string, List<DeclarationSourceSpan>> GetDeclarationSourceSpans(string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated);
    string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated);
    string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated);
    List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false);
    Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default);
    Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default);
    Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default);

    List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds);
    NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false);
}