using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using DocumentId = Lurp.Workspace.DocumentId;
using ExtractionUtils = Lurp.Workspace.ExtractionUtils;

namespace Lurp.Shared;

public sealed class EdgeLocationResolver
{
    internal IReadOnlyDictionary<SyntaxTree, DocumentId> DocumentIds { get; }
    private readonly IReadOnlySet<DocumentId> _generatedDocuments;
    internal Func<SyntaxTree, DocumentId?>? WorkspaceDocumentLookup { get; }

    public EdgeLocationResolver(
        IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        IReadOnlySet<DocumentId> generatedDocuments)
        : this(documentIds, generatedDocuments, null)
    {
    }

    internal EdgeLocationResolver(
        IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        IReadOnlySet<DocumentId> generatedDocuments,
        Func<SyntaxTree, DocumentId?>? workspaceDocumentLookup)
    {
        DocumentIds = documentIds ?? throw new ArgumentNullException(nameof(documentIds));
        _generatedDocuments = generatedDocuments ?? throw new ArgumentNullException(nameof(generatedDocuments));
        WorkspaceDocumentLookup = workspaceDocumentLookup;
    }

    // Site lookup stays inside the current compilation. The workspace fallback exists only for
    // building the IDs of file-scoped symbols (SymbolIdFactory.Make); using it here would let a
    // foreign project's tree count as in scope and site an edge outside this project.
    internal DocumentId? ResolveDocumentId(SyntaxTree? tree) =>
        tree == null ? null : DocumentIds.TryGetValue(tree, out var id) ? id : null;

    public (string? path, int? sl, int? sc, int? el, int? ec) Resolve(Location location)
    {
        if (location == null || !location.IsInSource)
            return (null, null, null, null, null);

        var lineSpan = location.GetLineSpan();
        var path = ResolveDocumentId(location.SourceTree)?.RelativePath;
        return (path, lineSpan.StartLinePosition.Line, lineSpan.StartLinePosition.Character, lineSpan.EndLinePosition.Line, lineSpan.EndLinePosition.Character);
    }

    public (string? path, int? sl, int? sc, int? el, int? ec) Resolve(ISymbol symbol) =>
        ResolveDeclaration(symbol, PrimaryDeclaration(symbol));

    /// <summary>The location of this one part of a partial symbol, not of its other part.</summary>
    internal (string? path, int? sl, int? sc, int? el, int? ec) ResolvePart(ISymbol part) =>
        ResolveDeclaration(part, PrimaryDeclaration(part.DeclaringSyntaxReferences));

    private (string? path, int? sl, int? sc, int? el, int? ec) ResolveDeclaration(ISymbol symbol, SyntaxReference? syntaxRef)
    {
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

    /// <summary>
    ///     Select a stored declaration of any part of <paramref name="symbol" /> in stable order, so
    ///     each part of a partial member gives the same declaration. Prefer hand-written documents.
    /// </summary>
    public SyntaxReference? PrimaryDeclaration(ISymbol symbol) =>
        PrimaryDeclaration(ExtractionUtils.DeclaringReferencesOf(symbol));

    /// <summary>The first of <paramref name="references" /> in a stored document, in the order above.</summary>
    internal SyntaxReference? PrimaryDeclaration(IEnumerable<SyntaxReference> references)
    {
        return references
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

    internal EdgeLocationResolver WithDocumentIds(IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds) =>
        new(documentIds, _generatedDocuments, WorkspaceDocumentLookup);
}
