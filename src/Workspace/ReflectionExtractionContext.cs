using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Lurp.Workspace;

internal sealed class ReflectionExtractionContext : ExtractionContextBase
{
    internal ReflectionExtractionContext(ProjectExtractionInputs inputs)
        : base(inputs)
    {
        foreach (var type in GetAllNamedTypes())
        {
            Add(_typesBySimpleName, type.MetadataName, type);
            Add(_typesByFullName, ExtractionUtils.FullMetadataName(type), type);
            foreach (var member in type.GetMembers())
                Add(_membersByName, member.MetadataName, member);
        }
    }

    // D21: names match ordinally; a call that passes IgnoreCase reads them ignoring case.
    private readonly Dictionary<string, List<INamedTypeSymbol>> _typesBySimpleName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<INamedTypeSymbol>> _typesByFullName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ISymbol>> _membersByName = new(StringComparer.Ordinal);

    /// <summary>The declared members (nested types included) with the metadata name <paramref name="name" />.</summary>
    internal IEnumerable<ISymbol> MembersNamed(string name, bool ignoreCase) => Lookup(_membersByName, name, ignoreCase);

    /// <summary>The declared types with the simple metadata name <paramref name="name" /> (<c>Inner`1</c>).</summary>
    internal IEnumerable<INamedTypeSymbol> TypesBySimpleName(string name, bool ignoreCase) => Lookup(_typesBySimpleName, name, ignoreCase);

    /// <summary>
    ///     D144: the declared types with the namespace-qualified metadata name <paramref name="name" />
    ///     (<c>N.Outer+Inner`1</c>), the form that <c>Type.GetType</c>, <c>Assembly.GetType</c> and
    ///     <c>Activator.CreateInstance</c> read.
    /// </summary>
    internal IEnumerable<INamedTypeSymbol> TypesByFullName(string name, bool ignoreCase) => Lookup(_typesByFullName, name, ignoreCase);

    /// <summary>
    ///     D144: the type part of a runtime type name: the text before the assembly qualifier (the
    ///     first comma outside brackets) and before a generic argument list or an array suffix.
    /// </summary>
    internal static string TypeNameOf(string text)
    {
        var end = text.Length;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[')
                depth++;
            else if (text[i] == ']')
                depth--;
            else if (text[i] == ',' && depth == 0)
            {
                end = i;
                break;
            }
        }

        var typeName = text[..end];
        var bracket = typeName.IndexOf('[', StringComparison.Ordinal);
        return (bracket < 0 ? typeName : typeName[..bracket]).Trim();
    }

    private static IEnumerable<T> Lookup<T>(Dictionary<string, List<T>> index, string name, bool ignoreCase)
    {
        if (!ignoreCase)
            return index.TryGetValue(name, out var exact) ? exact : [];
        return index.Where(entry => string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase))
            .SelectMany(entry => entry.Value);
    }

    private static void Add<T>(Dictionary<string, List<T>> index, string name, T symbol)
    {
        if (!index.TryGetValue(name, out var list))
        {
            list = [];
            index.Add(name, list);
        }

        list.Add(symbol);
    }

    private Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>>? _rootsByTree;
    private Dictionary<SyntaxTree, Dictionary<(SyntaxKind Kind, TextSpan Span), IOperation>>? _boundOperations;

    internal void SetRootIndex(Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>> index)
    {
        _rootsByTree = index;
    }

    internal void RegisterBoundOperation(IOperation operation)
    {
        if (operation.IsImplicit || operation is not (IInvocationOperation or IObjectCreationOperation or INameOfOperation))
            return;

        var syntax = operation.Syntax;
        _boundOperations ??= new Dictionary<SyntaxTree, Dictionary<(SyntaxKind Kind, TextSpan Span), IOperation>>(ReferenceEqualityComparer.Instance);
        if (!_boundOperations.TryGetValue(syntax.SyntaxTree, out var operations))
        {
            operations = new Dictionary<(SyntaxKind Kind, TextSpan Span), IOperation>();
            _boundOperations.Add(syntax.SyntaxTree, operations);
        }

        operations.TryAdd((syntax.Kind(), syntax.Span), operation);
    }

    internal IInvocationOperation? InvocationOperation(InvocationExpressionSyntax syntax, SemanticModel semanticModel)
    {
        return TryGetBoundOperation(syntax, out var operation)
            ? operation as IInvocationOperation
            : semanticModel.GetOperation(syntax) as IInvocationOperation;
    }

    internal IObjectCreationOperation? CreationOperation(BaseObjectCreationExpressionSyntax syntax, SemanticModel semanticModel)
    {
        return TryGetBoundOperation(syntax, out var operation)
            ? operation as IObjectCreationOperation
            : semanticModel.GetOperation(syntax) as IObjectCreationOperation;
    }

    internal INameOfOperation? NameOfOperation(InvocationExpressionSyntax syntax, SemanticModel semanticModel)
    {
        if (TryGetBoundOperation(syntax, out var operation))
            return operation as INameOfOperation;

        NameOfReflectionExtractor.BindObserver.Value?.Invoke(syntax);
        return semanticModel.GetOperation(syntax) as INameOfOperation;
    }

    internal void ClearBoundOperations(SyntaxTree tree)
    {
        _boundOperations?.Remove(tree);
    }

    private bool TryGetBoundOperation(SyntaxNode syntax, out IOperation? operation)
    {
        operation = null;
        return _boundOperations != null &&
               _boundOperations.TryGetValue(syntax.SyntaxTree, out var operations) &&
               operations.TryGetValue((syntax.Kind(), syntax.Span), out operation);
    }

    /// <summary>
    ///     D20: the member that runs <paramref name="node" />, by the one owner rule of
    ///     <see cref="ExecutableRoots" />: the owner of the smallest root that contains the node.
    ///     Null outside every root (for example an assembly attribute).
    /// </summary>
    internal ISymbol? OwnerOf(SyntaxNode node)
    {
        if (_rootsByTree == null || !_rootsByTree.TryGetValue(node.SyntaxTree, out var roots))
            return null;

        ISymbol? owner = null;
        var smallest = int.MaxValue;
        foreach (var (span, candidate) in roots)
        {
            if (span.Length < smallest && span.Contains(node.Span))
            {
                owner = candidate;
                smallest = span.Length;
            }
        }

        return owner;
    }

    internal string? OwnerIdOf(SyntaxNode node)
    {
        return OwnerOf(node) is { } owner ? MakeSymbolId(owner) : null;
    }

}
