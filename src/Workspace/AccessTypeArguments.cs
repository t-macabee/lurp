using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

internal static class AccessTypeArguments
{
    internal static string? ForMember(ISymbol member)
    {
        if (member.IsStatic || !ExtractionUtils.IsDispatchPoint(member))
            return null;
        if (member.ContainingType is not INamedTypeSymbol { TypeKind: TypeKind.Interface } iface)
            return null;
        if (!iface.IsGenericType || iface.IsUnboundGenericType || iface.TypeArguments.IsEmpty)
            return null;
        if (SymbolEqualityComparer.Default.Equals(iface, iface.ConstructedFrom))
            return null;
        if (iface.OriginalDefinition.TypeParameters.Any(static parameter => parameter.Variance != VarianceKind.None))
            return null;

        var args = new string[iface.TypeArguments.Length];
        for (var index = 0; index < args.Length; index++)
        {
            if (!TryComparableType(iface.TypeArguments[index], out var display))
                return null;
            args[index] = display;
        }

        return EdgeMerge.SerializeTypeArguments([args]);
    }

    private static bool TryComparableType(ITypeSymbol type, out string display)
    {
        display = string.Empty;
        switch (type)
        {
            case ITypeParameterSymbol:
            case IDynamicTypeSymbol:
            case IErrorTypeSymbol:
                return false;
            case INamedTypeSymbol named:
                if (named.IsUnboundGenericType || named.IsTupleType ||
                    named.NullableAnnotation == NullableAnnotation.Annotated ||
                    named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ||
                    named.TypeKind is TypeKind.Error or TypeKind.Dynamic)
                    return false;
                foreach (var argument in named.TypeArguments)
                    if (!TryComparableType(argument, out _))
                        return false;
                display = named.ToDisplayString();
                return display.Length > 0 && !display.Contains('?') && !display.Contains('(');
            case IArrayTypeSymbol array:
                if (array.NullableAnnotation == NullableAnnotation.Annotated ||
                    !TryComparableType(array.ElementType, out var element))
                    return false;
                display = element + "[" + new string(',', array.Rank - 1) + "]";
                return true;
            case IPointerTypeSymbol pointer:
                if (!TryComparableType(pointer.PointedAtType, out var pointed))
                    return false;
                display = pointed + "*";
                return true;
            default:
                return false;
        }
    }
}
