namespace Lurp.Storage;

internal static class SynthesizedRecordMembers
{
    private static readonly HashSet<string> MethodNames = new(StringComparer.Ordinal)
    {
        "Equals",
        "GetHashCode",
        "ToString",
        "PrintMembers",
        "op_Equality",
        "op_Inequality",
        "{Clone}$",
        "get_EqualityContract"
    };

    private const string EqualityContract = "EqualityContract";

    internal static bool MayBeBoilerplate(string symbolId)
    {
        var separator = symbolId.IndexOf('|');
        var docCommentId = separator < 0 ? symbolId : symbolId[..separator];
        if (!docCommentId.StartsWith("M:", StringComparison.Ordinal) && !docCommentId.StartsWith("P:", StringComparison.Ordinal))
            return false;
        var name = SymbolSearchNames.SimpleName(docCommentId, docCommentId);
        return name == EqualityContract || MethodNames.Contains(name);
    }

    internal static bool IsBoilerplate(IndexedSymbolInfo? info)
    {
        if (info == null || info.Kind is not (IndexedSymbolKind.Method or IndexedSymbolKind.Property))
            return false;
        if (string.IsNullOrEmpty(info.MetadataJson))
            return false;
        if (!SymbolMetadata.IsImplicitlyDeclared(SymbolMetadata.Parse(info.MetadataJson, info.SymbolId.DocCommentId)))
            return false;

        var name = SymbolSearchNames.SimpleName(info.SymbolId.DocCommentId, info.FullyQualifiedName ?? info.SymbolId.DocCommentId);
        return info.Kind == IndexedSymbolKind.Property
            ? name == EqualityContract
            : MethodNames.Contains(name);
    }
}
