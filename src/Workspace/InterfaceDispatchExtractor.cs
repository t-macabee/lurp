using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Lurp.Shared;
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
                    if (member is IMethodSymbol { AssociatedSymbol: not null } ||
                        member.IsStatic || member.IsAbstract || !HasImplementation(member) ||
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

                foreach (var member in iface.GetMembers()) EmitInterfaceDispatchEdge(type, iface, member, edges, seen, typeArgsJson);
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

        var location = OwnedDeclarationLocation(implementingMember);
        if (location == null)
            return;

        var typeArgumentsJson = GetTypeArgumentsJson(implementedMember.ContainingType as INamedTypeSymbol);
        var edge = context.MakeMayDispatchEdge(sourceId, targetId, location, Provenance.CompilerProved, typeArgumentsJson);
        if (seen.Add(edge))
            edges.Add(edge);
    }

    private void EmitInterfaceDispatchEdge(INamedTypeSymbol type, INamedTypeSymbol iface, ISymbol member,
        List<EdgeRecord> edges, HashSet<EdgeRecord> seen, string? typeArgumentsJson)
    {
        if (member is not IMethodSymbol and not IPropertySymbol and not IEventSymbol ||
            member is IMethodSymbol { AssociatedSymbol: not null })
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
        var location = ResolveMappingLocation(type, iface, member, implMember);
        if (location == null)
            return;

        var edge = context.MakeMayDispatchEdge(ifaceMemberId, implMemberId, location, provenance, typeArgumentsJson);
        if (seen.Add(edge))
            edges.Add(edge);
    }

    private (string? path, int? sl, int? sc, int? el, int? ec)? ResolveMappingLocation(
        INamedTypeSymbol type, INamedTypeSymbol iface, ISymbol member, ISymbol implMember)
    {
        if (SymbolEqualityComparer.Default.Equals(implMember.ContainingType.OriginalDefinition, type.OriginalDefinition))
            return OwnedDeclarationLocation(implMember);

        if (InheritedMappingAlreadyEmitted(type, iface, member, implMember))
            return null;

        return InheritedMappingLocation(type, iface);
    }

    private (string? path, int? sl, int? sc, int? el, int? ec)? OwnedDeclarationLocation(ISymbol symbol)
    {
        var references = ExtractionUtils.DeclaringReferencesOf(symbol)
            .Where(reference => context.ResolveDocumentId(reference.SyntaxTree) != null &&
                                context.IsInScope(reference.SyntaxTree))
            .ToList();
        if (references.Count == 0 && !SymbolEqualityComparer.Default.Equals(symbol, symbol.OriginalDefinition))
        {
            references = ExtractionUtils.DeclaringReferencesOf(symbol.OriginalDefinition)
                .Where(reference => context.ResolveDocumentId(reference.SyntaxTree) != null &&
                                    context.IsInScope(reference.SyntaxTree))
                .ToList();
        }

        if (references.Count == 0)
            return null;

        var selected = context.LocationResolver.PrimaryDeclaration(references);
        if (selected == null)
            return null;

        var node = EdgeLocationResolver.DeclarationNode(symbol, selected.GetSyntax());
        return context.GetLocationInfo(node.GetLocation());
    }

    private static bool InheritedMappingAlreadyEmitted(INamedTypeSymbol type, INamedTypeSymbol iface, ISymbol member, ISymbol implMember)
    {
        if (implMember.ContainingType.TypeKind == TypeKind.Interface)
            return true;

        for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
        {
            var baseDefinition = baseType.OriginalDefinition;
            foreach (var candidateInterface in baseDefinition.AllInterfaces)
            {
                if (!SameInterfaceConstruction(candidateInterface, iface))
                    continue;

                var candidateMember = candidateInterface.GetMembers().FirstOrDefault(candidate =>
                    SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, member.OriginalDefinition));
                if (candidateMember == null)
                    continue;

                var candidateImplementation = baseDefinition.FindImplementationForInterfaceMember(candidateMember);
                if (candidateImplementation != null &&
                    SymbolEqualityComparer.Default.Equals(candidateImplementation.OriginalDefinition, implMember.OriginalDefinition))
                    return true;
            }
        }

        return false;
    }

    private (string? path, int? sl, int? sc, int? el, int? ec)? InheritedMappingLocation(INamedTypeSymbol type, INamedTypeSymbol iface)
    {
        var candidates = new List<SyntaxReference>();
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (context.ResolveDocumentId(reference.SyntaxTree) == null || !context.IsInScope(reference.SyntaxTree))
                continue;
            if (reference.GetSyntax() is not TypeDeclarationSyntax declaration || declaration.BaseList == null)
                continue;

            var model = context.GetOrCreateSemanticModel(reference.SyntaxTree);
            var supplies = declaration.BaseList.Types.Any(entry =>
                model.GetTypeInfo(entry.Type).Type is INamedTypeSymbol bound && SuppliesMapping(bound, iface));
            if (supplies)
                candidates.Add(reference);
        }

        if (candidates.Count == 0)
            return null;

        var selected = context.LocationResolver.PrimaryDeclaration(candidates);
        return selected == null ? null : context.GetLocationInfo(selected.GetSyntax().GetLocation());
    }

    private static bool SuppliesMapping(INamedTypeSymbol bound, INamedTypeSymbol iface)
    {
        if (bound.TypeKind == TypeKind.Interface &&
            (SameInterfaceConstruction(bound, iface) ||
             bound.AllInterfaces.Any(candidate => SameInterfaceConstruction(candidate, iface))))
            return true;

        return bound.AllInterfaces.Any(candidate => SameInterfaceConstruction(candidate, iface));
    }

    private static bool SameInterfaceConstruction(INamedTypeSymbol left, INamedTypeSymbol right)
    {
        if (!SymbolEqualityComparer.Default.Equals(left.OriginalDefinition, right.OriginalDefinition) ||
            left.TypeArguments.Length != right.TypeArguments.Length)
            return false;

        for (var index = 0; index < left.TypeArguments.Length; index++)
            if (!SymbolEqualityComparer.Default.Equals(left.TypeArguments[index], right.TypeArguments[index]))
                return false;

        return true;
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
    ///     return the canonical tuple JSON for its concrete type-argument display strings.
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
        return EdgeMerge.SerializeTypeArguments([args]);
    }
}