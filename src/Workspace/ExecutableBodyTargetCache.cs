using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

internal readonly record struct ExecutableBodyTarget(
    string Kind, ISymbol Target, OperationShapeExtractor.AccessorAccess Accessors);

internal sealed class ExecutableBodyTargetCache
{
    private readonly Dictionary<Compilation, Dictionary<ISymbol, Dictionary<SyntaxNode, List<ExecutableBodyTarget>>>> _compilations =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<SyntaxNode> _rootOrder = [];

    internal bool IsComplete { get; set; }

    internal void ObserveRoot(Compilation compilation, ISymbol owner, SyntaxNode root)
    {
        if (!_compilations.TryGetValue(compilation, out var owners))
        {
            owners = new Dictionary<ISymbol, Dictionary<SyntaxNode, List<ExecutableBodyTarget>>>(SymbolEqualityComparer.Default);
            _compilations.Add(compilation, owners);
        }

        if (!owners.TryGetValue(owner, out var roots))
        {
            roots = new Dictionary<SyntaxNode, List<ExecutableBodyTarget>>(ReferenceEqualityComparer.Instance);
            owners.Add(owner, roots);
        }

        if (roots.TryAdd(root, []))
            _rootOrder.Add(root);
    }

    internal void NotifyRoots(Action<SyntaxNode> notify)
    {
        foreach (var root in _rootOrder)
            notify(root);
    }

    internal void AddTarget(
        Compilation compilation, ISymbol owner, SyntaxNode root, string kind, ISymbol target,
        OperationShapeExtractor.AccessorAccess accessors)
    {
        if (kind is not (nameof(EdgeKind.Calls) or nameof(EdgeKind.Constructs) or nameof(EdgeKind.Reads)
            or nameof(EdgeKind.Writes) or nameof(EdgeKind.References) or nameof(EdgeKind.MethodGroupRef)))
            return;

        if (!_compilations.TryGetValue(compilation, out var owners) ||
            !owners.TryGetValue(owner, out var roots) ||
            !roots.TryGetValue(root, out var targets))
            return;

        targets.Add(new ExecutableBodyTarget(kind, target, accessors));
    }

    internal bool TryGetTargets(
        Compilation compilation, ISymbol owner, SyntaxNode root, out IReadOnlyList<ExecutableBodyTarget> targets)
    {
        if (_compilations.TryGetValue(compilation, out var owners) &&
            owners.TryGetValue(owner, out var roots) &&
            roots.TryGetValue(root, out var found))
        {
            targets = found;
            return true;
        }

        targets = [];
        return false;
    }
}
