using System.Collections.Immutable;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

/// <summary>
///     The DI registrations of a project. Each registration call is identified by the declaring type
///     of the bound method (S02-F18), its types are read from the bound type and value arguments (D26),
///     and its edges are owned by the D8 owner of the call (S02-F8).
/// </summary>
public sealed class DependencyInjectionAdapter : IFrameworkAdapter
{
    internal const string ServiceCollectionType = "Microsoft.Extensions.DependencyInjection.IServiceCollection";
    private const string ServiceDescriptorType = "Microsoft.Extensions.DependencyInjection.ServiceDescriptor";
    private const string ServiceExtensionsType = "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions";
    private const string DescriptorExtensionsType = "Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions";
    private const string HostedServiceExtensionsType = "Microsoft.Extensions.DependencyInjection.ServiceCollectionHostedServiceExtensions";
    private const string OptionsExtensionsType = "Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions";
    private const string OptionsConfigurationExtensionsType = "Microsoft.Extensions.DependencyInjection.OptionsConfigurationServiceCollectionExtensions";
    private const string RelationalOptionsBuilderType = "Microsoft.EntityFrameworkCore.Infrastructure.RelationalDbContextOptionsBuilder`2";
    private const string ScrutorExtensionsType = "Microsoft.Extensions.DependencyInjection.ServiceCollectionExtensions";

    // The assemblies of MS.DI itself. A method of theirs that registers nothing (BuildServiceProvider,
    // RemoveAll) is not an unknown registration.
    private static readonly HashSet<string> ContainerAssemblies = new(StringComparer.Ordinal)
    {
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.DependencyInjection.Abstractions"
    };

    public string Name => "Dependency Injection";
    public string Version => "di-v4";
    public string Description => "Dependency injection registrations (MS.DI, options, hosted services, Scrutor scans)";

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

    private sealed class BodyConsumer(AdapterExtractionContext context, string version) : IExecutableBodyConsumer
    {
        private readonly List<EdgeRecord> _edges = [];
        private readonly List<AnnotationRecord> _annotations = [];
        private readonly bool _enabled =
            !context.Compilation.GetTypesByMetadataName(ServiceCollectionType).IsEmpty;

        internal AdapterExtractionResult Result => new(_edges, _annotations);

        public void OnAttribute(ISymbol owner, AttributeData attribute)
        {
        }

        public void OnBodyRoot(ExecutableBodyRoot root)
        {
            if (!_enabled)
                return;

            var ownerId = context.MakeSymbolId(root.Owner);
            if (ownerId == null)
                return;

            foreach (var invocation in root.Invocations)
                ReadInvocation(invocation, new RegistrationCall(context, version, _edges, ownerId, _annotations, invocation.TargetMethod));
        }

        public void OnComplete()
        {
        }
    }

    private static void ReadInvocation(IInvocationOperation invocation, RegistrationCall call)
    {
        var method = invocation.TargetMethod;
        var declaringType = FrameworkTypes.DeclaringType(method);
        var location = invocation.Syntax.GetLocation();

        if (FrameworkTypes.Is(declaringType, ServiceExtensionsType))
        {
            ReadRegistration(method, invocation.Arguments, location, call);
        }
        else if (FrameworkTypes.Is(declaringType, DescriptorExtensionsType))
        {
            ReadDescriptorExtension(method, invocation.Arguments, location, call);
        }
        else if (IsServiceDescriptorCollectionAdd(method))
        {
            ReadDescriptor(Argument(invocation.Arguments, "item"), location, call);
        }
        else if (FrameworkTypes.Is(declaringType, HostedServiceExtensionsType))
        {
            // di_hosted_service: the hosted type is known, the host lifecycle is not modeled.
            call.Unknown(call.OwnerId, location, "hosted");
            if (Argument(invocation.Arguments, "implementationFactory") == null)
                call.OwnerClaim(method.TypeArguments, location, "hosted");
        }
        else if (FrameworkTypes.Is(declaringType, OptionsExtensionsType) || FrameworkTypes.Is(declaringType, OptionsConfigurationExtensionsType))
        {
            // di_options: the options type is known, the configuration binding is not modeled.
            call.Unknown(call.OwnerId, location, "options");
            call.OwnerClaim(method.TypeArguments, location, "options");
            if (method.Name is "Configure" or "AddOptions" && method.TypeArguments is [var options])
                call.OptionsBinding(options, location);
        }
        else if (FrameworkTypes.Is(declaringType, ScrutorExtensionsType, "Scrutor") && method.Name == "Scan")
        {
            DependencyInjectionConventionMatcher.ReadScan(invocation, location, call);
        }
        else if (IsExternalServiceCollectionMethod(method, call.Context))
        {
            call.Unknown(call.OwnerId, location, "external");
            var declared = method.ReducedFrom ?? method;
            if (declared.IsExtensionMethod && FrameworkTypes.Is(declared.Parameters[0].Type, ServiceCollectionType) &&
                !IsMediatRMethod(declared) &&
                !ReadExternalScan(invocation, location, call) && method.TypeArguments.Length == 1)
            {
                call.OwnerClaim(method.TypeArguments, location, "external");
            }
        }
    }

    private static bool ReadExternalScan(IInvocationOperation invocation, Location location, RegistrationCall call)
    {
        var scans = invocation.Arguments
            .SelectMany(a => a.Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>())
            .SelectMany(lambda => lambda.Body.Descendants().OfType<IInvocationOperation>())
            .Where(candidate => !call.Context.IsSolutionSymbol(candidate.TargetMethod) &&
                                !IsMediatRMethod(candidate.TargetMethod) && !IsEfProviderOption(candidate.TargetMethod) &&
                                HasAssemblyParameter(candidate.TargetMethod))
            .Distinct()
            .ToList();
        if (HasAssemblyParameter(invocation.TargetMethod))
            scans.Add(invocation);

        var assemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
        foreach (var scan in scans)
        {
            foreach (var type in scan.TargetMethod.TypeArguments)
            {
                if (KnownType(type)?.ContainingAssembly is { } assembly)
                    assemblies.Add(assembly);
            }

            foreach (var argument in scan.Arguments.Where(a =>
                         a.Parameter != null && IsScanSelector(scan.TargetMethod, a.Parameter)))
            {
                foreach (var value in argument.Value.DescendantsAndSelf())
                {
                    var assembly = value switch
                    {
                        ITypeOfOperation typeOf => KnownType(typeOf.TypeOperand)?.ContainingAssembly,
                        IInvocationOperation assemblyCall when assemblyCall.TargetMethod.Name == "GetExecutingAssembly" &&
                            FrameworkTypes.Is(assemblyCall.TargetMethod.ContainingType, "System.Reflection.Assembly")
                            => call.Context.Compilation.Assembly,
                        _ => null
                    };

                    if (assembly != null)
                        assemblies.Add(assembly);
                }
            }
        }

        foreach (var assembly in assemblies)
            call.Add(call.OwnerId, GraphNodeIds.AssemblyScanConventionPrefix + assembly.Identity.GetDisplayName(),
                Provenance.Convention, location, targetIsBoundary: true, form: "external");

        return scans.Count > 0;
    }

    private static bool IsMediatRMethod(IMethodSymbol method)
    {
        return method.ContainingAssembly?.Name is "MediatR" or "MediatR.Extensions.Microsoft.DependencyInjection";
    }

    /// <summary>
    ///     An option of an EF Core relational provider. <c>MigrationsAssembly</c> names an assembly,
    ///     but it registers no service.
    /// </summary>
    private static bool IsEfProviderOption(IMethodSymbol method)
    {
        return FrameworkTypes.Is(method.ContainingType, RelationalOptionsBuilderType);
    }

    private static bool HasAssemblyParameter(IMethodSymbol method)
    {
        return NamesAssembly(method.Name) || method.Parameters.Any(IsAssemblySelector);
    }

    private static bool IsAssemblySelector(IParameterSymbol parameter)
    {
        var type = parameter.Type;
        return NamesAssembly(parameter.Name) || IsAssembly(type) ||
               type is IArrayTypeSymbol array && IsAssembly(array.ElementType) ||
               type is INamedTypeSymbol { TypeArguments: [var element] } named &&
                   FrameworkTypes.Is(named, "System.Collections.Generic.IEnumerable`1") && IsAssembly(element);
    }

    /// <summary>
    ///     A scan method named after assemblies can also take a <see cref="System.Type" /> whose
    ///     assembly is scanned (<c>AddValidatorsFromAssemblyContaining(typeof(T))</c>).
    /// </summary>
    private static bool IsTypeSelector(IParameterSymbol parameter)
    {
        var type = parameter.Type;
        return IsType(type) ||
               type is IArrayTypeSymbol array && IsType(array.ElementType) ||
               type is INamedTypeSymbol { TypeArguments: [var element] } named &&
                   FrameworkTypes.Is(named, "System.Collections.Generic.IEnumerable`1") && IsType(element);
    }

    private static bool IsType(ITypeSymbol type)
    {
        return FrameworkTypes.Is(type, "System.Type");
    }

    /// <summary>One argument of a scan call that names the scanned assembly.</summary>
    private static bool IsScanSelector(IMethodSymbol method, IParameterSymbol parameter)
    {
        // The receiver of an extension method is the service collection, never a scan target.
        if (method.IsExtensionMethod && parameter.Ordinal == 0 &&
            FrameworkTypes.Is(parameter.Type, ServiceCollectionType))
            return false;

        return IsAssemblySelector(parameter) || (NamesAssembly(method.Name) && IsTypeSelector(parameter));
    }

    private static bool NamesAssembly(string name)
    {
        return name.Contains("assembly", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("assemblies", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAssembly(ITypeSymbol type)
    {
        return FrameworkTypes.Is(type, "System.Reflection.Assembly");
    }

    /// <summary>
    ///     <c>ServiceCollectionDescriptorExtensions</c>: a <c>descriptor</c> parameter is read as a
    ///     descriptor, a <c>descriptors</c> sequence is not read, every other <c>TryAdd*</c> method is
    ///     a registration, and <c>RemoveAll*</c> registers nothing.
    /// </summary>
    private static void ReadDescriptorExtension(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments, Location location, RegistrationCall call)
    {
        if (Argument(arguments, "descriptor") is { } descriptor)
            ReadDescriptor(descriptor, location, call);
        else if (Argument(arguments, "descriptors") != null)
            call.Unknown(call.OwnerId, location, "descriptor_unknown");
        else if (method.Name.StartsWith("TryAdd", StringComparison.Ordinal))
            ReadRegistration(method, arguments, location, call);
    }

    /// <summary>
    ///     A <see cref="ServiceDescriptorType" /> value: a call of one of its static factory methods or
    ///     one of its constructors is read like a registration; any other value is not readable.
    /// </summary>
    private static void ReadDescriptor(IOperation? value, Location location, RegistrationCall call)
    {
        switch (ExtractionUtils.WithoutImplicitConversions(value))
        {
            case IInvocationOperation { TargetMethod.IsStatic: true } factory when FrameworkTypes.Is(factory.TargetMethod.ContainingType, ServiceDescriptorType):
                ReadRegistration(factory.TargetMethod, factory.Arguments, location, call);
                break;
            case IObjectCreationOperation { Constructor: { } constructor } creation when FrameworkTypes.Is(constructor.ContainingType, ServiceDescriptorType):
                ReadRegistration(constructor, creation.Arguments, location, call);
                break;
            default:
                call.Unknown(call.OwnerId, location, "descriptor_unknown");
                break;
        }
    }

    /// <summary>
    ///     D26: the service and the implementation of one registration, from the type arguments
    ///     (<c>TService</c>, <c>TImplementation</c>) and the value arguments by parameter name. A
    ///     registration without an implementation argument registers the service type itself.
    /// </summary>
    private static void ReadRegistration(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments, Location location, RegistrationCall call)
    {
        ITypeSymbol? service = null;
        ITypeSymbol? implementation = null;
        var serviceUnknown = false;
        var implementationUnknown = false;
        IOperation? factory = null;
        var form = "type";

        for (var i = 0; i < method.TypeParameters.Length; i++)
        {
            switch (method.TypeParameters[i].Name)
            {
                case "TService":
                    service = KnownType(method.TypeArguments[i]);
                    serviceUnknown = service == null;
                    break;
                case "TImplementation":
                    implementation = KnownType(method.TypeArguments[i]);
                    implementationUnknown = implementation == null;
                    break;
            }
        }

        foreach (var argument in arguments)
        {
            switch (argument.Parameter?.Name)
            {
                case "serviceType" or "service":
                    service = TypeOfOperand(argument.Value);
                    serviceUnknown = service == null;
                    break;
                case "implementationType":
                    implementation = TypeOfOperand(argument.Value);
                    implementationUnknown = implementation == null;
                    break;
                case "implementationFactory" or "factory":
                    factory = argument.Value;
                    break;
                case "implementationInstance" or "instance":
                    form = "instance";
                    implementation = InstanceType(argument.Value);
                    implementationUnknown = implementation == null;
                    break;
            }
        }

        var serviceId = service == null ? null : call.Context.MakeSymbolId(service);
        if (serviceUnknown || serviceId == null)
        {
            call.Unknown(call.OwnerId, location, "service_unknown");
            return;
        }

        if (factory != null)
        {
            implementation = DirectFactory(factory, service!, call.Context.Compilation, out form);
            implementationUnknown = implementation == null;
        }

        var implementationId = implementationUnknown ? null : call.Context.MakeSymbolId(implementation ?? service!);
        if (implementationId == null)
        {
            call.Unknown(serviceId, location, factory == null ? "implementation_unknown" : "factory_unknown", serviceId);
            return;
        }

        call.Add(serviceId, implementationId, Provenance.FrameworkDerived, location, service: serviceId, implementation: implementationId, form: form);
        call.Add(call.OwnerId, implementationId, Provenance.FrameworkDerived, location, service: serviceId, implementation: implementationId, form: form);
    }

    /// <summary><c>ICollection&lt;ServiceDescriptor&gt;.Add</c> and <c>IList&lt;ServiceDescriptor&gt;.Insert</c> on a service collection.</summary>
    private static bool IsServiceDescriptorCollectionAdd(IMethodSymbol method)
    {
        return method.ContainingType is { TypeArguments: [var element] } collection &&
               FrameworkTypes.Is(element, ServiceDescriptorType) &&
               ((method.Name == "Add" && FrameworkTypes.Is(collection, "System.Collections.Generic.ICollection`1")) ||
                (method.Name == "Insert" && FrameworkTypes.Is(collection, "System.Collections.Generic.IList`1")));
    }

    /// <summary>
    ///     D26: a method outside the solution that takes an <c>IServiceCollection</c> (an extension
    ///     method included) and is not a method of the MS.DI assemblies. A method of another project
    ///     in the solution is not external.
    /// </summary>
    private static bool IsExternalServiceCollectionMethod(IMethodSymbol method, AdapterExtractionContext context)
    {
        var declared = (method.ReducedFrom ?? method).OriginalDefinition;
        if (context.IsSolutionSymbol(declared))
            return false;
        if (declared.ContainingAssembly is { } assembly && ContainerAssemblies.Contains(assembly.Name))
            return false;
        return declared.Parameters.Any(parameter => FrameworkTypes.Is(parameter.Type, ServiceCollectionType));
    }

    private static IOperation? Argument(ImmutableArray<IArgumentOperation> arguments, string parameterName)
    {
        return arguments.FirstOrDefault(argument => argument.Parameter?.Name == parameterName)?.Value;
    }

    private static IOperation? Unwrap(IOperation? value)
    {
        while (ExtractionUtils.WithoutImplicitConversions(value) is IParenthesizedOperation parenthesized)
            value = parenthesized.Operand;
        return ExtractionUtils.WithoutImplicitConversions(value);
    }

    private static ITypeSymbol? DirectFactory(IOperation value, ITypeSymbol service, Compilation compilation, out string form)
    {
        form = "factory_unknown";
        var root = Unwrap(value);
        if (root is IDelegateCreationOperation creation)
            root = Unwrap(creation.Target);
        if (root is not IAnonymousFunctionOperation { Symbol.IsAsync: false, Body.Operations: [IReturnOperation { IsImplicit: true } result] } lambda ||
            lambda.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax { ExpressionBody: not null })
            return null;

        var operation = Unwrap(result.ReturnedValue);
        if (operation?.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } type ||
            !Closed(type) || !compilation.ClassifyCommonConversion(type, service).IsImplicit)
            return null;
        if (operation is IObjectCreationOperation { Constructor: not null })
            form = "factory_new";
        else if (operation is IInvocationOperation { TargetMethod: { Name: "GetRequiredService", Arity: 1 } method, Arguments: [var provider] } &&
                 FrameworkTypes.Is(method.ContainingType, "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions", "Microsoft.Extensions.DependencyInjection.Abstractions") &&
                 Unwrap(provider.Value) is IParameterReferenceOperation parameter &&
                 SymbolEqualityComparer.Default.Equals(parameter.Parameter, lambda.Symbol.Parameters[0]))
            form = "factory_get_required_service";
        else
            return null;
        return type;

        static bool Closed(ITypeSymbol symbol) => symbol switch
        {
            IArrayTypeSymbol array => Closed(array.ElementType),
            INamedTypeSymbol named => !named.IsUnboundGenericType && named.TypeKind != TypeKind.Error &&
                (named.ContainingType == null || Closed(named.ContainingType)) && named.TypeArguments.All(Closed),
            _ => false
        };
    }

    private static ITypeSymbol? KnownType(ITypeSymbol? type)
    {
        return type is null or { TypeKind: TypeKind.Error or TypeKind.TypeParameter } ? null : type;
    }

    /// <summary>The type of a <c>typeof(T)</c> argument; null for any other <c>Type</c> value (D26).</summary>
    private static ITypeSymbol? TypeOfOperand(IOperation value)
    {
        return ExtractionUtils.WithoutImplicitConversions(value) is ITypeOfOperation typeOf ? KnownType(typeOf.TypeOperand) : null;
    }

    /// <summary>
    ///     D146: the static type of an instance argument when it names the run-time type: a class that
    ///     is not abstract, or a struct. An interface, an abstract class, a type parameter or a null
    ///     value does not name it.
    /// </summary>
    private static ITypeSymbol? InstanceType(IOperation value)
    {
        return ExtractionUtils.WithoutImplicitConversions(value)?.Type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } type
            ? type
            : null;
    }

    /// <summary>The edge sink of one D8 owner.</summary>
    internal readonly struct RegistrationCall(
        AdapterExtractionContext context, string version, List<EdgeRecord> edges, string ownerId, List<AnnotationRecord> annotations, IMethodSymbol method)
    {
        internal AdapterExtractionContext Context => context;
        internal string OwnerId => ownerId;

        internal void Add(string sourceId, string targetId, string provenance, Location location, bool targetIsBoundary = false,
            string? service = null, string? implementation = null, string form = "scan")
        {
            var descriptor = System.Text.Json.JsonSerializer.Serialize(new[] { new
            {
                owner_id = ownerId,
                service_id = service ?? (sourceId != ownerId ? sourceId : null),
                implementation_id = implementation ?? (sourceId != ownerId && sourceId != targetId ? targetId : null),
                method_id = (method.ReducedFrom ?? method).OriginalDefinition.GetDocumentationCommentId(),
                form
            } });
            edges.Add(context.MakeEdge(sourceId, targetId, nameof(EdgeKind.Registers), provenance, version,
                context.LocationResolver.Resolve(location), targetIsBoundary: targetIsBoundary, registrationJson: descriptor));
        }

        internal void OptionsBinding(ITypeSymbol options, Location location)
        {
            if (KnownType(options) is { } known && context.MakeSymbolId(known) is { } id)
                annotations.Add(new AnnotationRecord(id, "options_binding", "configured", context.LocationResolver.Resolve(location).path));
        }

        /// <summary>A registration that Lurp cannot read.</summary>
        internal void Unknown(string sourceId, Location location, string form = "scan", string? service = null)
        {
            Add(sourceId, sourceId, Provenance.RuntimeUnknown, location, service: service, form: form);
        }

        /// <summary>The owner → each named type of an unmodeled registration form, <c>runtime_unknown</c>.</summary>
        internal void OwnerClaim(ImmutableArray<ITypeSymbol> types, Location location, string form)
        {
            foreach (var type in types)
            {
                if (KnownType(type) is { } known && context.MakeSymbolId(known) is { } typeId)
                    Add(ownerId, typeId, Provenance.RuntimeUnknown, location, service: typeId, form: form);
            }
        }
    }
}
