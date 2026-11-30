using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using DocumentId = Lurp.Workspace.DocumentId;

namespace Lurp.Shared;

public sealed class EdgeLocationResolver
{
    private readonly IReadOnlyDictionary<SyntaxTree, DocumentId> _documentIds;
    private readonly IReadOnlySet<DocumentId> _generatedDocuments;

    public EdgeLocationResolver(
        IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        IReadOnlySet<DocumentId> generatedDocuments)
    {
        _documentIds = documentIds ?? throw new ArgumentNullException(nameof(documentIds));
        _generatedDocuments = generatedDocuments ?? throw new ArgumentNullException(nameof(generatedDocuments));
    }

    internal DocumentId? ResolveDocumentId(SyntaxTree? tree) =>
        tree != null && _documentIds.TryGetValue(tree, out var id) ? id : null;

    public (string? path, int? sl, int? sc, int? el, int? ec) Resolve(Location location)
    {
        if (location == null || !location.IsInSource)
            return (null, null, null, null, null);

        var lineSpan = location.GetLineSpan();
        var path = ResolveDocumentId(location.SourceTree)?.RelativePath;
        return (path, lineSpan.StartLinePosition.Line, lineSpan.StartLinePosition.Character, lineSpan.EndLinePosition.Line, lineSpan.EndLinePosition.Character);
    }

    public (string? path, int? sl, int? sc, int? el, int? ec) Resolve(ISymbol symbol)
    {
        var syntaxRef = PrimaryDeclaration(symbol);
        if (syntaxRef == null)
            return (null, null, null, null, null);

        return Resolve(DeclarationNode(symbol, syntaxRef.GetSyntax()).GetLocation());
    }

    /// <summary>
    ///     Roslyn reports the type declaration as a primary constructor's declaring syntax,
    ///     so its span would be the whole type: any member edit would move every edge located
    ///     at the constructor, and a line anywhere in the type would resolve to it. The
    ///     parameter list is the primary constructor's own declaration; every other symbol
    ///     keeps the syntax node Roslyn reports.
    /// </summary>
    internal static SyntaxNode DeclarationNode(ISymbol symbol, SyntaxNode declaringSyntax)
    {
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } &&
            declaringSyntax is TypeDeclarationSyntax { ParameterList: { } parameterList })
            return parameterList;

        return declaringSyntax;
    }

    /// <summary>Select a stored declaration in stable order. Prefer hand-written documents.</summary>
    public SyntaxReference? PrimaryDeclaration(ISymbol symbol)
    {
        return symbol.DeclaringSyntaxReferences
            .Select(reference => (Reference: reference, Id: ResolveDocumentId(reference.SyntaxTree)))
            .Where(static item => item.Id.HasValue)
            .OrderBy(item => _generatedDocuments.Contains(item.Id!.Value))
            .ThenBy(static item => item.Id!.Value.RelativePath, StringComparer.Ordinal)
            .ThenBy(static item => item.Reference.Span.Start)
            .Select(static item => item.Reference)
            .FirstOrDefault();
    }

    public bool IsGenerated(string? path) =>
        path != null && _generatedDocuments.Contains(new DocumentId(path));
}
