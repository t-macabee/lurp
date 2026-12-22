using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

internal sealed class TypeOfReflectionExtractor(ReflectionExtractionContext context)
{
    internal List<EdgeRecord> Extract(IReadOnlyList<TypeOfExpressionSyntax> typeOfExpressions, SemanticModel semanticModel)
    {
        var edges = new List<EdgeRecord>();

        foreach (var typeOfExpr in typeOfExpressions)
        {
            var typeInfo = semanticModel.GetTypeInfo(typeOfExpr.Type);
            if (typeInfo.Type == null)
            {
                context.RecordUnresolvedBinding(typeOfExpr.Type, semanticModel);
                continue;
            }

            context.RecordFilteredExternal(typeInfo.Type, typeOfExpr);

            var targetId = context.MakeSymbolId(typeInfo.Type);
            if (targetId == null)
                continue;

            var sourceId = context.OwnerIdOf(typeOfExpr);
            if (sourceId == null)
                continue;

            var loc = context.GetLocationInfo(typeOfExpr.GetLocation());
            edges.Add(context.MakeEdge(sourceId, targetId, nameof(EdgeKind.ReflectionTypeRef), ExtractorConstants.ReflectionExtractor, loc,
                inAttributeArgument: IsInAttributeArgument(typeOfExpr)));
        }

        return edges;
    }

    private static bool IsInAttributeArgument(TypeOfExpressionSyntax typeOfExpression) =>
        typeOfExpression.Ancestors()
            .TakeWhile(static ancestor => ancestor is not MemberDeclarationSyntax)
            .Any(static ancestor => ancestor is AttributeArgumentSyntax);
}