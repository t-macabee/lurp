using Microsoft.CodeAnalysis;
using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SymKind = Lurp.Storage.IndexedSymbolKind;

namespace Lurp.Workspace;

internal sealed partial class SymbolDeclarationExtractor(SymbolExtractionContext context)
{
    // Computed once per compilation. GetEntryPoint returns the Main method (explicit or the
    // compiler-synthesized top-level-statements form) for an executable project, null for a
    // library. Neither form sets IsImplicitlyDeclared and both carry an ordinary-looking
    // docCommentId (e.g. top-level statements: "M:Program.{Main}$(System.String[])", containing
    // type "T:Program" — structurally indistinguishable from a hand-written Program.Main), so
    // identity comparison against this cached symbol is the only reliable way to recognize it;
    // name/pattern matching on the FQN is not (observed FQN rendering already differs across
    // SDKs: "Program.<top-level-statements-entry-point>" vs. an invalid-code fallback like
    // "<invalid-global-code>" when the source has unrelated syntax errors).
    private readonly IMethodSymbol? _entryPointMethod = context.Compilation.GetEntryPoint(CancellationToken.None);

    // B24/B3: a C# 14 extension block property is declared on the marker type (the nested
    // extension type), and its accessors there carry an AssociatedExtensionImplementation that
    // names the real accessor on the outer static class. The implementation accessor is an ordinary
    // method there, with no MethodKind and no AssociatedSymbol of its own, so this map (implementation
    // accessor -> block accessor) is how its metadata gets its accessor_kind and associated_symbol.
    // Built once per ExtractAll.
    private readonly Dictionary<IMethodSymbol, IMethodSymbol> _extensionImplementationAccessors = new(SymbolEqualityComparer.Default);

    // B62: every implementation of a block member (methods, static members and accessors).
    // Roslyn marks these implicit, but they are user code, so BuildMetadataJson does not
    // write is_implicitly_declared for them.
    private readonly HashSet<IMethodSymbol> _extensionImplementations = new(SymbolEqualityComparer.Default);

    // D48: members declared in the compilation that implement (implicitly or explicitly)
    // a member of an interface declared outside the indexed snapshot. Built once per ExtractAll
    // across every named type in the compilation so full and incremental runs write the same metadata.
    private readonly HashSet<ISymbol> _externalInterfaceImplementations = new(SymbolEqualityComparer.Default);

    // Per-document cache for DeriveGeneratorIdentity so a generated file with many symbols
    // is scanned once per extraction pass.
    private readonly Dictionary<DocumentId, string?> _generatorIdentities = new();

    // One UTF-8 offset map per syntax tree for one extraction pass, so the spans of every
    // declaration in a tree share one scan of its text.
    private readonly Dictionary<SyntaxTree, Utf8OffsetMap> _offsetMaps = new(ReferenceEqualityComparer.Instance);

    private static readonly SymbolDisplayFormat SignatureFormat = new(
        SymbolDisplayGlobalNamespaceStyle.Omitted,
        SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints,
        SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType |
        SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
    );

    private static readonly SearchValues<char> AutoGenToolTerminators = SearchValues.Create("/\n\r><");

    [GeneratedRegex(@"\bGeneratedCode\s*\(\s*""([^""]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedCodeToolPattern();

    internal List<SymbolDeclaration> ExtractAll()
    {
        var results = new List<SymbolDeclaration>();

        BuildExtensionImplementationMaps();
        BuildExternalInterfaceImplementations();

        foreach (var typeSymbol in ExtractionUtils.GetNamespaceTypeMembers(context.Compilation.Assembly.GlobalNamespace)) ExtractTypeDeclarations(typeSymbol, results);

        return results;
    }

    private void BuildExternalInterfaceImplementations()
    {
        foreach (var typeSymbol in ExtractionUtils.GetAllNamedTypes(context.Compilation.Assembly.GlobalNamespace))
        {
            foreach (var iface in typeSymbol.AllInterfaces)
            {
                if (!context.IsOutsideSolution(iface.OriginalDefinition))
                    continue;

                foreach (var member in iface.GetMembers())
                {
                    var implementation = typeSymbol.FindImplementationForInterfaceMember(member);
                    if (implementation != null && !ExtractionUtils.IsOutsideCompilation(implementation.OriginalDefinition, context.Compilation))
                        _externalInterfaceImplementations.Add(implementation.OriginalDefinition);
                }
            }
        }
    }

    private void BuildExtensionImplementationMaps()
    {
        foreach (var typeSymbol in ExtractionUtils.GetAllNamedTypes(context.Compilation.Assembly.GlobalNamespace))
        {
            if (!typeSymbol.IsExtension)
                continue;

            foreach (var member in typeSymbol.GetMembers())
            {
                if (member is IMethodSymbol { AssociatedExtensionImplementation: IMethodSymbol methodImplementation })
                    _extensionImplementations.Add(methodImplementation);

                if (member is not IPropertySymbol property)
                    continue;

                foreach (var accessor in new[] { property.GetMethod, property.SetMethod })
                {
                    if (accessor == null)
                        continue;

                    if (accessor.AssociatedExtensionImplementation is IMethodSymbol implementation)
                    {
                        _extensionImplementationAccessors[implementation] = accessor;
                    }
                }
            }
        }
    }

    private void ExtractTypeDeclarations(INamedTypeSymbol typeSymbol, List<SymbolDeclaration> results)
    {
        AddSymbolDeclarations(typeSymbol, results);

        foreach (var nestedType in typeSymbol.GetTypeMembers()) ExtractTypeDeclarations(nestedType, results);

        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is INamedTypeSymbol)
                continue;

            // B3 step 2a: a C# 14 extension block declares a block member and its
            // implementation on the outer static class. Only the implementation is
            // canonical, so the block method symbol is not declared.
            if (member is IMethodSymbol { ContainingType.IsExtension: true })
                continue;

            AddSymbolDeclarations(member, results);
        }
    }

    private void AddSymbolDeclarations(ISymbol symbol, List<SymbolDeclaration> results)
    {
        // A partial type has all its parts on one symbol. A partial member has a symbol per
        // part, and the members of a type list only the defining one.
        var declaringReferences = ExtractionUtils.DeclaringReferencesOf(symbol).ToList();

        // A symbol with no in-scope declaration writes nothing, so its ID, name and metadata are not built.
        List<(SyntaxReference Reference, DocumentId DocumentId, DocumentVersionId VersionId)>? inScope = null;
        foreach (var syntaxRef in declaringReferences)
        {
            var syntaxTree = syntaxRef.SyntaxTree;
            if (!context.IsInScope(syntaxTree))
                continue;

            var documentId = context.ResolveDocumentId(syntaxTree);
            if (documentId == null)
                continue;

            if (!context.DocumentVersions.TryGetValue(documentId.Value, out var versionId))
                continue;

            if (!context.DocumentContents.TryGetValue(documentId.Value, out var contentInfo))
                continue;

            DeclarationSpanComputer.RequireUtf8(contentInfo.Encoding, documentId.Value.RelativePath);
            (inScope ??= []).Add((syntaxRef, documentId.Value, versionId));
        }

        if (inScope == null)
            return;

        var docCommentId = SymbolIdFactory.GetDocCommentId(symbol, context.LocationResolver.DocumentIds);
        if (docCommentId == null)
            return;

        var fqn = BuildFullyQualifiedName(symbol);
        var kind = MapKind(symbol);
        var metadataJson = BuildMetadataJson(symbol);

        var symbolId = new SymbolId(docCommentId, context.AssemblyIdentity, fqn);
        var isPartial = declaringReferences.Count > 1;

        foreach (var (syntaxRef, documentId, versionId) in inScope)
        {
            var syntaxTree = syntaxRef.SyntaxTree;
            var (fullSpan, signatureSpan, bodySpan, nameSpan) = DeclarationSpanComputer.ComputeSpans(
                EdgeLocationResolver.DeclarationNode(symbol, syntaxRef.GetSyntax()), OffsetMapFor(syntaxTree));

            var isGenerated = context.GeneratedDocuments.Contains(documentId);
            var generatorIdentity = context.GetGeneratorIdentity(syntaxTree);
            if (isGenerated && generatorIdentity == null)
            {
                if (!_generatorIdentities.TryGetValue(documentId, out generatorIdentity))
                {
                    generatorIdentity = DeriveGeneratorIdentity(syntaxTree, syntaxTree.GetText().ToString());
                    _generatorIdentities[documentId] = generatorIdentity;
                }
            }

            results.Add(new SymbolDeclaration
            {
                SymbolId = symbolId,
                Kind = kind,
                DocumentVersionId = versionId.ToString(),
                FullSpan = fullSpan,
                SignatureSpan = signatureSpan,
                BodySpan = bodySpan,
                NameSpan = nameSpan,
                IsPartial = isPartial,
                MetadataJson = metadataJson,
                IsGenerated = isGenerated,
                GeneratorIdentity = generatorIdentity
            });
        }
    }

    private Utf8OffsetMap OffsetMapFor(SyntaxTree syntaxTree)
    {
        if (!_offsetMaps.TryGetValue(syntaxTree, out var map))
        {
            map = Utf8OffsetMap.Create(syntaxTree.GetText());
            _offsetMaps[syntaxTree] = map;
        }

        return map;
    }

    private static string BuildFullyQualifiedName(ISymbol symbol)
    {
        var name = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (symbol is INamedTypeSymbol || symbol.ContainingType == null)
            return name;

        var typeFqn = symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return $"{typeFqn}.{name}";
    }

    private static SymKind MapKind(ISymbol symbol)
    {
        return symbol.Kind switch
        {
            SymbolKind.Namespace => SymKind.Namespace,
            SymbolKind.NamedType => SymKind.Type,
            SymbolKind.Method => SymKind.Method,
            SymbolKind.Property => SymKind.Property,
            SymbolKind.Field => SymKind.Field,
            SymbolKind.Event => SymKind.Event,
            _ => SymKind.Unknown
        };
    }

    private string? BuildMetadataJson(ISymbol symbol)
    {
        var metadata = new Dictionary<string, object?>();

        // B62: the implementation of a block member is user code. Roslyn marks it implicit only because
        // the compiler emits it on the outer class, so it is not written as implicitly declared.
        if (symbol.IsImplicitlyDeclared && !(symbol is IMethodSymbol implementation && _extensionImplementations.Contains(implementation)))
            metadata[SymbolMetadataKeys.IsImplicitlyDeclared] = true;

        switch (symbol)
        {
            case IMethodSymbol method:
                metadata[SymbolMetadataKeys.ReturnType] = method.ReturnType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                metadata[SymbolMetadataKeys.IsAbstract] = method.IsAbstract;
                metadata[SymbolMetadataKeys.IsVirtual] = method.IsVirtual;
                metadata[SymbolMetadataKeys.IsOverride] = method.IsOverride;
                metadata[SymbolMetadataKeys.IsStatic] = method.IsStatic;
                metadata[SymbolMetadataKeys.IsAsync] = method.IsAsync;
                metadata[SymbolMetadataKeys.Accessibility] = method.DeclaredAccessibility.ToString();
                metadata[SymbolMetadataKeys.EffectiveAccessibility] = ComputeEffectiveAccessibility(method).ToString();
                metadata[SymbolMetadataKeys.Arity] = method.Arity;
                metadata[SymbolMetadataKeys.IsExtensionMethod] = method.IsExtensionMethod;
                metadata[SymbolMetadataKeys.Signature] = method.ToDisplayString(SignatureFormat);
                if (_entryPointMethod != null && SymbolEqualityComparer.Default.Equals(method, _entryPointMethod))
                    metadata[SymbolMetadataKeys.IsEntryPoint] = true;
                if (method.MethodKind == MethodKind.StaticConstructor)
                    metadata[SymbolMetadataKeys.IsStaticConstructor] = true;
                if (method.MethodKind == MethodKind.Destructor)
                    metadata[SymbolMetadataKeys.IsDestructor] = true;
                // B24: an implementation accessor takes its kind and its property from the block accessor.
                var blockAccessor = _extensionImplementationAccessors.GetValueOrDefault(method);
                var accessorKind = AccessorKindOf(blockAccessor ?? method);
                if (accessorKind != null)
                {
                    metadata[SymbolMetadataKeys.AccessorKind] = accessorKind;
                    var associatedSymbol = blockAccessor?.AssociatedSymbol ?? method.AssociatedSymbol;
                    var associatedId = associatedSymbol == null
                        ? null
                        : SymbolIdFactory.GetDocCommentId(associatedSymbol, context.LocationResolver.DocumentIds);
                    if (associatedId != null)
                        metadata[SymbolMetadataKeys.AssociatedSymbol] = associatedId;
                }
                if (ImplementsExternalMember(method))
                    metadata[SymbolMetadataKeys.ImplementsExternalMember] = true;
                break;
            case INamedTypeSymbol type:
                metadata[SymbolMetadataKeys.TypeKind] = type.TypeKind.ToString();
                metadata[SymbolMetadataKeys.IsAbstract] = type.IsAbstract;
                metadata[SymbolMetadataKeys.IsStatic] = type.IsStatic;
                metadata[SymbolMetadataKeys.IsRecord] = type.IsRecord;
                metadata[SymbolMetadataKeys.Accessibility] = type.DeclaredAccessibility.ToString();
                metadata[SymbolMetadataKeys.EffectiveAccessibility] = ComputeEffectiveAccessibility(type).ToString();
                metadata[SymbolMetadataKeys.Arity] = type.Arity;
                metadata[SymbolMetadataKeys.BaseType] = type.TypeKind == TypeKind.Interface || type.BaseType == null
                    ? null
                    : type.BaseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                metadata[SymbolMetadataKeys.Interfaces] = type.Interfaces
                    .Select(i => i.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToList();
                if (type.AllInterfaces.Any(IsISerializable))
                    metadata[SymbolMetadataKeys.ImplementsISerializable] = true;
                if (type.IsExtension)
                    metadata[SymbolMetadataKeys.IsExtensionBlock] = true;
                if (_entryPointMethod?.ContainingType != null && SymbolEqualityComparer.Default.Equals(type, _entryPointMethod.ContainingType))
                    metadata[SymbolMetadataKeys.ContainsEntryPoint] = true;
                break;
            case IPropertySymbol prop:
                metadata[SymbolMetadataKeys.ReturnType] = prop.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                metadata[SymbolMetadataKeys.IsAbstract] = prop.IsAbstract;
                metadata[SymbolMetadataKeys.IsVirtual] = prop.IsVirtual;
                metadata[SymbolMetadataKeys.IsOverride] = prop.IsOverride;
                metadata[SymbolMetadataKeys.IsStatic] = prop.IsStatic;
                metadata[SymbolMetadataKeys.IsReadOnly] = prop.IsReadOnly;
                metadata[SymbolMetadataKeys.IsWriteOnly] = prop.IsWriteOnly;
                metadata[SymbolMetadataKeys.Accessibility] = prop.DeclaredAccessibility.ToString();
                metadata[SymbolMetadataKeys.EffectiveAccessibility] = ComputeEffectiveAccessibility(prop).ToString();
                metadata[SymbolMetadataKeys.Signature] = prop.ToDisplayString(SignatureFormat);
                if (ImplementsExternalMember(prop))
                    metadata[SymbolMetadataKeys.ImplementsExternalMember] = true;
                break;
            case IFieldSymbol field:
                metadata[SymbolMetadataKeys.ReturnType] = field.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                metadata[SymbolMetadataKeys.IsStatic] = field.IsStatic;
                metadata[SymbolMetadataKeys.IsReadOnly] = field.IsReadOnly;
                metadata[SymbolMetadataKeys.IsConst] = field.IsConst;
                if (field.IsConst && field.HasConstantValue)
                    metadata[SymbolMetadataKeys.ConstantValue] = field.ConstantValue switch
                    {
                        float f when !float.IsFinite(f) => f.ToString(CultureInfo.InvariantCulture),
                        double d when !double.IsFinite(d) => d.ToString(CultureInfo.InvariantCulture),
                        var value => value
                    };
                metadata[SymbolMetadataKeys.IsVolatile] = field.IsVolatile;
                metadata[SymbolMetadataKeys.Accessibility] = field.DeclaredAccessibility.ToString();
                metadata[SymbolMetadataKeys.EffectiveAccessibility] = ComputeEffectiveAccessibility(field).ToString();
                break;
            case IEventSymbol evt:
                metadata[SymbolMetadataKeys.ReturnType] = evt.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                metadata[SymbolMetadataKeys.IsAbstract] = evt.IsAbstract;
                metadata[SymbolMetadataKeys.IsVirtual] = evt.IsVirtual;
                metadata[SymbolMetadataKeys.IsOverride] = evt.IsOverride;
                metadata[SymbolMetadataKeys.IsStatic] = evt.IsStatic;
                metadata[SymbolMetadataKeys.Accessibility] = evt.DeclaredAccessibility.ToString();
                metadata[SymbolMetadataKeys.EffectiveAccessibility] = ComputeEffectiveAccessibility(evt).ToString();
                metadata[SymbolMetadataKeys.Signature] = evt.ToDisplayString(SignatureFormat);
                if (ImplementsExternalMember(evt))
                    metadata[SymbolMetadataKeys.ImplementsExternalMember] = true;
                break;
        }

        var attrs = symbol.GetAttributes()
            .Select(AttributeFormatter.FormatAttribute)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        if (attrs.Count > 0)
            metadata[SymbolMetadataKeys.Attributes] = attrs;

        return metadata.Count > 0
            ? JsonSerializer.Serialize(metadata)
            : null;
    }

    /// <summary>
    ///     D168.4 / C# §7.5.3: the meet of a symbol's declared accessibility with the declared
    ///     accessibility of every containing type up the chain.
    /// </summary>
    private static Accessibility ComputeEffectiveAccessibility(ISymbol symbol)
    {
        var effective = symbol.DeclaredAccessibility;
        for (var container = symbol.ContainingType; container != null; container = container.ContainingType)
            effective = MeetAccessibility(effective, container.DeclaredAccessibility);
        return effective;
    }

    private static Accessibility MeetAccessibility(Accessibility a, Accessibility b)
    {
        if (a == b) return a;
        if (a == Accessibility.Private || b == Accessibility.Private) return Accessibility.Private;
        if (a == Accessibility.NotApplicable) return b;
        if (b == Accessibility.NotApplicable) return a;
        if (a == Accessibility.Public) return b;
        if (b == Accessibility.Public) return a;
        if (a == Accessibility.ProtectedAndInternal || b == Accessibility.ProtectedAndInternal) return Accessibility.ProtectedAndInternal;
        if (a == Accessibility.ProtectedOrInternal) return b;
        if (b == Accessibility.ProtectedOrInternal) return a;
        // Remaining pair: Internal and Protected.
        return Accessibility.ProtectedAndInternal;
    }

    private static string? AccessorKindOf(IMethodSymbol method)
    {
        return method.MethodKind switch
        {
            MethodKind.PropertyGet => "get",
            MethodKind.PropertySet => method.IsInitOnly ? "init" : "set",
            MethodKind.EventAdd => "add",
            MethodKind.EventRemove => "remove",
            MethodKind.EventRaise => "raise",
            _ => null
        };
    }

    private static bool IsISerializable(INamedTypeSymbol type) =>
        type.Name == "ISerializable" &&
        type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Runtime.Serialization.ISerializable";

    private bool ImplementsExternalMember(ISymbol member)
    {
        if (_externalInterfaceImplementations.Contains(member.OriginalDefinition))
            return true;

        IEnumerable<ISymbol> implementations = member switch
        {
            IMethodSymbol method => method.ExplicitInterfaceImplementations.AsEnumerable(),
            IPropertySymbol property => property.ExplicitInterfaceImplementations.AsEnumerable(),
            IEventSymbol @event => @event.ExplicitInterfaceImplementations.AsEnumerable(),
            _ => throw new ArgumentOutOfRangeException(nameof(member), member.Kind,
                "Only a method, property or event can implement an interface member.")
        };

        foreach (var implemented in implementations)
        {
            if (context.IsOutsideSolution(implemented))
                return true;
        }

        for (var overridden = ExtractionUtils.OverriddenMember(member);
             overridden != null;
             overridden = ExtractionUtils.OverriddenMember(overridden))
        {
            if (context.IsOutsideSolution(overridden))
                return true;
        }

        return false;
    }

    private static string? DeriveGeneratorIdentity(SyntaxTree syntaxTree, string sourceText)
    {
        if (sourceText.Length == 0)
            return null;

        // Match GeneratedCode(...) tolerating a namespace-qualified attribute
        // (e.g. [System.CodeDom.Compiler.GeneratedCode(...)]) and arbitrary
        // whitespace around the parenthesis/argument. \b anchors on a word
        // boundary so a type merely ending in "GeneratedCode" is not matched,
        // and the first double-quoted argument is captured as the tool name.
        var generatedCodeMatch = GeneratedCodeToolPattern().Match(sourceText);
        if (generatedCodeMatch.Success)
        {
            var toolName = generatedCodeMatch.Groups[1].Value;
            if (!string.IsNullOrEmpty(toolName))
                return toolName;
        }

        // Use the same ordinal leading-comment match (with no byte cap, matching
        // both <auto-generated and <autogenerated) as GeneratedCode.
        var tail = GeneratedCode.TryGetAutoGeneratedCommentTail(syntaxTree.GetRoot().GetLeadingTrivia());
        if (tail == null)
            return null;

        var span = tail.AsSpan().TrimStart(" \t");
        if (span.StartsWith("/>", StringComparison.Ordinal))
            span = span[2..];
        else if (span.StartsWith(">", StringComparison.Ordinal))
            span = span[1..];

        var afterTag = span.TrimStart(" \t");
        var end = afterTag.IndexOfAny(AutoGenToolTerminators);
        var toolSpan = (end >= 0 ? afterTag[..end] : afterTag).Trim();
        if (!toolSpan.IsEmpty)
            return toolSpan.ToString();

        return "auto-generated-header";
    }
}
