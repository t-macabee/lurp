using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Adapters;

public sealed partial class AspNetCoreAdapter
{
    private static readonly ConditionalWeakTable<Compilation, StrongBox<bool>> _registersRoutes = new();
    private static readonly ConditionalWeakTable<Compilation, StrongBox<bool>> _reachesRoutes = new();
    private static readonly StrongBox<bool> TrueBox = new(true);
    private static readonly StrongBox<bool> FalseBox = new(false);

    private static bool RegistersRoutes(Compilation compilation, AdapterExtractionContext context)
    {
        if (_registersRoutes.TryGetValue(compilation, out var cached))
            return cached.Value;

        var registers = compilation.GetTypeByMetadataName(EndpointRouteBuilder) != null &&
            HasRouteRegistration(compilation, context);
        _registersRoutes.AddOrUpdate(compilation, registers ? TrueBox : FalseBox);
        return registers;
    }

    private static bool HasRouteRegistration(Compilation compilation, AdapterExtractionContext context)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!HasRouteName(invocation.Expression))
                    continue;

                model ??= ReferenceEquals(compilation, context.Compilation)
                    ? context.GetSemanticModel(tree)
                    : compilation.GetSemanticModel(tree);
                if (model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method &&
                    ClassifyCall(method, hasMiddleware: false, hasEndpoints: true) == FrameworkCall.Route)
                    return true;
            }
        }

        return false;
    }

    private static bool HasRouteName(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        var name = expression switch
        {
            IdentifierNameSyntax identifier => identifier,
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax identifier } => identifier,
            MemberBindingExpressionSyntax { Name: IdentifierNameSyntax identifier } => identifier,
            _ => null
        };
        return name?.Identifier.ValueText is "Map" or "MapGet" or "MapPost" or "MapPut" or
            "MapDelete" or "MapPatch" or "MapMethods" or "MapFallback";
    }

    private static bool ReachesRoutes(Compilation compilation, AdapterExtractionContext context)
    {
        if (_reachesRoutes.TryGetValue(compilation, out var cached))
            return cached.Value;

        var visited = new HashSet<Compilation>(ReferenceEqualityComparer.Instance) { compilation };
        var pending = new Stack<Compilation>();
        pending.Push(compilation);
        while (pending.TryPop(out var current))
        {
            if (_reachesRoutes.TryGetValue(current, out var known) ? known.Value : RegistersRoutes(current, context))
            {
                _reachesRoutes.AddOrUpdate(compilation, TrueBox);
                return true;
            }

            if (known != null)
                continue;

            foreach (var reference in current.References.OfType<CompilationReference>())
            {
                if (visited.Add(reference.Compilation))
                    pending.Push(reference.Compilation);
            }
        }

        // Cache false only after the search finds no route in any reachable compilation.
        foreach (var current in visited)
            _reachesRoutes.AddOrUpdate(current, FalseBox);
        return false;
    }
}
