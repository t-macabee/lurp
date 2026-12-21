using Microsoft.CodeAnalysis;
using DocumentId = Lurp.Workspace.DocumentId;

namespace Lurp.Shared;

internal static class SymbolIdFactory
{
    // Always prefer the symbol's OWN assembly; fall back to the ambient
    // compilation identity only when ContainingAssembly is null (e.g. some
    // constructed/error symbols).
    internal static string? Make(
        ISymbol symbol, string ambientAssemblyIdentity, IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        Func<SyntaxTree, DocumentId?>? workspaceDocumentLookup = null)
    {
        symbol = NormalizeForId(symbol);
        var docCommentId = GetDocCommentId(symbol, documentIds, workspaceDocumentLookup);
        if (docCommentId == null)
            return null;
        var identity = symbol.ContainingAssembly?.Identity.GetDisplayName() ?? ambientAssemblyIdentity;
        return SymbolId.Compose(docCommentId, identity);
    }

    internal static string? MakeDocCommentId(
        ISymbol symbol, IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        Func<SyntaxTree, DocumentId?>? workspaceDocumentLookup = null) =>
        GetDocCommentId(NormalizeForId(symbol), documentIds, workspaceDocumentLookup);

    private static ISymbol NormalizeForId(ISymbol symbol)
    {
        // Normalize constructed symbols (closed generics like ReferenceCrudController<X,Y,Z>,
        // instantiated generic methods) to their original definition. Only definitions are
        // snapshot members, so an edge endpoint carrying an instantiated ID can never match
        // a declared symbol and is silently dropped by the orphan filter — the relationship
        // (e.g. Inherits to an internal generic base) was lost from the snapshot entirely.
        // Instantiation detail, where a consumer needs it, travels in TypeArgumentsJson.
        // Extension methods bind at call sites in reduced form (receiver parameter
        // removed), whose doc-comment ID omits the first parameter and so never matches
        // the declared method either — un-reduce before taking the original definition.
        if (symbol is IMethodSymbol { ReducedFrom: not null } reducedMethod)
            symbol = reducedMethod.ReducedFrom;
        symbol = symbol.OriginalDefinition;
        return NormalizeExtensionBlockMember(symbol);
    }

    internal static string? GetDocCommentId(
        ISymbol symbol, IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds, Func<SyntaxTree, DocumentId?>? workspaceDocumentLookup = null)
    {
        var docCommentId = symbol.GetDocumentationCommentId();
        if (string.IsNullOrEmpty(docCommentId))
            return null;

        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        while (type?.ContainingType is { } containingType)
            type = containingType;

        if (type is not { IsFileLocal: true })
            return docCommentId;

        // Implicit members can have no syntax. Use the file-local type's declaration.
        var declaration = type.DeclaringSyntaxReferences.FirstOrDefault();
        if (declaration == null)
            return null;

        if (!documentIds.TryGetValue(declaration.SyntaxTree, out var documentId))
        {
            if (workspaceDocumentLookup?.Invoke(declaration.SyntaxTree) is not { } workspaceId)
                return null;
            documentId = workspaceId;
        }

        if (documentId.RelativePath.Contains('|'))
            throw new InvalidFileLocalDocumentException(documentId);

        return $"{docCommentId};file={documentId}";
    }

    /// <summary>
    ///     A C# 14 extension-block member binds, at the call site, to the
    ///     compiler-generated nested extension type, whose symbol is not the
    ///     declared member. A block method — this includes a property accessor —
    ///     maps back to its implementation on the outer static class through
    ///     Roslyn's <see cref="IMethodSymbol.AssociatedExtensionImplementation" />,
    ///     so every edge endpoint names the stable implementation symbol. Every
    ///     other member keeps its own symbol; a block property stays the declared
    ///     block property by design.
    /// </summary>
    private static ISymbol NormalizeExtensionBlockMember(ISymbol member)
    {
        if (member.ContainingType is not { IsExtension: true })
            return member;

        if (member is IMethodSymbol method)
            return method.AssociatedExtensionImplementation?.OriginalDefinition ?? method;

        return member;
    }
}

internal sealed class InvalidFileLocalDocumentException(DocumentId documentId)
    : InvalidOperationException($"File-local symbol document '{documentId}' contains the assembly separator '|'.");
