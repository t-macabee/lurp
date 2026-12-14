using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

internal sealed class NameOfReflectionExtractor(ReflectionExtractionContext context)
{
    internal List<EdgeRecord> Extract(SyntaxNode root, SemanticModel semanticModel)
    {
        var edges = new List<EdgeRecord>();

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!IsNameOfInvocation(invocation, semanticModel))
                continue;

            EmitNameOfEdge(invocation, semanticModel, edges);
        }

        return edges;
    }

    private static bool HasNameOfSyntax(InvocationExpressionSyntax invocation)
    {
        return invocation.Expression is IdentifierNameSyntax identifier
               && identifier.Identifier.Text.Equals("nameof", StringComparison.Ordinal)
               && invocation.ArgumentList.Arguments.Count == 1;
    }

    internal static bool IsNameOfInvocation(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        return HasNameOfSyntax(invocation) && semanticModel.GetOperation(invocation) is INameOfOperation;
    }

    /// <summary>
    ///     True when <paramref name="node" /> is part of a <c>nameof</c> argument. A
    ///     <c>nameof</c> is a compile-time name, not a read or a write, so every
    ///     Reads/Writes producer skips it; this extractor records the names instead.
    /// </summary>
    internal static bool IsInsideNameOf(
        SyntaxNode node,
        SemanticModel semanticModel,
        Dictionary<InvocationExpressionSyntax, bool>? cache = null)
    {
        foreach (var invocation in node.Ancestors().OfType<InvocationExpressionSyntax>())
        {
            if (!HasNameOfSyntax(invocation))
                continue;

            bool isNameOf;
            if (cache != null)
            {
                if (!cache.TryGetValue(invocation, out isNameOf))
                {
                    isNameOf = semanticModel.GetOperation(invocation) is INameOfOperation;
                    cache.Add(invocation, isNameOf);
                }
            }
            else
            {
                isNameOf = semanticModel.GetOperation(invocation) is INameOfOperation;
            }

            if (isNameOf)
                return true;
        }

        return false;
    }

    private void EmitNameOfEdge(InvocationExpressionSyntax invocation, SemanticModel semanticModel, List<EdgeRecord> edges)
    {
        var sourceId = context.OwnerIdOf(invocation);
        if (sourceId == null)
            return;

        var argument = invocation.ArgumentList.Arguments[0].Expression;
        var symbolInfo = semanticModel.GetSymbolInfo(argument);
        var targets = TargetsOf(symbolInfo);

        if (targets.Count == 0)
        {
            context.RecordUnresolvedBinding(symbolInfo, argument, semanticModel);
            return;
        }

        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            context.RecordFilteredExternal(target, argument);
            AddEdge(sourceId, target, invocation, edges, emitted);
        }

        // R147: a nameof names every symbol in its chain at compile time. The
        // argument's own symbol is emitted above; the receivers of its member access
        // (`_holder` in `nameof(_holder.Value)`) are named too, so each one is a
        // ReflectionMemberRef rather than a read.
        for (var receiver = ReceiverOf(argument); receiver != null; receiver = ReceiverOf(receiver))
        {
            var receiverSymbol = semanticModel.GetSymbolInfo(receiver).Symbol;
            if (receiverSymbol is not (IFieldSymbol or IPropertySymbol or IEventSymbol))
                continue;

            context.RecordFilteredExternal(receiverSymbol, receiver);
            AddEdge(sourceId, receiverSymbol, invocation, edges, emitted);
        }
    }

    private static List<ISymbol> TargetsOf(SymbolInfo symbolInfo)
    {
        if (symbolInfo.Symbol is { CanBeReferencedByName: true } symbol)
            return [symbol];
        if (symbolInfo.Symbol == null && symbolInfo.CandidateReason == CandidateReason.MemberGroup)
            return symbolInfo.CandidateSymbols.Where(static candidate => candidate.CanBeReferencedByName).ToList();
        return [];
    }

    private static ExpressionSyntax? ReceiverOf(ExpressionSyntax expression)
    {
        return expression is MemberAccessExpressionSyntax memberAccess ? memberAccess.Expression : null;
    }

    private void AddEdge(string sourceId, ISymbol targetSymbol, InvocationExpressionSyntax invocation, List<EdgeRecord> edges, HashSet<string> emitted)
    {
        var targetId = context.MakeSymbolId(targetSymbol);
        if (targetId == null || !emitted.Add(targetId))
            return;

        var loc = context.GetLocationInfo(invocation.GetLocation());
        edges.Add(context.MakeEdge(sourceId, targetId, nameof(EdgeKind.ReflectionMemberRef), ExtractorConstants.ReflectionExtractor, loc));
    }
}