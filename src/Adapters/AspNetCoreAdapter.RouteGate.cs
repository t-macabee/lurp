using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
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

    private const int TextChunkSize = 4096;
    private const int TextChunkOverlap = 2;

    private static bool HasRouteRegistration(Compilation compilation, AdapterExtractionContext context)
    {
        var buffer = ArrayPool<char>.Shared.Rent(TextChunkSize);
        try
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (!MayNameARoute(tree, buffer))
                    continue;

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
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    // A route call needs a name that starts with "Map". Walking the syntax of a tree creates its node
    // wrappers, so read the source text first and skip a tree that cannot hold such a name. The text can
    // differ from the identifier value in two ways, and the check keeps both: a Unicode escape (\u or \U)
    // and a formatting character that the compiler removes from the identifier. A tree without text
    // is walked.
    private static bool MayNameARoute(SyntaxTree tree, char[] buffer)
    {
        if (!tree.TryGetText(out var text))
            return true;

        // Chunks overlap so that a match cannot fall across a chunk boundary.
        var step = buffer.Length - TextChunkOverlap;
        for (var start = 0; start < text.Length; start += step)
        {
            var count = Math.Min(buffer.Length, text.Length - start);
            text.CopyTo(start, buffer, 0, count);
            var chunk = buffer.AsSpan(0, count);
            if (chunk.IndexOf("Map", StringComparison.Ordinal) >= 0 ||
                chunk.IndexOf("\\u", StringComparison.OrdinalIgnoreCase) >= 0 ||
                HasFormattingCharacter(chunk))
                return true;

            if (start + count >= text.Length)
                break;
        }

        return false;
    }

    private static bool HasFormattingCharacter(ReadOnlySpan<char> chunk)
    {
        if (chunk.IndexOfAnyExceptInRange('\0', '\u007F') < 0)
            return false;

        foreach (var rune in chunk.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
                return true;
        }

        return false;
    }

    // Only a call with a receiver or a qualifier can be a route call. The route methods are extension
    // methods, and C# does not bind an extension method by its simple name, not even with "using static".
    // A call by simple name is skipped, so the gate does not bind it.
    private static bool HasRouteName(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        var name = expression switch
        {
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
