using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

public sealed class TestAdapter : IFrameworkAdapter
{
    internal static readonly AsyncLocal<Action<string>?> BodyRootObserver = new();
    internal static readonly AsyncLocal<Action<string>?> BodyRootCacheHitObserver = new();

    private const string AdapterVersion = "test-v7";
    private const string WebApplicationFactoryMetadataName = "Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory`1";
    private static readonly string[] NUnitOneTimeSetupAttributes = [TestFrameworks.NUnitOneTimeSetup];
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

    internal static void NotifyBodyRoot(SyntaxNode node)
    {
        var observer = BodyRootObserver.Value;
        if (observer != null && !string.IsNullOrEmpty(node.SyntaxTree.FilePath))
            observer(PathNormalizer.ToForwardSlash(node.SyntaxTree.FilePath));
    }

    internal static void NotifyBodyRootCacheHit(SyntaxNode node)
    {
        var observer = BodyRootCacheHitObserver.Value;
        if (observer != null && !string.IsNullOrEmpty(node.SyntaxTree.FilePath))
            observer(PathNormalizer.ToForwardSlash(node.SyntaxTree.FilePath));
    }

    internal static IReadOnlyList<Compilation> DiscoverReachable(Compilation root)
    {
        var discovered = new List<Compilation> { root };
        var reachable = new HashSet<Compilation>(ReferenceEqualityComparer.Instance) { root };
        for (var index = 0; index < discovered.Count; index++)
        {
            foreach (var reference in discovered[index].References.OfType<CompilationReference>())
            {
                if (reachable.Add(reference.Compilation))
                    discovered.Add(reference.Compilation);
            }
        }

        return discovered;
    }

    internal static Dictionary<AssemblyIdentity, Compilation> FirstByIdentity(IEnumerable<Compilation> discovered)
    {
        var first = new Dictionary<AssemblyIdentity, Compilation>();
        foreach (var compilation in discovered)
            first.TryAdd(compilation.Assembly.Identity, compilation);
        return first;
    }

    public AdapterExtractionResult Extract(AdapterExtractionContext context)
    {
        var edges = new List<EdgeRecord>();

        if (!IsTestProject(context.Compilation))
            return edges;

        var readers = new Dictionary<Compilation, CompilationReader>(ReferenceEqualityComparer.Instance);
        var testAssemblyIdentities = new HashSet<AssemblyIdentity>();

        CompilationReader GetReader(Compilation compilation)
        {
            if (!readers.TryGetValue(compilation, out var reader))
            {
                reader = new CompilationReader(context.CreateCompilationInputs(compilation));
                readers.Add(compilation, reader);
            }

            return reader;
        }

        var solutionCompilations = DiscoverReachable(context.Compilation)
            .Where(compilation => context.IsSolutionAssembly(compilation.Assembly))
            .ToList();
        foreach (var compilation in solutionCompilations)
        {
            GetReader(compilation);
            if (TestFrameworks.IsTestProjectReferenceSet(compilation.ReferencedAssemblyNames.Select(static name => name.Name)))
                testAssemblyIdentities.Add(compilation.Assembly.Identity);
        }

        var readerByIdentity = FirstByIdentity(solutionCompilations)
            .ToDictionary(static pair => pair.Key, pair => readers[pair.Value]);

        var currentReader = GetReader(context.Compilation);
        var factoryDefinition = context.Compilation.GetTypeByMetadataName(WebApplicationFactoryMetadataName);

        CompilationReader ReaderFor(ISymbol symbol)
        {
            foreach (var reference in ExtractionUtils.DeclaringReferencesOf(symbol))
            {
                if (context.GetDeclaringCompilation(reference.SyntaxTree) is { } declaring &&
                    readers.TryGetValue(declaring, out var byTree))
                    return byTree;
            }

            if (symbol.ContainingAssembly is { } assembly &&
                readerByIdentity.TryGetValue(assembly.Identity, out var byIdentity))
                return byIdentity;

            return currentReader;
        }

        string? GetSymbolId(ISymbol symbol)
        {
            return ReaderFor(symbol).Context.MakeSymbolId(symbol);
        }

        IReadOnlyList<(string Kind, ISymbol Target, OperationShapeExtractor.AccessorAccess Accessors)> GetBodyTargetsForOwner(ISymbol owner)
        {
            var reader = ReaderFor(owner);
            var list = new List<(string Kind, ISymbol Target, OperationShapeExtractor.AccessorAccess Accessors)>();
            var targetCache = context.TestBodyTargetCache;
            foreach (var (rootOwner, node) in ExecutableRoots.BodiesForOwner(reader.Context, owner))
            {
                if (targetCache is { IsComplete: true } &&
                    targetCache.TryGetTargets(reader.Context.Compilation, rootOwner, node, out var cached))
                {
                    NotifyBodyRootCacheHit(node);
                    foreach (var target in cached)
                        list.Add((target.Kind, target.Target, target.Accessors));
                    continue;
                }

                var consumer = new OperationShapeBodyConsumer(
                    new OperationShapeExtractor(reader.Context),
                    onRoot: (_, rootNode) => NotifyBodyRoot(rootNode),
                    onTarget: (_, _, kind, target, accessors) => list.Add((kind, target, accessors)),
                    targetOnly: true);
                ExecutableBodyPass.DispatchRoot(reader.Context, rootOwner, node, consumer);
            }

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

        var traversal = new TraversalCache(context, GetSymbolId, testAssemblyIdentities, GetBodyTargetsForOwner, factoryDefinition);
        foreach (var (method, frameworks) in tests)
        {
            if (traversal.Id(method) is not { } testMethodId)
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
                traversal,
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
        TraversalCache traversal,
        AdapterExtractionContext context,
        List<EdgeRecord> edges)
    {
        var bestBodyGrade = new Dictionary<string, bool>(StringComparer.Ordinal);
        var queue = new Queue<(ISymbol Symbol, string Id, bool NeedBody, OperationShapeExtractor.AccessorAccess Accessors, bool Strong, int Depth)>();
        var setupDependencies = new HashSet<string>(StringComparer.Ordinal);
        var productionWitnesses = new Dictionary<string, (int Depth, bool Strong)>(StringComparer.Ordinal);

        void RecordSetupDependency(ISymbol symbol)
        {
            // Reflected setup has no call site. Give the reverse document closure a path
            // from a setup or data provider edit to the test document.
            if (traversal.IsInTestAssembly(symbol) &&
                traversal.Id(symbol) is { } id && setupDependencies.Add(id))
            {
                edges.Add(context.MakeEdge(testMethodId, id, nameof(EdgeKind.References),
                    Provenance.FrameworkDerived, AdapterVersion, location));
            }
        }

        void AddTestedBy(string? productionId, bool strong, int depth)
        {
            if (productionId == null)
                return;

            if (productionWitnesses.TryGetValue(productionId, out var existing))
                productionWitnesses[productionId] = (Math.Min(existing.Depth, depth), existing.Strong || strong);
            else
                productionWitnesses[productionId] = (depth, strong);
        }

        void EnqueueSymbol(ISymbol? symbol, bool strong, int depth,
            OperationShapeExtractor.AccessorAccess accessors = OperationShapeExtractor.AccessorAccess.None)
        {
            if (symbol != null && traversal.Id(symbol) is { } id)
                EnqueueNode(symbol, id, accessors, strong, depth);
        }

        void EnqueueNode(ISymbol symbol, string id, OperationShapeExtractor.AccessorAccess accessors, bool strong, int depth)
        {
            var needBody = !bestBodyGrade.TryGetValue(id, out var bodyGrade) || (strong && !bodyGrade);
            if (needBody)
                bestBodyGrade[id] = strong;

            if (needBody || accessors != OperationShapeExtractor.AccessorAccess.None)
                queue.Enqueue((symbol, id, needBody, accessors, strong, depth));
        }

        void EnqueueSetup(INamedTypeSymbol startType, Func<IMethodSymbol, bool>? isSetupMethod = null,
            bool includeXunitInitialization = true)
        {
            for (var cur = startType; cur != null && traversal.IsInTestAssembly(cur); cur = cur.BaseType)
            {
                foreach (var member in cur.GetMembers())
                {
                    switch (member)
                    {
                        case IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: false, IsStatic: false }:
                            EnqueueSymbol(member, strong: false, depth: 1);
                            break;
                        case IMethodSymbol m when isSetupMethod?.Invoke(m) == true:
                            EnqueueSymbol(m, strong: false, depth: 1);
                            break;
                        case IFieldSymbol or IPropertySymbol when !member.IsStatic:
                            EnqueueSymbol(member, strong: false, depth: 1);
                            break;
                    }
                }

                if (includeXunitInitialization)
                    EnqueueInterfaceMethods(cur, "InitializeAsync", "Xunit.IAsyncLifetime", strong: false, depth: 1);
            }
        }

        void EnqueueInterfaceMethods(INamedTypeSymbol type, string name, string interfaceName, bool strong, int depth)
        {
            foreach (var iface in type.AllInterfaces.Where(i => FrameworkTypes.Is(i, interfaceName)))
            foreach (var member in iface.GetMembers(name))
                EnqueueSymbol(type.FindImplementationForInterfaceMember(member), strong, depth);
        }

        EnqueueSymbol(testMethod, strong: true, depth: 0);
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
                        HasFrameworkAttribute(method, NUnitOneTimeSetupAttributes),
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
                AddTestedBy(traversal.StartedEntryPointId(fixture), strong: true, depth: 1);
                RecordSetupDependency(fixture);
                EnqueueSetup(fixture);
            }
        }

        void EnqueueAssemblySetup(IReadOnlyList<IMethodSymbol> hooks)
        {
            foreach (var hook in hooks)
            {
                RecordSetupDependency(hook);
                EnqueueSymbol(hook, strong: false, depth: 1);
            }
        }

        foreach (var (provider, memberName) in DataSourcesFor(testMethod))
        {
            if (!traversal.IsInTestAssembly(provider))
                continue;

            if (memberName != null)
            {
                for (var current = provider; current != null && traversal.IsInTestAssembly(current); current = current.BaseType)
                {
                    foreach (var member in current.GetMembers(memberName).Where(m => m.IsStatic))
                    {
                        RecordSetupDependency(member);
                        var accessors = member is IPropertySymbol
                            ? OperationShapeExtractor.AccessorAccess.Get
                            : OperationShapeExtractor.AccessorAccess.None;
                        EnqueueSymbol(member, strong: false, depth: 1, accessors);
                    }
                }
            }
            else
            {
                RecordSetupDependency(provider);
                EnqueueSetup(provider);
                EnqueueInterfaceMethods(provider, "GetEnumerator", "System.Collections.IEnumerable", strong: false, depth: 1);
                EnqueueInterfaceMethods(provider, "GetEnumerator", "System.Collections.Generic.IEnumerable`1", strong: false, depth: 1);
                EnqueueInterfaceMethods(provider, "GetAsyncEnumerator", "System.Collections.Generic.IAsyncEnumerable`1", strong: false, depth: 1);
            }
        }

        while (queue.Count > 0)
        {
            var (current, currentId, needBody, accessors, strong, depth) = queue.Dequeue();

            if (needBody)
            {
                var ownerStrong = strong && current is not (IFieldSymbol or IPropertySymbol);
                foreach (var step in traversal.BodySteps(current, currentId))
                {
                    var stepStrong = ownerStrong && step.StrongEvidence;
                    if (step.ProductionId != null)
                        AddTestedBy(step.ProductionId, stepStrong, depth + 1);
                    else
                        EnqueueNode(step.Symbol!, step.SymbolId!, step.Accessors, stepStrong, depth + 1);
                }
            }

            if (accessors != OperationShapeExtractor.AccessorAccess.None)
            {
                switch (current)
                {
                    case IPropertySymbol prop:
                        if (accessors.HasFlag(OperationShapeExtractor.AccessorAccess.Get))
                            EnqueueSymbol(prop.GetMethod, strong, depth + 1);
                        if (accessors.HasFlag(OperationShapeExtractor.AccessorAccess.Set))
                            EnqueueSymbol(prop.SetMethod, strong, depth + 1);
                        break;
                    case IEventSymbol ev:
                        if (accessors.HasFlag(OperationShapeExtractor.AccessorAccess.Add))
                            EnqueueSymbol(ev.AddMethod, strong, depth + 1);
                        if (accessors.HasFlag(OperationShapeExtractor.AccessorAccess.Remove))
                            EnqueueSymbol(ev.RemoveMethod, strong, depth + 1);
                        break;
                }
            }
        }

        foreach (var (productionId, witness) in productionWitnesses
                     .OrderBy(pair => pair.Value.Depth)
                     .ThenByDescending(pair => pair.Value.Strong)
                     .ThenBy(pair => pair.Key, StringComparer.Ordinal))
        {
            edges.Add(context.MakeEdge(productionId, testMethodId, nameof(EdgeKind.TestedBy),
                witness.Strong ? Provenance.FrameworkDerived : Provenance.Convention, AdapterVersion, location));
        }
    }

    private static bool IsStrongEvidence(string? kind, ISymbol target)
    {
        if (kind == nameof(EdgeKind.Calls) &&
            target is IMethodSymbol { MethodKind: MethodKind.Constructor })
            return false;

        return kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes);
    }

    /// <summary>
    ///     A step of one traversal node's body, in the order the walk takes it: either a production
    ///     type to link (<see cref="ProductionId" />) or a test-assembly symbol to visit.
    /// </summary>
    private readonly record struct TraversalStep(
        string? ProductionId,
        ISymbol? Symbol,
        string? SymbolId,
        OperationShapeExtractor.AccessorAccess Accessors,
        bool StrongEvidence)
    {
        internal static TraversalStep Emit(string productionId, bool strongEvidence) =>
            new(productionId, null, null, OperationShapeExtractor.AccessorAccess.None, strongEvidence);
        internal static TraversalStep Visit(
            ISymbol symbol, string id, OperationShapeExtractor.AccessorAccess accessors, bool strongEvidence) =>
            new(null, symbol, id, accessors, strongEvidence);
    }

    /// <summary>
    ///     Work that every test of one compilation would otherwise repeat: symbol IDs and the ordered
    ///     steps of each traversal node's body. The per-test walk still runs breadth-first over these
    ///     steps, so each test emits its edges in the same order as before. A store read of incoming or
    ///     outgoing edges orders rows by <c>edge_id</c>, which follows that emission order.
    /// </summary>
    private sealed class TraversalCache(
        AdapterExtractionContext context,
        Func<ISymbol, string?> getSymbolId,
        IReadOnlySet<AssemblyIdentity> testAssemblyIdentities,
        Func<ISymbol, IReadOnlyList<(string Kind, ISymbol Target, OperationShapeExtractor.AccessorAccess Accessors)>> getBodyTargetsForOwner,
        INamedTypeSymbol? factoryDefinition)
    {
        private readonly Dictionary<ISymbol, string?> _ids = new(SymbolEqualityComparer.Default);

        // Keyed by node ID, as the body targets are: the first symbol seen for an ID defines its body.
        private readonly Dictionary<string, TraversalStep[]> _bodySteps = new(StringComparer.Ordinal);

        internal string? Id(ISymbol symbol)
        {
            if (!_ids.TryGetValue(symbol, out var id))
            {
                id = getSymbolId(symbol);
                _ids[symbol] = id;
            }

            return id;
        }

        internal bool IsInTestAssembly(ISymbol symbol)
        {
            return symbol.ContainingAssembly is { } assembly && testAssemblyIdentities.Contains(assembly.Identity);
        }

        /// <summary>The ID of a production type that a test links to, or null when it links to no edge.</summary>
        internal string? ProductionId(INamedTypeSymbol productionType)
        {
            return IsInTestAssembly(productionType) || !context.IsSolutionSymbol(productionType) ? null : Id(productionType);
        }

        // A test that starts the app through WebApplicationFactory<TEntryPoint> reaches TEntryPoint.
        // Code that the app runs behind HTTP stays unlinked (declared boundary http_pipeline_tests).
        internal string? StartedEntryPointId(INamedTypeSymbol? reachedType)
        {
            return StartedEntryPoint(reachedType, factoryDefinition) is { } entryPoint ? ProductionId(entryPoint) : null;
        }

        internal TraversalStep[] BodySteps(ISymbol owner, string ownerId)
        {
            if (_bodySteps.TryGetValue(ownerId, out var cached))
                return cached;

            var steps = new List<TraversalStep>();
            foreach (var (kind, targetSymbol, accessors) in getBodyTargetsForOwner(owner))
            {
                var reachedType = targetSymbol switch
                {
                    INamespaceSymbol or ITypeParameterSymbol => null,
                    INamedTypeSymbol named => named,
                    _ => targetSymbol.ContainingType
                };
                if (StartedEntryPointId(reachedType) is { } entryPointId)
                    steps.Add(TraversalStep.Emit(entryPointId, strongEvidence: true));

                var strongEvidence = IsStrongEvidence(kind, targetSymbol);
                if (IsInTestAssembly(targetSymbol))
                {
                    AddVisit(steps, targetSymbol.OriginalDefinition, accessors, strongEvidence);
                    if (kind == nameof(EdgeKind.Constructs) && targetSymbol is INamedTypeSymbol constructedType)
                    {
                        for (var cur = constructedType; cur != null && IsInTestAssembly(cur); cur = cur.BaseType)
                        {
                            foreach (var member in cur.GetMembers())
                            {
                                if (member is (IFieldSymbol or IPropertySymbol) && !member.IsStatic)
                                    AddVisit(steps, member, OperationShapeExtractor.AccessorAccess.None,
                                        strongEvidence: false);
                            }
                        }
                    }
                }
                else if (reachedType != null && ProductionId(reachedType.OriginalDefinition) is { } productionId)
                {
                    steps.Add(TraversalStep.Emit(productionId, strongEvidence));
                }
            }

            cached = steps.ToArray();
            _bodySteps[ownerId] = cached;
            return cached;
        }

        private void AddVisit(
            List<TraversalStep> steps, ISymbol symbol, OperationShapeExtractor.AccessorAccess accessors,
            bool strongEvidence)
        {
            if (Id(symbol) is { } id)
                steps.Add(TraversalStep.Visit(symbol, id, accessors, strongEvidence));
        }
    }

    private sealed class CompilationReader
    {
        internal CompilationReader(ProjectExtractionInputs inputs)
        {
            Context = new MemberEdgeExtractionContext(inputs);
        }

        internal MemberEdgeExtractionContext Context { get; }
    }
}
