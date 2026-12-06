using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Workspace;

/// <summary>
///     Collects symbol IDs declared only in excluded compile items (<c>bin/</c>, or
///     <c>obj/</c> outside the intermediate directory; D4, D167.5) so <see cref="Lurp.Storage.OrphanEdgeClassifier" /> buckets
///     orphan edges touching them under <c>excluded_document</c> instead of
///     <c>other</c>. Each index run (full or incremental) collects them for every
///     project with excluded documents.
/// </summary>
internal static class ExcludedDocumentSymbols
{
    /// <summary>Unions one project's excluded symbols into its name bucket; projects can share a name.</summary>
    public static async Task CollectIntoAsync(
        Dictionary<string, HashSet<string>> excludedByProject, Project project, Compilation compilation,
        WorkspaceInfo workspaceInfo, CancellationToken cancellationToken)
    {
        var collected = await CollectForProjectAsync(project, compilation, workspaceInfo, cancellationToken);
        if (excludedByProject.TryGetValue(project.Name, out var bucket))
            bucket.UnionWith(collected);
        else
            excludedByProject[project.Name] = collected;
    }

    public static async Task<HashSet<string>> CollectForProjectAsync(
        Project project, Compilation compilation, WorkspaceInfo workspaceInfo, CancellationToken cancellationToken)
    {
        var excludedIds = new HashSet<string>(StringComparer.Ordinal);
        var excludedPaths = workspaceInfo.GetExcludedDocuments(project, project.Name);
        var normalizedRoot = PathNormalizer.NormalizeRoot(workspaceInfo.Id.GitRoot);
        var assemblyIdentity = compilation.Assembly.Identity.GetDisplayName();
        var excludedSet = new HashSet<string>(excludedPaths, PathNormalizer.PathComparer);
        var documentIds = workspaceInfo.GetDocumentIds(compilation, project.Id);
        var visitedTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var tree in compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (documentIds.ContainsKey(tree) || string.IsNullOrEmpty(tree.FilePath))
                continue;

            var relPath = PathNormalizer.ToGitRelativeFromNormalizedRoot(tree.FilePath, normalizedRoot);
            if (!excludedSet.Contains(relPath))
                continue;

            var semanticModel = compilation.GetSemanticModel(tree);
            var root = await tree.GetRootAsync(cancellationToken);
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                        if (semanticModel.GetDeclaredSymbol(node, cancellationToken) is INamedTypeSymbol typeSymbol)
                            CollectTypeAndMembers(typeSymbol, assemblyIdentity, documentIds, visitedTypes, excludedIds);
                        break;
                    case BaseFieldDeclarationSyntax fieldDecl:
                        foreach (var variable in fieldDecl.Declaration.Variables)
                        {
                            var fieldSymbol = semanticModel.GetDeclaredSymbol(variable, cancellationToken);
                            TryAddSymbol(fieldSymbol, assemblyIdentity, documentIds, excludedIds);
                        }
                        break;
                    case AccessorDeclarationSyntax accessorDecl:
                        TryAddSymbol(semanticModel.GetDeclaredSymbol(accessorDecl, cancellationToken), assemblyIdentity, documentIds, excludedIds);
                        break;
                    case MemberDeclarationSyntax memberDecl when memberDecl is not BaseNamespaceDeclarationSyntax:
                        var memberSymbol = semanticModel.GetDeclaredSymbol(memberDecl, cancellationToken);
                        TryAddSymbol(memberSymbol, assemblyIdentity, documentIds, excludedIds);
                        break;
                }
            }
        }
        return excludedIds;
    }

    private static void CollectTypeAndMembers(
        INamedTypeSymbol typeSymbol,
        string assemblyIdentity,
        IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        HashSet<INamedTypeSymbol> visitedTypes,
        HashSet<string> excludedIds)
    {
        var originalType = typeSymbol.OriginalDefinition;
        if (!visitedTypes.Add(originalType))
            return;

        TryAddSymbol(originalType, assemblyIdentity, documentIds, excludedIds);

        foreach (var member in originalType.GetMembers())
        {
            if (member is INamedTypeSymbol nestedType)
                CollectTypeAndMembers(nestedType, assemblyIdentity, documentIds, visitedTypes, excludedIds);
            else
                TryAddSymbol(member, assemblyIdentity, documentIds, excludedIds);
        }
    }

    private static void TryAddSymbol(
        ISymbol? symbol,
        string assemblyIdentity,
        IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds,
        HashSet<string> excludedIds)
    {
        if (symbol == null)
            return;

        if (HasSnapshotDeclaration(symbol, documentIds))
            return;

        var id = SymbolIdFactory.Make(symbol, assemblyIdentity, documentIds);
        if (id != null)
            excludedIds.Add(id);
    }

    private static bool HasSnapshotDeclaration(ISymbol symbol, IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds)
    {
        var original = symbol.OriginalDefinition;
        var refs = ExtractionUtils.DeclaringReferencesOf(original).ToList();
        if (refs.Count == 0 && original.ContainingType != null)
            refs = [.. original.ContainingType.OriginalDefinition.DeclaringSyntaxReferences];

        return refs.Any(reference => documentIds.ContainsKey(reference.SyntaxTree));
    }
}
