using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

public sealed class TestAdapter : IFrameworkAdapter
{
    internal static readonly AsyncLocal<Action<string>?> BodyRootObserver = new();

    private const string AdapterVersion = "test-v6";
    private const string WebApplicationFactoryMetadataName = "Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory`1";
    private const string NUnitOneTimeSetup = "NUnit.Framework.OneTimeSetUpAttribute";
    private const string TUnitBefore = "TUnit.Core.BeforeAttribute";
    private const string TUnitBeforeEvery = "TUnit.Core.BeforeEveryAttribute";

    private static readonly string[] AssemblyInitializeAttributes =
    [
        "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.GlobalTestInitializeAttribute"
    ];

    public string Name => "Test";
    public string Version => AdapterVersion;
    public string Description => "Production-to-test tested-by edges";

    public AdapterExtractionResult Extract(AdapterExtractionContext context)
    {
        var edges = new List<EdgeRecord>();

        if (!IsTestProject(context.Compilation))
            return edges;

        var observer = BodyRootObserver.Value;
        Action<SyntaxNode>? onBodyRoot = observer == null
            ? null
            : node =>
            {
                if (!string.IsNullOrEmpty(node.SyntaxTree.FilePath))
                    observer(PathNormalizer.ToForwardSlash(node.SyntaxTree.FilePath));
            };

        var bodyInputs = context.Inputs with { ScopeDocuments = null, Incompleteness = null };
        var memberCtx = new MemberEdgeExtractionContext(bodyInputs);
        var operationExtractor = new OperationShapeExtractor(memberCtx);
        var targetsByOwner = new Dictionary<string, List<(string Kind, ISymbol Target)>>(StringComparer.Ordinal);
        var factoryDefinition = context.Compilation.GetTypeByMetadataName(WebApplicationFactoryMetadataName);

        IReadOnlyList<(string Kind, ISymbol Target)> GetBodyTargetsForOwner(ISymbol owner, string ownerId)
        {
            if (targetsByOwner.TryGetValue(ownerId, out var existing))
                return existing;

            var list = new List<(string Kind, ISymbol Target)>();
            operationExtractor.VisitBodyTargets(owner, (kind, target) =>
            {
                if (kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Constructs) or
                    nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes) or nameof(EdgeKind.References))
                    list.Add((kind, target));
            }, onBodyRoot);

            targetsByOwner[ownerId] = list;
            return list;
        }

        var types = context.GetAllNamedTypes().ToList();
        var namespaceFixtures = types
            .Where(type => type is { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false, ContainingType: null } &&
                FrameworkTypes.GetAttributesWithInheritance(type).Any(attr =>
                    FrameworkTypes.DerivesFrom(attr.AttributeClass, "NUnit.Framework.SetUpFixtureAttribute")))
            .ToLookup<INamedTypeSymbol, INamespaceSymbol>(type => type.ContainingNamespace, SymbolEqualityComparer.Default);
        var assemblyFixtures = context.Compilation.Assembly.GetAttributes()
            .Where(attr => FrameworkTypes.Is(attr.AttributeClass, "Xunit.AssemblyFixtureAttribute"))
            .Select(ReadAttributeType)
            .OfType<INamedTypeSymbol>()
            .ToList();
        var msTestAssemblySetup = new List<IMethodSymbol>();
        var tUnitAssemblySetup = new List<IMethodSymbol>();
        var tests = new List<(IMethodSymbol Method, TestFramework Frameworks)>();
        var collectionDefinitions = types
            .SelectMany(type => type.GetAttributes()
                .Where(attr => FrameworkTypes.DerivesFrom(attr.AttributeClass, "Xunit.CollectionDefinitionAttribute"))
                .Select(attr => (Name: ReadAttributeName(attr) ?? type.Name, Type: type)))
            .ToLookup(entry => entry.Name, entry => entry.Type, StringComparer.Ordinal);

        foreach (var type in types)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsAbstract: false } method)
                    continue;

                var frameworks = TestFramework.None;
                foreach (var (framework, attributeNames) in TestFrameworks.TestAttributeGroups)
                {
                    if (HasFrameworkAttribute(method, attributeNames))
                        frameworks |= framework;
                }

                if (frameworks != TestFramework.None && IsMethodInScope(method, context))
                    tests.Add((method, frameworks));
                if (HasFrameworkAttribute(method, AssemblyInitializeAttributes))
                    msTestAssemblySetup.Add(method);
                if (method.GetAttributes().Any(attr => TUnitHookScope(attr) == HookScope.Assembly))
                    tUnitAssemblySetup.Add(method);
            }
        }

        foreach (var (method, frameworks) in tests)
        {
            if (context.MakeSymbolId(method) is not { } testMethodId)
                continue;

            CollectTestedByForMethod(
                method,
                frameworks,
                testMethodId,
                context.LocationResolver.Resolve(method),
                collectionDefinitions,
                namespaceFixtures,
                assemblyFixtures,
                msTestAssemblySetup,
                tUnitAssemblySetup,
                GetBodyTargetsForOwner,
                factoryDefinition,
                context,
                edges);
        }

        return edges;
    }

    private static bool IsTestProject(Compilation compilation)
    {
        return TestFrameworks.IsTestProjectReferenceSet(compilation.ReferencedAssemblyNames.Select(r => r.Name));
    }

    private static bool IsSetupMethod(IMethodSymbol method)
    {
        if (method.MethodKind != MethodKind.Ordinary || method.IsAbstract)
            return false;

        return HasFrameworkAttribute(method, TestFrameworks.SetupAttributeMetadataNames) ||
               method.GetAttributes().Any(attr => TUnitHookScope(attr) == HookScope.Class);
    }

    private enum HookScope
    {
        None,
        Class,
        Assembly
    }

    private static HookScope TUnitHookScope(AttributeData attribute)
    {
        var isBeforeEvery = FrameworkTypes.DerivesFrom(attribute.AttributeClass, TUnitBeforeEvery);
        if (!isBeforeEvery && !FrameworkTypes.DerivesFrom(attribute.AttributeClass, TUnitBefore))
            return HookScope.None;

        if (attribute.ConstructorArguments is not
            [{ Kind: TypedConstantKind.Enum, Type: INamedTypeSymbol hookType, Value: { } value }, ..] ||
            !FrameworkTypes.Is(hookType, "TUnit.Core.HookType"))
            return HookScope.None;

        var name = hookType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, value))?.Name;
        return name switch
        {
            "Assembly" => HookScope.Assembly,
            "TestSession" when !isBeforeEvery => HookScope.Assembly,
            "Test" or "Class" => isBeforeEvery ? HookScope.Assembly : HookScope.Class,
            _ => HookScope.None
        };
    }

    private static bool HasFrameworkAttribute(IMethodSymbol method, string[] metadataNames)
    {
        foreach (var attr in method.GetAttributes())
        {
            if (attr.AttributeClass == null)
                continue;

            foreach (var metadataName in metadataNames)
            {
                if (FrameworkTypes.DerivesFrom(attr.AttributeClass, metadataName))
                    return true;
            }
        }

        return false;
    }

    private static bool IsMethodInScope(IMethodSymbol method, AdapterExtractionContext context)
    {
        foreach (var syntaxRef in ExtractionUtils.DeclaringReferencesOf(method))
        {
            if (syntaxRef.GetSyntax() is MethodDeclarationSyntax methodSyntax &&
                context.IsInScope(methodSyntax.SyntaxTree))
                return true;
        }

        return false;
    }

    private static bool IsInTestAssembly(ISymbol symbol, string testAssemblyIdentity)
    {
        var assembly = symbol.ContainingAssembly;
        return assembly != null && assembly.Identity.GetDisplayName() == testAssemblyIdentity;
    }

    private static IEnumerable<(INamedTypeSymbol Provider, string? Member)> DataSourcesFor(IMethodSymbol method)
    {
        foreach (var attr in FrameworkTypes.GetAttributesWithInheritance(method))
        {
            var attrType = attr.AttributeClass;
            if (FrameworkTypes.DerivesFrom(attrType, "Xunit.ClassDataAttribute") ||
                FrameworkTypes.DerivesFrom(attrType, "Xunit.ClassDataAttribute`1"))
            {
                if (ReadAttributeType(attr) is { } provider)
                    yield return (provider, null);
                continue;
            }

            var nunitSource = FrameworkTypes.DerivesFrom(attrType, "NUnit.Framework.TestCaseSourceAttribute");
            if (nunitSource || FrameworkTypes.DerivesFrom(attrType, "Xunit.MemberDataAttribute") ||
                FrameworkTypes.DerivesFrom(attrType, "Microsoft.VisualStudio.TestTools.UnitTesting.DynamicDataAttribute"))
            {
                var provider = ReadAttributeType(attr);
                if (ReadAttributeName(attr) is { } name)
                    yield return (provider ?? method.ContainingType, name);
                else if (nunitSource && provider != null)
                    yield return (provider, null);
            }
        }
    }

    private static INamedTypeSymbol? ReadAttributeType(AttributeData attr)
    {
        foreach (var argument in attr.NamedArguments)
        {
            if (argument.Key == "MemberType" && argument.Value.Value is INamedTypeSymbol memberType)
                return memberType;
        }

        foreach (var argument in attr.ConstructorArguments)
        {
            if (argument.Kind == TypedConstantKind.Type && argument.Value is INamedTypeSymbol provider)
                return provider;
        }

        return attr.AttributeClass?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
    }

    private static string? ReadAttributeName(AttributeData attr)
    {
        foreach (var argument in attr.ConstructorArguments)
        {
            if (argument.Kind == TypedConstantKind.Primitive && argument.Value is string name)
                return name;
        }

        return null;
    }

    private static IEnumerable<INamedTypeSymbol> FixturesFor(
        INamedTypeSymbol testType, ILookup<string, INamedTypeSymbol> collectionDefinitions)
    {
        foreach (var fixture in FixtureTypes(testType, "Xunit.IClassFixture`1"))
            yield return fixture;

        foreach (var attr in FrameworkTypes.GetAttributesWithInheritance(testType))
        {
            if (!FrameworkTypes.DerivesFrom(attr.AttributeClass, "Xunit.CollectionAttribute") &&
                !FrameworkTypes.DerivesFrom(attr.AttributeClass, "Xunit.CollectionAttribute`1"))
                continue;

            IEnumerable<INamedTypeSymbol> collections = ReadAttributeType(attr) is { } type
                ? [type]
                : ReadAttributeName(attr) is { } name ? collectionDefinitions[name] : [];
            foreach (var collection in collections)
            foreach (var fixture in FixtureTypes(collection, "Xunit.ICollectionFixture`1"))
                yield return fixture;
        }
    }

    /// <summary>
    ///     The entry point that <paramref name="type" /> starts when it is, or derives from,
    ///     <c>WebApplicationFactory&lt;TEntryPoint&gt;</c> (T10). The walk crosses assembly boundaries.
    /// </summary>
    private static INamedTypeSymbol? StartedEntryPoint(INamedTypeSymbol? type, INamedTypeSymbol? factoryDefinition)
    {
        if (factoryDefinition == null)
            return null;

        for (var current = type; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, factoryDefinition))
                return current.TypeArguments is [INamedTypeSymbol entryPoint] ? entryPoint.OriginalDefinition : null;
        }

        return null;
    }

    private static IEnumerable<INamedTypeSymbol> FixtureTypes(INamedTypeSymbol owner, string interfaceName)
    {
        foreach (var iface in owner.AllInterfaces)
        {
            if (FrameworkTypes.Is(iface, interfaceName) && iface.TypeArguments is [INamedTypeSymbol fixture])
                yield return fixture;
        }
    }

    private static void CollectTestedByForMethod(
        IMethodSymbol testMethod,
        TestFramework frameworks,
        string testMethodId,
        (string? path, int? sl, int? sc, int? el, int? ec) location,
        ILookup<string, INamedTypeSymbol> collectionDefinitions,
        ILookup<INamespaceSymbol, INamedTypeSymbol> namespaceFixtures,
        IReadOnlyList<INamedTypeSymbol> assemblyFixtures,
        IReadOnlyList<IMethodSymbol> msTestAssemblySetup,
        IReadOnlyList<IMethodSymbol> tUnitAssemblySetup,
        Func<ISymbol, string, IReadOnlyList<(string Kind, ISymbol Target)>> getBodyTargetsForOwner,
        INamedTypeSymbol? factoryDefinition,
        AdapterExtractionContext context,
        List<EdgeRecord> edges)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(ISymbol Symbol, bool ExpandAccessors)>();
        var accessorsExpanded = new HashSet<string>(StringComparer.Ordinal);
        var emittedProductionIds = new HashSet<string>(StringComparer.Ordinal);
        var setupDependencies = new HashSet<string>(StringComparer.Ordinal);

        void RecordSetupDependency(ISymbol symbol)
        {
            // Reflected setup has no call site. Give the reverse document closure a path
            // from a setup or data provider edit to the test document.
            if (IsInTestAssembly(symbol, context.AssemblyIdentity) &&
                context.MakeSymbolId(symbol) is { } id && setupDependencies.Add(id))
            {
                edges.Add(context.MakeEdge(testMethodId, id, nameof(EdgeKind.References),
                    Provenance.FrameworkDerived, AdapterVersion, location));
            }
        }

        void EmitTestedBy(INamedTypeSymbol productionType)
        {
            if (IsInTestAssembly(productionType, context.AssemblyIdentity) || !context.IsSolutionSymbol(productionType))
                return;

            var productionId = context.MakeSymbolId(productionType);
            if (productionId != null && emittedProductionIds.Add(productionId))
            {
                edges.Add(context.MakeEdge(productionId, testMethodId,
                    nameof(EdgeKind.TestedBy), Provenance.FrameworkDerived, AdapterVersion, location));
            }
        }

        // A test that starts the app through WebApplicationFactory<TEntryPoint> reaches TEntryPoint.
        // Code that the app runs behind HTTP stays unlinked (declared boundary http_pipeline_tests).
        void EmitStartedEntryPoint(INamedTypeSymbol? reachedType)
        {
            if (StartedEntryPoint(reachedType, factoryDefinition) is { } entryPoint)
                EmitTestedBy(entryPoint);
        }

        void EnqueueSymbol(ISymbol? symbol, bool expandAccessors = true)
        {
            if (symbol == null)
                return;

            var id = context.MakeSymbolId(symbol);
            if (id == null)
                return;

            var needBody = visited.Add(id);
            var needAccessors = expandAccessors && symbol is IPropertySymbol or IEventSymbol && accessorsExpanded.Add(id);
            if (needBody || needAccessors)
                queue.Enqueue((symbol, needAccessors));
        }

        void EnqueueInstanceInitializers(INamedTypeSymbol startType)
        {
            for (var cur = startType; cur != null && IsInTestAssembly(cur, context.AssemblyIdentity); cur = cur.BaseType)
            {
                foreach (var member in cur.GetMembers())
                {
                    if (member is (IFieldSymbol or IPropertySymbol) && !member.IsStatic)
                        EnqueueSymbol(member, expandAccessors: false);
                }
            }
        }

        void EnqueueSetup(INamedTypeSymbol startType, Func<IMethodSymbol, bool>? isSetupMethod = null,
            bool includeXunitInitialization = true)
        {
            for (var cur = startType; cur != null && IsInTestAssembly(cur, context.AssemblyIdentity); cur = cur.BaseType)
            {
                foreach (var member in cur.GetMembers())
                {
                    switch (member)
                    {
                        case IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: false, IsStatic: false }:
                            EnqueueSymbol(member);
                            break;
                        case IMethodSymbol m when isSetupMethod?.Invoke(m) == true:
                            EnqueueSymbol(m);
                            break;
                        case IFieldSymbol or IPropertySymbol when !member.IsStatic:
                            EnqueueSymbol(member, expandAccessors: false);
                            break;
                    }
                }

                if (includeXunitInitialization)
                    EnqueueInterfaceMethods(cur, "InitializeAsync", "Xunit.IAsyncLifetime");
            }
        }

        void EnqueueInterfaceMethods(INamedTypeSymbol type, string name, string interfaceName)
        {
            foreach (var iface in type.AllInterfaces.Where(i => FrameworkTypes.Is(i, interfaceName)))
            foreach (var member in iface.GetMembers(name))
                EnqueueSymbol(type.FindImplementationForInterfaceMember(member));
        }

        EnqueueSymbol(testMethod);
        var testType = testMethod.ContainingType;
        EnqueueSetup(testType, IsSetupMethod);

        if (frameworks.HasFlag(TestFramework.NUnit))
        {
            for (var ns = testType.ContainingNamespace; ns != null; ns = ns.ContainingNamespace)
            {
                foreach (var fixture in namespaceFixtures[ns])
                {
                    RecordSetupDependency(fixture);
                    EnqueueSetup(fixture, method => method.MethodKind == MethodKind.Ordinary && !method.IsAbstract &&
                        method.GetAttributes().Any(attr => FrameworkTypes.DerivesFrom(attr.AttributeClass, NUnitOneTimeSetup)),
                        includeXunitInitialization: false);
                }
            }
        }

        if (frameworks.HasFlag(TestFramework.MSTest))
            EnqueueAssemblySetup(msTestAssemblySetup);
        if (frameworks.HasFlag(TestFramework.TUnit))
            EnqueueAssemblySetup(tUnitAssemblySetup);

        if (frameworks.HasFlag(TestFramework.Xunit))
        {
            foreach (var fixture in FixturesFor(testType, collectionDefinitions).Concat(assemblyFixtures))
            {
                EmitStartedEntryPoint(fixture);
                RecordSetupDependency(fixture);
                EnqueueSetup(fixture);
            }
        }

        void EnqueueAssemblySetup(IReadOnlyList<IMethodSymbol> hooks)
        {
            foreach (var hook in hooks)
            {
                RecordSetupDependency(hook);
                EnqueueSymbol(hook);
            }
        }

        foreach (var (provider, memberName) in DataSourcesFor(testMethod))
        {
            if (!IsInTestAssembly(provider, context.AssemblyIdentity))
                continue;

            if (memberName != null)
            {
                for (var current = provider; current != null && IsInTestAssembly(current, context.AssemblyIdentity); current = current.BaseType)
                {
                    foreach (var member in current.GetMembers(memberName).Where(m => m.IsStatic))
                    {
                        RecordSetupDependency(member);
                        EnqueueSymbol(member);
                    }
                }
            }
            else
            {
                RecordSetupDependency(provider);
                EnqueueSetup(provider);
                EnqueueInterfaceMethods(provider, "GetEnumerator", "System.Collections.IEnumerable");
                EnqueueInterfaceMethods(provider, "GetEnumerator", "System.Collections.Generic.IEnumerable`1");
                EnqueueInterfaceMethods(provider, "GetAsyncEnumerator", "System.Collections.Generic.IAsyncEnumerable`1");
            }
        }

        while (queue.Count > 0)
        {
            var (current, expandAccessors) = queue.Dequeue();
            var currentId = context.MakeSymbolId(current);

            if (currentId != null)
            {
                foreach (var (kind, targetSymbol) in getBodyTargetsForOwner(current, currentId))
                {
                    var reachedType = targetSymbol switch
                    {
                        INamespaceSymbol or ITypeParameterSymbol => null,
                        INamedTypeSymbol named => named,
                        _ => targetSymbol.ContainingType
                    };
                    EmitStartedEntryPoint(reachedType);

                    if (IsInTestAssembly(targetSymbol, context.AssemblyIdentity))
                    {
                        EnqueueSymbol(targetSymbol.OriginalDefinition);
                        if (kind == nameof(EdgeKind.Constructs) && targetSymbol is INamedTypeSymbol constructedType)
                            EnqueueInstanceInitializers(constructedType);
                    }
                    else if (reachedType != null)
                    {
                        EmitTestedBy(reachedType.OriginalDefinition);
                    }
                }
            }

            if (expandAccessors)
            {
                switch (current)
                {
                    case IPropertySymbol prop:
                        EnqueueSymbol(prop.GetMethod);
                        EnqueueSymbol(prop.SetMethod);
                        break;
                    case IEventSymbol ev:
                        EnqueueSymbol(ev.AddMethod);
                        EnqueueSymbol(ev.RemoveMethod);
                        break;
                }
            }
        }
    }
}
