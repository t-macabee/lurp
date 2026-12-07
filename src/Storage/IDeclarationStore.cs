namespace Lurp.Storage;

public interface IDeclarationStore
{
    void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations);
    IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId);
    List<(string SymbolId, string AccessorKind)> GetAccessorsForSymbol(string snapshotId, string associatedSymbolId);
    string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false);

    /// <summary>
    ///     The listed symbols whose declaration source is generated only: <see cref="GetSymbolSource" />
    ///     with <c>includeGenerated</c> returns source and without it returns <see langword="null" />.
    ///     Reads no document content.
    /// </summary>
    IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds);
    string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated);
    string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated);
    List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false);
    Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId);
    Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds);
    Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId);

    void CopySnapshotDeclarations(string fromSnapshotId, string toSnapshotId);
    void DeleteSnapshotDeclarationsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds);
    List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds);
    NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false);
}