using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

internal sealed class SymbolExtractionContext(
    ProjectExtractionInputs inputs,
    WorkspaceInfo workspaceInfo,
    string targetFramework)
    : ExtractionContextBase(inputs)
{
    internal IReadOnlyDictionary<DocumentId, (byte[] Content, string Encoding, string LineStarts)> DocumentContents => workspaceInfo.DocumentContents;
    internal IReadOnlyDictionary<DocumentId, DocumentVersionId> DocumentVersions => workspaceInfo.Documents;
    internal IReadOnlySet<DocumentId> GeneratedDocuments => workspaceInfo.GeneratedDocuments;
    internal string TargetFramework { get; } = targetFramework;

    internal string? GetGeneratorIdentity(SyntaxTree tree) =>
        workspaceInfo.GeneratedTrees.TryGetValue(tree, out var document) ? document.Generator : null;
}
