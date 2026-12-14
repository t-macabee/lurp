using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.Json;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

/// <summary>
///     For every type that implements an interface, emit a may_dispatch_to edge
///     from each interface member to the effective implementation.
///     Dispatch resolution strategy:
///     For each concrete type, iterate over AllInterfaces and their members.
///     Use Roslyn's FindImplementationForInterfaceMember to resolve the
///     effective implementation (which may be inherited from a base type).
///     Then classify provenance: "compiler_proved" if the type that declares the
///     implementing member maps the interface member to it itself, "possible" if
///     only a derived type maps it to an inherited member (S01-F15).
///     When the interface is a constructed generic (e.g. IRepository&lt;Customer&gt;),
///     the concrete type arguments are captured as JSON in the edge's
///     TypeArgumentsJson field so consumers can distinguish dispatch targets
///     bound to different type arguments.
/// </summary>
internal sealed class InterfaceDispatchExtractor(PolymorphismExtractionContext context)
{
    internal List<EdgeRecord> Extract(List<INamedTypeSymbol> allTypes)
    {
        var edges = new List<EdgeRecord>();
        var seen = new HashSet<EdgeRecord>(EdgeRecordComparer.Instance);

        foreach (var type in allTypes)
        {
            if (type.TypeKind == TypeKind.Interface)
            {
                foreach (var member in type.GetMembers())
                {
                    if (member.IsStatic || member.IsAbstract || !HasImplementation(member) ||
                        member is not (IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } or
                        IPropertySymbol or IEventSymbol))
                        continue;

                    foreach (var implementedMember in ExplicitInterfaceMembers(member))
                        EmitInterfaceDeclarationEdge(type, implementedMember, member, edges, seen);
                }

                continue;
            }

            if (type.TypeKind != TypeKind.Class && type.TypeKind != TypeKind.Struct)
                continue;

            if (type.AllInterfaces.IsEmpty)
                continue;

            foreach (var iface in type.AllInterfaces)
            {
                var typeArgsJson = GetTypeArgumentsJson(iface);

                foreach (var member in iface.GetMembers()) EmitInterfaceDispatchEdge(type, member, edges, seen, typeArgsJson);
            }
        }

        return edges;
    }

    private static bool HasImplementation(ISymbol member)
    {
        foreach (var syntaxRef in member.DeclaringSyntaxReferences)
        {
            switch (syntaxRef.GetSyntax())
            {
                case MethodDeclarationSyntax method when method.Body != null || method.ExpressionBody != null:
                    return true;
                case PropertyDeclarationSyntax property when property.ExpressionBody != null:
                    return true;
                case IndexerDeclarationSyntax indexer when indexer.ExpressionBody != null:
                    return true;
                case BasePropertyDeclarationSyntax property when property.AccessorList is { } accessors &&
                    accessors.Accessors.Any(accessor => accessor.Body != null || accessor.ExpressionBody != null):
                    return true;
            }
        }

        return false;
    }

    private static IEnumerable<ISymbol> ExplicitInterfaceMembers(ISymbol member)
    {
        return member switch
        {
            IMethodSymbol method => method.ExplicitInterfaceImplementations,
            IPropertySymbol property => property.ExplicitInterfaceImplementations,
            IEventSymbol @event => @event.ExplicitInterfaceImplementations,
            _ => []
        };
    }

    private void EmitInterfaceDeclarationEdge(
        INamedTypeSymbol declaringInterface,
        ISymbol implementedMember,
        ISymbol implementingMember,
        List<EdgeRecord> edges,
        HashSet<EdgeRecord> seen)
    {
        if (implementedMember is not (IMethodSymbol or IPropertySymbol or IEventSymbol))
            return;

        var sourceId = context.MakeSymbolId(implementedMember);
        if (sourceId == null)
            return;

        context.RecordFilteredExternal(implementedMember, context.DeclaringSyntaxOrContainingType(declaringInterface));

        var targetId = context.MakeSymbolId(implementingMember);
        if (targetId == null || targetId == sourceId)
            return;

        var typeArgumentsJson = GetTypeArgumentsJson(implementedMember.ContainingType as INamedTypeSymbol);
        var edge = context.MakeMayDispatchEdge(sourceId, targetId, implementingMember, Provenance.CompilerProved, typeArgumentsJson);
        if (seen.Add(edge))
            edges.Add(edge);
    }

    private void EmitInterfaceDispatchEdge(INamedTypeSymbol type, ISymbol member, List<EdgeRecord> edges, HashSet<EdgeRecord> seen, string? typeArgumentsJson)
    {
        if (member is not IMethodSymbol and not IPropertySymbol and not IEventSymbol)
            return;

        var ifaceMemberId = context.MakeSymbolId(member);
        if (ifaceMemberId == null)
            return;

        context.RecordFilteredExternal(member, context.DeclaringSyntaxOrContainingType(type));

        var implMember = type.FindImplementationForInterfaceMember(member);
        if (implMember == null)
            return;

        var implMemberId = context.MakeSymbolId(implMember);
        if (implMemberId == null || implMemberId == ifaceMemberId)
            return;

        var isDirect = SymbolEqualityComparer.Default.Equals(
            implMember.ContainingType.FindImplementationForInterfaceMember(member), implMember);
        var provenance = isDirect ? Provenance.CompilerProved : Provenance.Possible;

        var edge = context.MakeMayDispatchEdge(ifaceMemberId, implMemberId, implMember, provenance, typeArgumentsJson);
        if (seen.Add(edge))
            edges.Add(edge);
    }

    private sealed class EdgeRecordComparer : IEqualityComparer<EdgeRecord>
    {
        internal static readonly EdgeRecordComparer Instance = new();

        public bool Equals(EdgeRecord? x, EdgeRecord? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x is null || y is null)
                return false;

            return string.Equals(x.SourceSymbolId, y.SourceSymbolId, StringComparison.Ordinal) &&
                   string.Equals(x.TargetSymbolId, y.TargetSymbolId, StringComparison.Ordinal) &&
                   string.Equals(x.Kind, y.Kind, StringComparison.Ordinal) &&
                   string.Equals(x.Provenance, y.Provenance, StringComparison.Ordinal) &&
                   string.Equals(x.ExtractorVersion, y.ExtractorVersion, StringComparison.Ordinal) &&
                   string.Equals(x.SourceDocumentPath, y.SourceDocumentPath, StringComparison.Ordinal) &&
                   x.SourceStartLine == y.SourceStartLine &&
                   x.SourceStartColumn == y.SourceStartColumn &&
                   x.SourceEndLine == y.SourceEndLine &&
                   x.SourceEndColumn == y.SourceEndColumn &&
                   x.IsCrossGenerated == y.IsCrossGenerated &&
                   string.Equals(x.TypeArgumentsJson, y.TypeArgumentsJson, StringComparison.Ordinal) &&
                   string.Equals(x.ReceiverTypeConstraintsJson, y.ReceiverTypeConstraintsJson, StringComparison.Ordinal) &&
                   x.SourceIsBoundary == y.SourceIsBoundary &&
                   x.TargetIsBoundary == y.TargetIsBoundary;
        }

        public int GetHashCode(EdgeRecord obj)
        {
            var hash = new HashCode();
            hash.Add(obj.SourceSymbolId, StringComparer.Ordinal);
            hash.Add(obj.TargetSymbolId, StringComparer.Ordinal);
            hash.Add(obj.Kind, StringComparer.Ordinal);
            hash.Add(obj.Provenance, StringComparer.Ordinal);
            hash.Add(obj.ExtractorVersion, StringComparer.Ordinal);
            hash.Add(obj.SourceDocumentPath, StringComparer.Ordinal);
            hash.Add(obj.SourceStartLine);
            hash.Add(obj.SourceStartColumn);
            hash.Add(obj.SourceEndLine);
            hash.Add(obj.SourceEndColumn);
            hash.Add(obj.IsCrossGenerated);
            hash.Add(obj.TypeArgumentsJson, StringComparer.Ordinal);
            hash.Add(obj.ReceiverTypeConstraintsJson, StringComparer.Ordinal);
            hash.Add(obj.SourceIsBoundary);
            hash.Add(obj.TargetIsBoundary);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    ///     If the interface is a constructed generic type (e.g. IRepository&lt;Customer&gt;),
    ///     return a JSON array of the concrete type-argument display strings.
    ///     Returns null for non-generic or unconstructed interfaces.
    /// </summary>
    private static string? GetTypeArgumentsJson(INamedTypeSymbol iface)
    {
        if (!iface.IsGenericType || iface.TypeArguments.IsEmpty)
            return null;

        // Skip if the interface is the unconstructed generic definition itself
        if (SymbolEqualityComparer.Default.Equals(iface, iface.ConstructedFrom))
            return null;

        var args = iface.TypeArguments.Select(a => a.ToDisplayString()).ToArray();
        return JsonSerializer.Serialize(args);
    }
}