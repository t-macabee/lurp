using Lurp.Storage;
using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

/// <summary>
///     The inputs that every extraction stage of one project shares: one semantic-model
///     cache, one <see cref="EdgeLocationResolver" /> and one binding-incompleteness
///     collector for each project (S01-F32).
/// </summary>
internal sealed record ProjectExtractionInputs(
    Compilation Compilation,
    string SnapshotId,
    EdgeLocationResolver LocationResolver,
    IReadOnlySet<DocumentId>? ScopeDocuments,
    BindingIncompletenessCollector? Incompleteness,
    Dictionary<SyntaxTree, SemanticModel> SemanticModelCache,
    IReadOnlySet<AssemblyIdentity>? SolutionAssemblyIdentities = null,
    IReadOnlySet<string>? SolutionAssemblyNames = null);

/// <summary>The members that every workspace extraction context shares.</summary>
internal abstract class ExtractionContextBase
{

    protected ExtractionContextBase(ProjectExtractionInputs inputs)
    {
        Inputs = inputs;
        Compilation = inputs.Compilation;
        SnapshotId = inputs.SnapshotId;
        AssemblyIdentity = inputs.Compilation.Assembly.Identity.GetDisplayName();
        ScopeDocuments = inputs.ScopeDocuments;
        Incompleteness = inputs.Incompleteness;
        LocationResolver = inputs.LocationResolver;
    }

    internal ProjectExtractionInputs Inputs { get; }
    internal Compilation Compilation { get; }
    internal string SnapshotId { get; }
    internal string AssemblyIdentity { get; }
    internal IReadOnlySet<DocumentId>? ScopeDocuments { get; }
    internal BindingIncompletenessCollector? Incompleteness { get; }
    internal EdgeLocationResolver LocationResolver { get; }

    internal bool IsSolutionAssembly(IAssemblySymbol assembly)
    {
        return assembly.Identity.Equals(Compilation.Assembly.Identity) ||
               Inputs.SolutionAssemblyIdentities?.Contains(assembly.Identity) == true;
    }

    internal bool IsOutsideSolution(ISymbol symbol)
    {
        return symbol.ContainingAssembly is { } assembly && !IsSolutionAssembly(assembly);
    }

    internal (string NodeId, string AssemblyIdentity)? ExternalTypeTarget(ITypeSymbol type)
    {
        if (!IsOutsideSolution(type) || type.ContainingAssembly is not { } assembly)
            return null;
        if (Inputs.SolutionAssemblyNames?.Contains(assembly.Name) == true)
            return null;
        var docCommentId = SymbolIdFactory.MakeDocCommentId(type, LocationResolver.DocumentIds,
            LocationResolver.WorkspaceDocumentLookup);
        if (docCommentId == null)
            return null;
        return (SymbolId.Compose(docCommentId, BoundaryNodeInfo.AssemblyToken), assembly.Identity.GetDisplayName());
    }

    /// <summary>
    ///     True when <paramref name="documentPath" /> is a generated document, per the
    ///     snapshot document inventory.
    /// </summary>
    internal bool IsGenerated(string? documentPath)
    {
        return LocationResolver.IsGenerated(documentPath);
    }

    internal bool IsInScope(SyntaxTree? syntaxTree)
    {
        return ExtractionUtils.IsInScope(ScopeDocuments, LocationResolver, syntaxTree);
    }

    internal DocumentId? ResolveDocumentId(SyntaxTree? syntaxTree) =>
        LocationResolver.ResolveDocumentId(syntaxTree);

    /// <summary>
    ///     True when a declaration of any part of <paramref name="member" /> lies in the extraction
    ///     scope. A compiler-made member without syntax (an implicit constructor, a backing field) takes the
    ///     scope of its containing type.
    /// </summary>
    internal bool IsMemberInScope(ISymbol member)
    {
        var syntaxRefs = ExtractionUtils.DeclaringReferencesOf(member).ToList();
        if (syntaxRefs.Count == 0)
        {
            var containingType = member.ContainingType;
            if (containingType == null)
                return true;
            return containingType.DeclaringSyntaxReferences.Any(syntaxRef => IsInScope(syntaxRef.SyntaxTree));
        }

        return syntaxRefs.Any(syntaxRef => IsInScope(syntaxRef.SyntaxTree));
    }

    /// <summary>True when a declaration of this one part, not of its other part, lies in the extraction scope.</summary>
    internal bool IsPartInScope(ISymbol part)
    {
        return part.DeclaringSyntaxReferences.Any(syntaxRef => IsInScope(syntaxRef.SyntaxTree));
    }

    internal IEnumerable<INamedTypeSymbol> GetAllNamedTypes()
    {
        return ExtractionUtils.GetAllNamedTypes(Compilation.Assembly.GlobalNamespace);
    }

    internal (string? path, int? sl, int? sc, int? el, int? ec) Resolve(ISymbol symbol)
    {
        return LocationResolver.Resolve(symbol);
    }

    /// <summary>Use the containing type's location for a member with no declaring syntax.</summary>
    internal SyntaxNode? DeclaringSyntaxOrContainingType(ISymbol symbol)
    {
        var owner = symbol.DeclaringSyntaxReferences.IsEmpty ? symbol.ContainingType : symbol;
        return owner == null ? null : LocationResolver.PrimaryDeclaration(owner)?.GetSyntax();
    }

    internal void RecordUnresolvedBinding(SymbolInfo symbolInfo, SyntaxNode node, SemanticModel semanticModel)
    {
        Incompleteness?.RecordUnresolved(symbolInfo, node, semanticModel);
    }

    internal void RecordUnresolvedBinding(SyntaxNode node, SemanticModel semanticModel)
    {
        Incompleteness?.RecordUnresolved(node, semanticModel);
    }

    internal void RecordFilteredExternal(ISymbol resolvedTarget, SyntaxNode? node)
    {
        Incompleteness?.RecordFilteredExternal(resolvedTarget, node, Compilation);
    }

    internal SemanticModel GetOrCreateSemanticModel(SyntaxTree syntaxTree)
    {
        if (Inputs.SemanticModelCache.TryGetValue(syntaxTree, out var model))
            return model;

        model = Compilation.GetSemanticModel(syntaxTree);
        Inputs.SemanticModelCache[syntaxTree] = model;
        return model;
    }

    internal string? MakeSymbolId(ISymbol symbol)
    {
        if (symbol is ITypeSymbol type && ExternalTypeTarget(type) is { } external)
            return external.NodeId;
        return SymbolIdFactory.Make(symbol, AssemblyIdentity, LocationResolver.DocumentIds,
            LocationResolver.WorkspaceDocumentLookup);
    }

    internal string? MakeOwnerId(ISymbol owner)
    {
        return owner is IAssemblySymbol assembly
            ? GraphNodeIds.AssemblyPrefix + assembly.Identity.GetDisplayName()
            : MakeSymbolId(owner);
    }

    internal (string? path, int? startLine, int? startColumn, int? endLine, int? endColumn)
        GetLocationInfo(Location location)
    {
        return LocationResolver.Resolve(location);
    }

    /// <summary>The one edge maker of the workspace extractors (S01-F32).</summary>
    internal EdgeRecord MakeEdge(
        string sourceId,
        string targetId,
        string kind,
        string extractorVersion,
        (string? path, int? sl, int? sc, int? el, int? ec)? location,
        string provenance = Provenance.CompilerProved,
        string? typeArgumentsJson = null,
        bool sourceIsBoundary = false,
        bool targetIsBoundary = false,
        string? receiverTypeConstraintsJson = null,
        string? catchFilterJson = null, string? registrationJson = null,
        string? targetAssemblyIdentity = null,
        bool inAttributeArgument = false)
    {
        var sourceDocumentPath = location?.path;
        return new EdgeRecord
        {
            SourceSymbolId = sourceId,
            TargetSymbolId = targetId,
            Kind = kind,
            Provenance = provenance,
            SnapshotId = SnapshotId,
            ExtractorVersion = extractorVersion,
            SourceDocumentPath = sourceDocumentPath,
            SourceStartLine = location?.sl,
            SourceStartColumn = location?.sc,
            SourceEndLine = location?.el,
            SourceEndColumn = location?.ec,
            TypeArgumentsJson = typeArgumentsJson,
            ReceiverTypeConstraintsJson = receiverTypeConstraintsJson,
            CatchFilterJson = catchFilterJson,
            RegistrationJson = registrationJson,
            TargetAssemblyIdentitiesJson = targetAssemblyIdentity == null ? null : CanonicalSetJson.SerializeFlat([targetAssemblyIdentity]),
            InAttributeArgument = inAttributeArgument,
            IsCrossGenerated = IsGenerated(sourceDocumentPath),
            SourceIsBoundary = sourceIsBoundary || GraphNodeIds.IsAssembly(sourceId),
            TargetIsBoundary = targetIsBoundary
        };
    }
}
