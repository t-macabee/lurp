using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using DocumentId = Lurp.Workspace.DocumentId;

namespace Lurp.Adapters;

/// <summary>
///     The inputs of one adapter run: the project's shared extraction inputs (S01-F32), the one edge
///     maker (S02-F19) and the D8 owner roots. Adapters do not dedupe their edges: the store collapse
///     keeps the row of the highest provenance rank for each relation (D6, D27).
/// </summary>
public sealed class AdapterExtractionContext
{
    private readonly AdapterWorkspaceContext _workspace;
    private readonly Dictionary<SyntaxTree, Compilation?> _referencedCompilations = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SyntaxTree, SemanticModel?> _referencedModels = new(ReferenceEqualityComparer.Instance);

    internal AdapterExtractionContext(ProjectExtractionInputs inputs)
    {
        Inputs = inputs;
        _workspace = new AdapterWorkspaceContext(inputs);
    }

    internal ProjectExtractionInputs Inputs { get; }

    public Compilation Compilation => _workspace.Compilation;
    public string SnapshotId => _workspace.SnapshotId;
    public EdgeLocationResolver LocationResolver => _workspace.LocationResolver;

    /// <summary>
    ///     Document IDs in scope. A null scope includes the whole compilation.
    ///     Honored by every adapter, including <c>EfCoreAdapter</c>, whose annotations carry
    ///     the evidence document and are retired by
    ///     <c>SqliteIndexStore.DeleteFactsByDocumentPaths</c> over the same scope.
    /// </summary>
    public IReadOnlySet<DocumentId>? ScopeDocuments => _workspace.ScopeDocuments;

    /// <summary>
    ///     Collector for unobservable-binding records, shared with the workspace
    ///     extractors so adapter-detected incompleteness lands in the same persisted
    ///     vocabulary.
    /// </summary>
    internal BindingIncompletenessCollector? Incompleteness => _workspace.Incompleteness;

    internal string AssemblyIdentity => _workspace.AssemblyIdentity;

    public SemanticModel GetSemanticModel(SyntaxTree tree)
    {
        return _workspace.GetOrCreateSemanticModel(tree);
    }

    internal bool IsSolutionSymbol(ISymbol symbol)
    {
        return symbol.ContainingAssembly is { } assembly && IsSolutionAssembly(assembly);
    }

    internal bool IsSolutionAssembly(IAssemblySymbol assembly)
    {
        return _workspace.IsSolutionAssembly(assembly);
    }

    internal SemanticModel? GetDeclaringSemanticModel(SyntaxTree tree)
    {
        if (Compilation.ContainsSyntaxTree(tree))
            return GetSemanticModel(tree);

        if (!_referencedModels.TryGetValue(tree, out var model))
        {
            model = GetDeclaringCompilation(tree)?.GetSemanticModel(tree);
            _referencedModels.Add(tree, model);
        }

        return model;
    }

    internal Compilation? GetDeclaringCompilation(SyntaxTree tree)
    {
        if (Compilation.ContainsSyntaxTree(tree))
            return Compilation;

        if (!_referencedCompilations.TryGetValue(tree, out var compilation))
        {
            compilation = FindReferencedCompilation(tree);
            _referencedCompilations.Add(tree, compilation);
        }

        return compilation;
    }

    internal ProjectExtractionInputs CreateCompilationInputs(Compilation compilation)
    {
        if (ReferenceEquals(compilation, Compilation))
            return Inputs with { ScopeDocuments = null, Incompleteness = null };

        var documentIds = new Dictionary<SyntaxTree, DocumentId>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            var id = LocationResolver.ResolveDocumentId(tree) ??
                     LocationResolver.WorkspaceDocumentLookup?.Invoke(tree);
            if (id is { } documentId)
                documentIds[tree] = documentId;
        }

        return Inputs with
        {
            Compilation = compilation,
            LocationResolver = LocationResolver.WithDocumentIds(documentIds),
            ScopeDocuments = null,
            Incompleteness = null,
            SemanticModelCache = []
        };
    }

    private Compilation? FindReferencedCompilation(SyntaxTree tree)
    {
        var visited = new HashSet<Compilation>(ReferenceEqualityComparer.Instance) { Compilation };
        var pending = new Queue<Compilation>();
        pending.Enqueue(Compilation);
        while (pending.TryDequeue(out var current))
        {
            foreach (var reference in current.References.OfType<CompilationReference>())
            {
                var referenced = reference.Compilation;
                if (!visited.Add(referenced))
                    continue;

                if (referenced.ContainsSyntaxTree(tree))
                    return referenced;

                pending.Enqueue(referenced);
            }
        }

        return null;
    }

    public bool IsInScope(SyntaxTree? syntaxTree)
    {
        return _workspace.IsInScope(syntaxTree);
    }

    /// <summary>
    ///     True when any declaring part of <paramref name="symbol" /> is in scope: a part of a
    ///     partial type, or of a partial method, property or event. Used by
    ///     the symbol-driven adapters, which have no syntax tree at the point they decide
    ///     whether to walk a type.
    /// </summary>
    /// <remarks>
    ///     Any-part rather than all-parts matches the type-level granularity of the
    ///     Workspace guards. The incremental extraction scope is already widened to every
    ///     stored document declaring a part of a touched type
    ///     (<c>IncrementalIndexer.ExpandToDeclaringTypeParts</c>), so stored parts are in scope
    ///     together or not at all. A part in a file that the snapshot does not store is never
    ///     in scope. An implicitly-declared symbol has no document to scope by and stays in
    ///     scope.
    /// </remarks>
    public bool IsSymbolInScope(ISymbol? symbol)
    {
        if (symbol == null)
            return true;

        var references = ExtractionUtils.DeclaringReferencesOf(symbol).ToList();
        if (references.Count == 0)
            return true;

        return references.Any(reference => IsInScope(reference.SyntaxTree));
    }

    /// <summary>Every named type of the compilation's own assembly, nested types included.</summary>
    internal IEnumerable<INamedTypeSymbol> GetAllNamedTypes()
    {
        return _workspace.GetAllNamedTypes();
    }

    internal string? MakeSymbolId(ISymbol symbol)
    {
        return _workspace.MakeSymbolId(symbol);
    }

    /// <summary>The code roots in scope, each with its D8 owner (<see cref="ExecutableRoots.Bodies" />).</summary>
    internal IEnumerable<(ISymbol Owner, SyntaxNode Node)> Bodies()
    {
        return ExecutableRoots.Bodies(_workspace);
    }

    /// <summary>The one adapter edge maker (S02-F19).</summary>
    internal EdgeRecord MakeEdge(
        string sourceId,
        string targetId,
        string kind,
        string provenance,
        string extractorVersion,
        (string? path, int? sl, int? sc, int? el, int? ec) location,
        bool sourceIsBoundary = false,
        bool targetIsBoundary = false)
    {
        return _workspace.MakeEdge(sourceId, targetId, kind, extractorVersion, location, provenance,
            sourceIsBoundary: sourceIsBoundary, targetIsBoundary: targetIsBoundary);
    }

    private sealed class AdapterWorkspaceContext(ProjectExtractionInputs inputs) : ExtractionContextBase(inputs);
}
