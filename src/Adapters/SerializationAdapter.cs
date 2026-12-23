using System.Collections.Immutable;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

public sealed class SerializationAdapter : IFrameworkAdapter
{
    private const string StjJsonPropertyName = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string StjJsonIgnore = "System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string StjJsonInclude = "System.Text.Json.Serialization.JsonIncludeAttribute";
    private const string StjJsonConstructor = "System.Text.Json.Serialization.JsonConstructorAttribute";
    private const string StjJsonSerializable = "System.Text.Json.Serialization.JsonSerializableAttribute";

    private const string NewtonsoftJsonProperty = "Newtonsoft.Json.JsonPropertyAttribute";
    private const string NewtonsoftJsonIgnore = "Newtonsoft.Json.JsonIgnoreAttribute";
    private const string NewtonsoftJsonConstructor = "Newtonsoft.Json.JsonConstructorAttribute";
    private const string NewtonsoftOnError = "Newtonsoft.Json.Serialization.OnErrorAttribute";

    private static readonly string[] StjCallbackInterfaces =
    [
        "System.Text.Json.Serialization.IJsonOnSerializing",
        "System.Text.Json.Serialization.IJsonOnSerialized",
        "System.Text.Json.Serialization.IJsonOnDeserializing",
        "System.Text.Json.Serialization.IJsonOnDeserialized"
    ];

    internal const string SerializationContract = "serialization_contract";

    private const string DataContractAttribute = "System.Runtime.Serialization.DataContractAttribute";
    private const string DataContractDataMember = "System.Runtime.Serialization.DataMemberAttribute";
    private const string DataContractIgnoreDataMember = "System.Runtime.Serialization.IgnoreDataMemberAttribute";

    private const int JsonIgnoreConditionAlways = 1;

    internal const string ImplicitReadContract = "implicit_read";
    private const string ImplicitWriteContract = "implicit_write";
    internal const string ImplicitConstructorContract = "implicit_ctor";
    private const string StjSerializer = "System.Text.Json.JsonSerializer";
    private const string NewtonsoftJsonConvert = "Newtonsoft.Json.JsonConvert";
    private const string HttpClientJsonExtensions = "System.Net.Http.Json.HttpClientJsonExtensions";
    private const string HttpContentJsonExtensions = "System.Net.Http.Json.HttpContentJsonExtensions";
    private const string HttpRequestJsonExtensions = "Microsoft.AspNetCore.Http.HttpRequestJsonExtensions";
    private const string HttpResponseJsonExtensions = "Microsoft.AspNetCore.Http.HttpResponseJsonExtensions";

    private const string HttpResults = "Microsoft.AspNetCore.Http.Results";
    private const string HttpTypedResults = "Microsoft.AspNetCore.Http.TypedResults";
    private const string MvcControllerBase = "Microsoft.AspNetCore.Mvc.ControllerBase";
    private const string MvcController = "Microsoft.AspNetCore.Mvc.Controller";
    private const string MvcObjectResult = "Microsoft.AspNetCore.Mvc.ObjectResult";
    private const string MvcJsonResult = "Microsoft.AspNetCore.Mvc.JsonResult";

    private static readonly string[] ImplicitEntryPointTypes =
    [
        StjSerializer, NewtonsoftJsonConvert, HttpClientJsonExtensions, HttpContentJsonExtensions,
        HttpRequestJsonExtensions, HttpResponseJsonExtensions, HttpResults, HttpTypedResults,
        MvcControllerBase, MvcObjectResult, MvcJsonResult
    ];

    private static readonly string[] DictionaryInterfaces =
    [
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.IReadOnlyDictionary`2"
    ];

    private static readonly string[] EnumerableInterfaces =
    [
        "System.Collections.Generic.IEnumerable`1",
        "System.Collections.Generic.IAsyncEnumerable`1"
    ];

    public string Name => "Serialization";
    public string Version => "serialization-v6";
    public string Description => "Serialization contracts (System.Text.Json, Newtonsoft.Json, DataContract)";

    public AdapterExtractionResult Extract(AdapterExtractionContext context)
    {
        var consumer = CreateBodyConsumer(context, out var getResult);
        var pass = new ExecutableBodyPass(context.Inputs);
        var registration = pass.Add(consumer);
        pass.Run();
        ExecutableBodyPass.ThrowIfFailed(registration);
        return getResult();
    }

    internal IExecutableBodyConsumer CreateBodyConsumer(
        AdapterExtractionContext context, out Func<AdapterExtractionResult> getResult)
    {
        var consumer = new BodyConsumer(context, Version);
        getResult = () => consumer.Result;
        return consumer;
    }

    private sealed class BodyConsumer : IExecutableBodyConsumer
    {
        private readonly AdapterExtractionContext _context;
        private readonly List<EdgeRecord> _edges = [];
        private readonly List<AnnotationRecord> _annotations = [];
        private readonly BoundMemberCache _boundMembers = new();
        private readonly bool _enabled;
        private AdapterExtractionResult _result = new([], []);

        internal BodyConsumer(AdapterExtractionContext context, string version)
        {
            _context = context;
            var callbackInterfaces = StjCallbackInterfaces
                .Select(context.Compilation.GetTypeByMetadataName)
                .OfType<INamedTypeSymbol>()
                .ToList();

            foreach (var type in context.GetAllNamedTypes())
            {
                if (!context.IsSymbolInScope(type))
                    continue;

                ExtractJsonSerializable(type, context, _edges, version);
                ExtractInterfaceCallbacks(type, callbackInterfaces, context, _annotations);

                var hasDataContract = HasAttribute(type, DataContractAttribute);
                foreach (var member in type.GetMembers())
                {
                    if (!context.IsSymbolInScope(member))
                        continue;

                    switch (member)
                    {
                        case IPropertySymbol or IFieldSymbol { IsImplicitlyDeclared: false }:
                            ExtractMemberContracts(member, hasDataContract, context, _annotations);
                            break;
                        case IMethodSymbol { IsImplicitlyDeclared: false } method:
                            ExtractMethodContract(method, context, _annotations);
                            break;
                    }
                }
            }

            _enabled = ImplicitEntryPointTypes.Any(name => !context.Compilation.GetTypesByMetadataName(name).IsEmpty);
        }

        internal AdapterExtractionResult Result => _result;

        public void OnAttribute(ISymbol owner, AttributeData attribute)
        {
        }

        public void OnBodyRoot(ExecutableBodyRoot root)
        {
            if (!_enabled)
                return;

            foreach (var operation in root.Operations)
            {
                switch (operation)
                {
                    case IInvocationOperation invocation when ClassifyEntryPoint(invocation.TargetMethod) is { } direction:
                        Bind(invocation, invocation.TargetMethod, invocation.Arguments, direction);
                        break;
                    case IObjectCreationOperation { Constructor: { } constructor } creation when IsMvcValueResult(constructor.ContainingType):
                        Bind(creation, constructor, creation.Arguments, BindDirection.Write);
                        break;
                }
            }
        }

        private void Bind(
            IOperation operation, IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments, BindDirection direction)
        {
            var members = new HashSet<(string SymbolId, string Contract)>();
            foreach (var boundType in BoundTypes(method, arguments))
                members.UnionWith(BoundMembers(boundType, direction, _context, _boundMembers));

            if (members.Count == 0)
                return;

            var documentPath = _context.LocationResolver.Resolve(operation.Syntax.GetLocation()).path;
            if (documentPath == null)
                return;

            foreach (var (memberId, contract) in members)
                _annotations.Add(new AnnotationRecord(memberId, SerializationContract, contract, documentPath));
        }

        public void OnComplete()
        {
            _result = new AdapterExtractionResult(_edges, Deduplicate(_annotations));
        }
    }

    /// <summary>
    ///     The direction of a serializer entry point, from its declaring type and name. A method that
    ///     reads JSON sets members; a method that writes JSON reads them.
    /// </summary>
    private static BindDirection? ClassifyEntryPoint(IMethodSymbol method)
    {
        if (FrameworkTypes.DeclaringType(method) is not { } declaringType)
            return null;

        var name = method.Name;
        return ExtractionUtils.FullMetadataName(declaringType) switch
        {
            StjSerializer when name.StartsWith("Deserialize", StringComparison.Ordinal) => BindDirection.Read,
            NewtonsoftJsonConvert when name.StartsWith("Deserialize", StringComparison.Ordinal) => BindDirection.NewtonsoftRead,
            StjSerializer or NewtonsoftJsonConvert when name.StartsWith("Serialize", StringComparison.Ordinal) => BindDirection.Write,
            NewtonsoftJsonConvert when name == "PopulateObject" => BindDirection.NewtonsoftRead,
            HttpClientJsonExtensions or HttpContentJsonExtensions or HttpRequestJsonExtensions
                when name.Contains("FromJson", StringComparison.Ordinal) => BindDirection.Read,
            HttpClientJsonExtensions or HttpResponseJsonExtensions
                when name.Contains("AsJson", StringComparison.Ordinal) => BindDirection.Write,
            HttpResults or HttpTypedResults or MvcControllerBase or MvcController
                when WritesResultValue(name) => BindDirection.Write,
            _ => null
        };
    }

    private static bool WritesResultValue(string method) => method is
        "Ok" or "Created" or "CreatedAtAction" or "CreatedAtRoute" or "Accepted" or "AcceptedAtAction" or "AcceptedAtRoute" or
        "BadRequest" or "NotFound" or "Conflict" or "UnprocessableEntity" or "InternalServerError" or "StatusCode" or
        "Json" or "ServerSentEvents";

    private static bool IsMvcValueResult(INamedTypeSymbol type) =>
        FrameworkTypes.Is(type, MvcJsonResult) ||
        (FrameworkTypes.DerivesFrom(type, MvcObjectResult) && type.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Mvc");

    /// <summary>
    ///     The types that an entry-point call binds: its type arguments, the operand of a
    ///     <c>typeof</c> argument of a non-generic overload, and the static type of a value argument
    ///     (a parameter of a type parameter's type or of type <c>object</c>).
    /// </summary>
    private static IEnumerable<ITypeSymbol> BoundTypes(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments)
    {
        foreach (var typeArgument in method.TypeArguments)
            yield return typeArgument;

        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { } parameter)
                continue;

            var value = ExtractionUtils.WithoutConversions(argument.Value);

            if (value is ITypeOfOperation typeOf)
                yield return typeOf.TypeOperand;
            else if (parameter.OriginalDefinition.Type is ITypeParameterSymbol or { SpecialType: SpecialType.System_Object } &&
                     value.Type is { } valueType)
                yield return valueType;
        }
    }

    internal static ITypeSymbol? InnerType(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => array.ElementType,
        INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable => nullable.TypeArguments[0],
        INamedTypeSymbol { SpecialType: not SpecialType.System_String } named =>
            FindInterface(named, DictionaryInterfaces)?.TypeArguments[1] ??
            FindInterface(named, EnumerableInterfaces)?.TypeArguments[0],
        _ => null
    };

    private static INamedTypeSymbol? FindInterface(INamedTypeSymbol type, string[] metadataNames)
    {
        if (type.TypeKind == TypeKind.Interface && metadataNames.Any(name => FrameworkTypes.Is(type, name)))
            return type;

        return type.AllInterfaces.FirstOrDefault(i => metadataNames.Any(name => FrameworkTypes.Is(i, name)));
    }

    /// <summary>
    ///     The ids of the members that a serializer binds on <paramref name="type" />, its solution
    ///     base types and the solution types of its bound members, closed over once per type and
    ///     direction.
    /// </summary>
    internal static IReadOnlyCollection<(string SymbolId, string Contract)> BoundMembers(
        ITypeSymbol type,
        BindDirection direction,
        AdapterExtractionContext context,
        BoundMemberCache cache)
    {
        if (cache.TryGetValue((type, direction), out var cached))
            return cached;

        var contract = direction == BindDirection.Write ? ImplicitWriteContract : ImplicitReadContract;
        var members = new HashSet<(string SymbolId, string Contract)>();
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<ITypeSymbol>();
        pending.Push(type);
        while (pending.TryPop(out var bound))
        {
            if (!visited.Add(bound))
                continue;

            var inner = InnerType(bound);
            if (inner != null)
                pending.Push(inner);

            if (bound is not INamedTypeSymbol current || !context.IsSolutionSymbol(current))
                continue;

            if (CalledConstructor(current, direction, isCollection: inner != null) is { IsImplicitlyDeclared: false } constructor)
            {
                if (context.MakeSymbolId(constructor.OriginalDefinition) is { } constructorId)
                    members.Add((constructorId, ImplicitConstructorContract));

                foreach (var parameter in constructor.Parameters)
                    pending.Push(parameter.Type);
            }

            if (inner != null)
                continue;

            for (var declaring = current; declaring != null && context.IsSolutionSymbol(declaring); declaring = declaring.BaseType)
            {
                foreach (var member in declaring.GetMembers())
                {
                    if (BoundMemberType(member, direction) is not { } memberType)
                        continue;

                    if (context.MakeSymbolId(member.OriginalDefinition) is { } id)
                        members.Add((id, contract));

                    pending.Push(memberType);
                }
            }
        }

        cache[(type, direction)] = members;
        return members;
    }

    internal static IMethodSymbol? CalledConstructor(INamedTypeSymbol type, BindDirection direction, bool isCollection)
    {
        if (direction == BindDirection.Write || type.IsAbstract)
            return null;

        var isNewtonsoft = direction == BindDirection.NewtonsoftRead;
        var constructors = type.InstanceConstructors;
        var publicParameterless = constructors.FirstOrDefault(static c =>
            c is { DeclaredAccessibility: Accessibility.Public, Parameters.IsEmpty: true });

        if (isCollection)
        {
            return publicParameterless ?? (isNewtonsoft
                ? constructors.FirstOrDefault(static c =>
                    c is { DeclaredAccessibility: Accessibility.Public, Parameters: [var items] } && InnerType(items.Type) != null)
                : null);
        }

        var attribute = isNewtonsoft ? NewtonsoftJsonConstructor : StjJsonConstructor;
        if (constructors.FirstOrDefault(c => HasAttribute(c, attribute)) is { } attributed)
            return attributed;

        var explicitPublic = constructors
            .Where(static c => c is { DeclaredAccessibility: Accessibility.Public, IsImplicitlyDeclared: false })
            .ToList();
        var only = explicitPublic.Count == 1 ? explicitPublic[0] : null;
        if (type.IsValueType)
            return isNewtonsoft && only != null && SetsOnlyReadOnlyProperties(only) ? only : publicParameterless;

        return publicParameterless ?? only ?? (isNewtonsoft
            ? constructors.FirstOrDefault(static c => c is { IsImplicitlyDeclared: false, Parameters.IsEmpty: true })
            : null);
    }

    private static bool SetsOnlyReadOnlyProperties(IMethodSymbol constructor)
    {
        var properties = constructor.ContainingType.GetMembers().OfType<IPropertySymbol>().ToList();
        return constructor.Parameters.All(parameter => properties.Any(property =>
            property.IsReadOnly &&
            string.Equals(property.Name, parameter.Name, StringComparison.OrdinalIgnoreCase) &&
            SymbolEqualityComparer.Default.Equals(property.Type, parameter.Type)));
    }

    /// <summary>
    ///     The type of <paramref name="member" /> when a serializer binds it in
    ///     <paramref name="direction" />: a public instance property with a public setter (read) or
    ///     getter (write), not an indexer, or a public instance field; never a member that an
    ///     attribute always ignores.
    /// </summary>
    private static ITypeSymbol? BoundMemberType(ISymbol member, BindDirection direction)
    {
        if (member.IsStatic || member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public ||
            IsAlwaysIgnored(member))
            return null;

        return member switch
        {
            IPropertySymbol { IsIndexer: false } property
                when (direction == BindDirection.Write ? property.GetMethod : property.SetMethod) is
                    { DeclaredAccessibility: Accessibility.Public } => property.Type,
            IFieldSymbol { IsConst: false } field => field.Type,
            _ => null
        };
    }

    private static bool IsAlwaysIgnored(ISymbol member)
    {
        foreach (var attr in member.GetAttributes())
        {
            if (FrameworkTypes.Is(attr.AttributeClass, NewtonsoftJsonIgnore))
                return true;

            if (FrameworkTypes.Is(attr.AttributeClass, StjJsonIgnore) &&
                (GetNamedInt(attr, "Condition") ?? JsonIgnoreConditionAlways) == JsonIgnoreConditionAlways)
                return true;
        }

        return false;
    }

    internal enum BindDirection
    {
        Read,
        NewtonsoftRead,
        Write
    }

    internal sealed class BoundMemberCache()
        : Dictionary<(ITypeSymbol Type, BindDirection Direction), IReadOnlyCollection<(string SymbolId, string Contract)>>(BoundTypeComparer.Instance);

    /// <summary>Keys the bound-member cache by the constructed type, so <c>Page&lt;A&gt;</c> and <c>Page&lt;B&gt;</c> differ.</summary>
    private sealed class BoundTypeComparer : IEqualityComparer<(ITypeSymbol Type, BindDirection Direction)>
    {
        public static readonly BoundTypeComparer Instance = new();

        public bool Equals((ITypeSymbol Type, BindDirection Direction) x, (ITypeSymbol Type, BindDirection Direction) y) =>
            x.Direction == y.Direction && SymbolEqualityComparer.Default.Equals(x.Type, y.Type);

        public int GetHashCode((ITypeSymbol Type, BindDirection Direction) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Type), obj.Direction);
    }

    /// <summary>
    ///     System.Text.Json calls these interfaces' methods by their interface member, so the
    ///     implementation can be implicit, explicit or inherited. It is resolved through the
    ///     type's interface map, which also gives the document that retirement must follow.
    /// </summary>
    private static void ExtractInterfaceCallbacks(
        INamedTypeSymbol type,
        List<INamedTypeSymbol> callbackInterfaces,
        AdapterExtractionContext context,
        List<AnnotationRecord> annotations)
    {
        foreach (var callbackInterface in callbackInterfaces)
        {
            foreach (var member in callbackInterface.GetMembers())
            {
                if (member is not IMethodSymbol interfaceMethod)
                    continue;

                if (type.FindImplementationForInterfaceMember(interfaceMethod) is not IMethodSymbol implementation)
                    continue;

                var definition = implementation.OriginalDefinition;
                if (definition.IsStatic || definition.IsGenericMethod || !context.IsSolutionSymbol(definition))
                    continue;

                if (definition.ContainingType is not { } declaringType)
                    continue;

                // An implicit or explicit implementation belongs to the document of the method.
                // An inherited method whose base does not implement the interface belongs to the
                // derived type's document; otherwise the base's own walk emits it.
                string? documentPath;
                if (SymbolEqualityComparer.Default.Equals(declaringType, type.OriginalDefinition))
                    documentPath = context.LocationResolver.Resolve(definition).path;
                else if (!declaringType.AllInterfaces.Any(i =>
                             SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, callbackInterface.OriginalDefinition)))
                    documentPath = context.LocationResolver.Resolve(type).path;
                else
                    continue;

                if (documentPath == null || context.MakeSymbolId(definition) is not { } id)
                    continue;

                annotations.Add(new AnnotationRecord(id, SerializationContract, "included", documentPath));
            }
        }
    }

    /// <summary>
    ///     The annotations unique index keys on the document too. Two derived types that inherit
    ///     one callback must keep one row per derived document, so the key has the same shape.
    /// </summary>
    private static List<AnnotationRecord> Deduplicate(List<AnnotationRecord> annotations)
    {
        var seen = new HashSet<(string Symbol, string Kind, string Value, string Document)>();
        var results = new List<AnnotationRecord>(annotations.Count);
        foreach (var annotation in annotations)
        {
            if (annotation.DocumentPath == null ||
                seen.Add((annotation.SymbolId, annotation.Kind, annotation.Value, annotation.DocumentPath)))
                results.Add(annotation);
        }

        return results;
    }

    private static void ExtractJsonSerializable(
        INamedTypeSymbol type, AdapterExtractionContext context, List<EdgeRecord> edges, string version)
    {
        var sourceId = context.MakeSymbolId(type);
        if (sourceId == null)
            return;

        foreach (var attr in type.GetAttributes())
        {
            if (!FrameworkTypes.Is(attr.AttributeClass, StjJsonSerializable))
                continue;

            if (attr.ConstructorArguments.Length == 0 || attr.ConstructorArguments[0].Value is not ITypeSymbol rootType)
                continue;

            var location = attr.ApplicationSyntaxReference != null
                ? context.LocationResolver.Resolve(attr.ApplicationSyntaxReference.GetSyntax().GetLocation())
                : context.LocationResolver.Resolve(type);

            var targets = new List<INamedTypeSymbol>();
            CollectNamedTypes(rootType, targets);

            foreach (var target in targets)
            {
                var targetId = context.MakeSymbolId(target);
                if (targetId != null)
                {
                    edges.Add(context.MakeEdge(sourceId, targetId, nameof(EdgeKind.References),
                        Provenance.FrameworkDerived, version, location));
                }
            }
        }
    }

    private static void CollectNamedTypes(ITypeSymbol type, List<INamedTypeSymbol> results)
    {
        switch (type)
        {
            case INamedTypeSymbol named:
                results.Add(named.OriginalDefinition);
                foreach (var typeArg in named.TypeArguments)
                    CollectNamedTypes(typeArg, results);
                break;
            case IArrayTypeSymbol array:
                CollectNamedTypes(array.ElementType, results);
                break;
        }
    }

    private static void ExtractMethodContract(
        IMethodSymbol method, AdapterExtractionContext context, List<AnnotationRecord> annotations)
    {
        var included = method.MethodKind switch
        {
            MethodKind.Constructor => HasAttribute(method, StjJsonConstructor) ||
                                      HasAttribute(method, NewtonsoftJsonConstructor),
            MethodKind.Ordinary => !method.IsStatic && !method.IsGenericMethod &&
                                   (HasAttribute(method, "System.Runtime.Serialization.OnSerializingAttribute") ||
                                    HasAttribute(method, "System.Runtime.Serialization.OnSerializedAttribute") ||
                                    HasAttribute(method, "System.Runtime.Serialization.OnDeserializingAttribute") ||
                                    HasAttribute(method, "System.Runtime.Serialization.OnDeserializedAttribute") ||
                                    HasAttribute(method, NewtonsoftOnError)),
            _ => false
        };

        if (included && context.MakeSymbolId(method) is { } id)
            annotations.Add(new AnnotationRecord(id, SerializationContract, "included",
                context.LocationResolver.Resolve(method).path));
    }

    private static void ExtractMemberContracts(
        ISymbol member,
        bool hasDataContract,
        AdapterExtractionContext context,
        List<AnnotationRecord> annotations)
    {
        var memberId = context.MakeSymbolId(member);
        if (memberId == null)
            return;

        var attributes = member.GetAttributes();
        var stjVisible = member.DeclaredAccessibility == Accessibility.Public ||
                         attributes.Any(static a => a.AttributeClass != null && FrameworkTypes.Is(a.AttributeClass, StjJsonInclude));

        (int Rank, string Value) stj = default;
        (int Rank, string Value) newtonsoft = default;
        (int Rank, string Value) dataContract = default;

        foreach (var attr in attributes)
        {
            var attrClass = attr.AttributeClass;
            if (attrClass == null)
                continue;

            if (!member.IsStatic && FrameworkTypes.Is(attrClass, StjJsonIgnore))
            {
                var condition = GetNamedInt(attr, "Condition") ?? JsonIgnoreConditionAlways;
                if (condition == JsonIgnoreConditionAlways)
                    stj = PickHigher(stj, (3, "ignored"));
                else if (stjVisible)
                    stj = PickHigher(stj, (1, "included"));
            }
            else if (!member.IsStatic && FrameworkTypes.Is(attrClass, StjJsonPropertyName))
            {
                if (stjVisible && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string name)
                    stj = PickHigher(stj, (2, $"name={name}"));
            }
            else if (!member.IsStatic && FrameworkTypes.Is(attrClass, StjJsonInclude))
            {
                stj = PickHigher(stj, (1, "included"));
            }
            else if (FrameworkTypes.Is(attrClass, NewtonsoftJsonIgnore))
            {
                newtonsoft = PickHigher(newtonsoft, (3, "ignored"));
            }
            else if (FrameworkTypes.Is(attrClass, NewtonsoftJsonProperty))
            {
                var name = (attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null)
                           ?? GetNamedString(attr, "PropertyName");
                var candidate = name != null ? (2, $"name={name}") : (1, "included");
                newtonsoft = PickHigher(newtonsoft, candidate);
            }
            else if (!member.IsStatic && FrameworkTypes.Is(attrClass, DataContractIgnoreDataMember))
            {
                dataContract = PickHigher(dataContract, (3, "ignored"));
            }
            else if (!member.IsStatic && FrameworkTypes.Is(attrClass, DataContractDataMember))
            {
                if (hasDataContract)
                {
                    var name = GetNamedString(attr, "Name");
                    var candidate = name != null ? (2, $"name={name}") : (1, "included");
                    dataContract = PickHigher(dataContract, candidate);
                }
            }
        }

        if (stj.Rank == 0 && newtonsoft.Rank == 0 && dataContract.Rank == 0)
            return;

        var distinctValues = new HashSet<string>(StringComparer.Ordinal);
        if (stj.Rank > 0 && stj.Value != null) distinctValues.Add(stj.Value);
        if (newtonsoft.Rank > 0 && newtonsoft.Value != null) distinctValues.Add(newtonsoft.Value);
        if (dataContract.Rank > 0 && dataContract.Value != null) distinctValues.Add(dataContract.Value);

        var docPath = context.LocationResolver.Resolve(member).path;
        foreach (var value in distinctValues)
            annotations.Add(new AnnotationRecord(memberId, SerializationContract, value, docPath));
    }

    private static bool HasAttribute(ISymbol symbol, string metadataName)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass != null && FrameworkTypes.Is(attr.AttributeClass, metadataName))
                return true;
        }
        return false;
    }

    private static (int Rank, string Value) PickHigher((int Rank, string Value) current, (int Rank, string Value) candidate)
    {
        return candidate.Rank > current.Rank ? candidate : current;
    }

    private static string? GetNamedString(AttributeData attr, string name)
    {
        foreach (var named in attr.NamedArguments)
        {
            if (named.Key == name && named.Value.Value is string s)
                return s;
        }

        return null;
    }

    private static int? GetNamedInt(AttributeData attr, string name)
    {
        foreach (var named in attr.NamedArguments)
        {
            if (named.Key == name && named.Value.Value is int i)
                return i;
        }

        return null;
    }
}
