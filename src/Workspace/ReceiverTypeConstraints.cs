using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

internal static class ReceiverTypeConstraints
{
    internal static string? FromReceiverType(ITypeSymbol? receiverType, MemberEdgeExtractionContext context)
    {
        switch (receiverType)
        {
            case null:
            case IDynamicTypeSymbol:
                return null;
            case ITypeParameterSymbol typeParameter:
                if (typeParameter.ConstraintTypes.IsEmpty)
                    return null;

                var constraintIds = new List<string>();
                foreach (var constraint in typeParameter.ConstraintTypes)
                {
                    var constraintId = context.MakeSymbolId(constraint);
                    if (constraintId == null)
                        return null;
                    constraintIds.Add(constraintId);
                }

                return CanonicalSetJson.Serialize([constraintIds]);
            default:
                var receiverTypeId = context.MakeSymbolId(receiverType);
                return receiverTypeId == null ? null : CanonicalSetJson.Serialize([[receiverTypeId]]);
        }
    }


    internal static List<List<string>> Deserialize(string? json)
    {
        return CanonicalSetJson.Deserialize(json);
    }
}
