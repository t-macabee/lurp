using System.Collections.Immutable;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

public sealed partial class AspNetCoreAdapter
{
    private readonly record struct HandlerSite(string CallerId, (string? path, int? sl, int? sc, int? el, int? ec) Location);

    private sealed class HandlerContracts(
        AdapterExtractionContext context, List<EdgeRecord> edges, List<AnnotationRecord> annotations)
    {
        private static readonly string[] ValueWrappers =
        [
            "System.Threading.Tasks.Task`1",
            "System.Threading.Tasks.ValueTask`1",
            "Microsoft.AspNetCore.Mvc.ActionResult`1"
        ];

        private static readonly string[] TaskFactories =
        [
            "System.Threading.Tasks.Task",
            "System.Threading.Tasks.ValueTask"
        ];

        private static readonly string[] SelfWritingResults =
        [
            "Microsoft.AspNetCore.Http.IResult",
            "Microsoft.AspNetCore.Mvc.IActionResult"
        ];

        private static readonly string[] VerbsWithoutInferredBody = ["GET", "DELETE", "HEAD", "CONNECT", "TRACE", "OPTIONS"];

        private enum ParameterSource { Inferred, Service, Body, Form, Url, Parameters }

        private readonly SerializationAdapter.BoundMemberCache _boundMembers = new();
        private readonly HashSet<(string SymbolId, string Contract, string DocumentPath)> _added = [];
        private readonly HashSet<(string MethodId, HandlerSite Site)> _calls = [];

        public void AddAction(IMethodSymbol action, HandlerSite site)
        {
            AddResponse(action, site);
            foreach (var parameter in action.Parameters)
            {
                var source = SourceOf(parameter);
                if (source == ParameterSource.Service)
                    continue;

                var element = SerializationAdapter.InnerType(parameter.Type);
                if (source != ParameterSource.Body)
                {
                    if (FindTryParse(parameter.Type) is { } parser)
                    {
                        AddCall(parser, site);
                        continue;
                    }

                    if (element != null && FindTryParse(element) is { } elementParser)
                    {
                        AddCall(elementParser, site);
                        if (source != ParameterSource.Inferred)
                            continue;
                    }
                }

                if (source == ParameterSource.Body || CanBeCreated(parameter.Type))
                    AddMembers(parameter.Type, SerializationAdapter.BindDirection.Read, site);
            }
        }

        public void AddMinimalHandler(IMethodSymbol handler, IReadOnlyCollection<string> verbs, HandlerSite site)
        {
            AddResponse(handler, site);
            var infersBody = !verbs.Any(verb => VerbsWithoutInferredBody.Contains(verb, StringComparer.Ordinal)) &&
                !handler.Parameters.Any(parameter => SourceOf(parameter) is ParameterSource.Body or ParameterSource.Form);
            var expanded = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var parameter in handler.Parameters)
                AddMinimalValue(parameter, parameter.Type, infersBody, expanded, site);
        }

        private void AddMinimalValue(
            ISymbol parameter, ITypeSymbol type, bool infersBody, HashSet<ITypeSymbol> expanded, HandlerSite site)
        {
            var source = SourceOf(parameter);
            if (source == ParameterSource.Parameters)
            {
                AddParameterList(type, infersBody, expanded, site);
                return;
            }

            if (source == ParameterSource.Service)
                return;

            if (source != ParameterSource.Body)
            {
                var parser = (source == ParameterSource.Inferred ? FindBindAsync(type) : null) ?? FindTryParse(type);
                if (parser == null && type is IArrayTypeSymbol array && !(source == ParameterSource.Inferred && infersBody))
                    parser = FindTryParse(array.ElementType);
                if (parser != null)
                {
                    AddCall(parser, site);
                    return;
                }
            }

            if (source is ParameterSource.Body or ParameterSource.Form ||
                source == ParameterSource.Inferred && infersBody && CanBeCreated(type))
                AddMembers(type, SerializationAdapter.BindDirection.Read, site);
        }

        private void AddParameterList(
            ITypeSymbol type, bool infersBody, HashSet<ITypeSymbol> expanded, HandlerSite site)
        {
            if (type is not INamedTypeSymbol named || !context.IsSolutionSymbol(named) || !expanded.Add(named))
                return;

            var constructors = named.InstanceConstructors
                .Where(static c => c.DeclaredAccessibility == Accessibility.Public && !(c.IsImplicitlyDeclared && c.ContainingType.IsValueType))
                .ToList();
            var constructor = constructors.Count == 1 ? constructors[0] : constructors.FirstOrDefault(static c => c.Parameters.IsEmpty);
            if (constructor is { IsImplicitlyDeclared: false })
                AddFact(constructor, SerializationAdapter.ImplicitConstructorContract, site);

            if (constructor is { Parameters.IsEmpty: false })
            {
                foreach (var parameter in constructor.Parameters)
                    AddMinimalValue(parameter, parameter.Type, infersBody, expanded, site);
                return;
            }

            for (var declaring = named; declaring != null && context.IsSolutionSymbol(declaring); declaring = declaring.BaseType)
            foreach (var property in declaring.GetMembers().OfType<IPropertySymbol>())
            {
                if (property is not { IsStatic: false, IsIndexer: false, SetMethod.DeclaredAccessibility: Accessibility.Public })
                    continue;

                AddFact(property, SerializationAdapter.ImplicitReadContract, site);
                AddMinimalValue(property, property.Type, infersBody, expanded, site);
            }
        }

        private static ParameterSource SourceOf(ISymbol parameter)
        {
            foreach (var attribute in parameter.GetAttributes())
            {
                if (attribute.AttributeClass is not { } attributeClass)
                    continue;

                if (FrameworkTypes.Is(attributeClass, "Microsoft.AspNetCore.Http.AsParametersAttribute"))
                    return ParameterSource.Parameters;
                if (FrameworkTypes.DerivesFrom(attributeClass, "Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute"))
                    return ParameterSource.Service;

                foreach (var contract in attributeClass.AllInterfaces)
                {
                    if (FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Http.Metadata.IFromServiceMetadata"))
                        return ParameterSource.Service;
                    if (FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Http.Metadata.IFromBodyMetadata"))
                        return ParameterSource.Body;
                    if (FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Http.Metadata.IFromFormMetadata"))
                        return ParameterSource.Form;
                    if (FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Http.Metadata.IFromQueryMetadata") ||
                        FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Http.Metadata.IFromRouteMetadata") ||
                        FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Http.Metadata.IFromHeaderMetadata"))
                        return ParameterSource.Url;
                }
            }

            return ParameterSource.Inferred;
        }

        private static IMethodSymbol? FindTryParse(ITypeSymbol type) => FindStaticMethod(
            type, "TryParse", "System.IParsable`1",
            static parameters => parameters is [{ Type.SpecialType: SpecialType.System_String }, var provider, { RefKind: RefKind.Out }] &&
                                 FrameworkTypes.Is(provider.Type, "System.IFormatProvider"),
            static parameters => parameters is [{ Type.SpecialType: SpecialType.System_String }, { RefKind: RefKind.Out }]);

        private static IMethodSymbol? FindBindAsync(ITypeSymbol type) => FindStaticMethod(
            type, "BindAsync", "Microsoft.AspNetCore.Http.IBindableFromHttpContext`1",
            static parameters => parameters is [var http, var parameter] &&
                                 FrameworkTypes.Is(http.Type, "Microsoft.AspNetCore.Http.HttpContext") &&
                                 FrameworkTypes.Is(parameter.Type, "System.Reflection.ParameterInfo"),
            static parameters => parameters is [var http] && FrameworkTypes.Is(http.Type, "Microsoft.AspNetCore.Http.HttpContext"));

        private static IMethodSymbol? FindStaticMethod(
            ITypeSymbol type, string name, string contract,
            Func<ImmutableArray<IParameterSymbol>, bool> isFull, Func<ImmutableArray<IParameterSymbol>, bool> isShort)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                type = nullable.TypeArguments[0];

            var methods = new List<IMethodSymbol>();
            for (var current = type; current != null; current = current.BaseType)
                methods.AddRange(current.GetMembers(name).OfType<IMethodSymbol>().Where(static method =>
                    method is { IsStatic: true, IsGenericMethod: false, DeclaredAccessibility: Accessibility.Public }));

            return methods.FirstOrDefault(method => isFull(method.Parameters)) ??
                type.AllInterfaces.Where(candidate => FrameworkTypes.Is(candidate, contract))
                    .SelectMany(candidate => candidate.GetMembers(name))
                    .Select(type.FindImplementationForInterfaceMember)
                    .OfType<IMethodSymbol>().FirstOrDefault() ??
                methods.FirstOrDefault(method => isShort(method.Parameters));
        }

        private void AddCall(IMethodSymbol method, HandlerSite site)
        {
            if (context.IsSolutionSymbol(method) && context.MakeSymbolId(method.OriginalDefinition) is { } methodId &&
                _calls.Add((methodId, site)))
                edges.Add(context.MakeEdge(site.CallerId, methodId, nameof(EdgeKind.Calls),
                    Provenance.FrameworkDerived, AdapterVersion, site.Location));
        }

        private bool CanBeCreated(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named || !context.IsSolutionSymbol(named) || SerializationAdapter.InnerType(named) != null)
                return true;
            if (named.TypeKind == TypeKind.Interface)
                return false;

            var constructor = SerializationAdapter.CalledConstructor(named, SerializationAdapter.BindDirection.Read, isCollection: false);
            return constructor == null || constructor.Parameters.All(parameter => HasValueMember(named, parameter.Name));
        }

        private static bool HasValueMember(INamedTypeSymbol type, string name)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                if (current.GetMembers().Any(member => member is IPropertySymbol or IFieldSymbol { IsImplicitlyDeclared: false } &&
                        string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return false;
        }

        private void AddResponse(IMethodSymbol handler, HandlerSite site)
        {
            var bodyTypes = WritesObject(handler.ReturnType)
                ? ReturnedTypes(handler).Append(handler.ReturnType).SelectMany(BodyTypes)
                : BodyTypes(handler.ReturnType);
            foreach (var bodyType in bodyTypes)
                AddMembers(bodyType, SerializationAdapter.BindDirection.Write, site);
        }

        private bool WritesObject(ITypeSymbol type) =>
            BodyTypes(type).Any(static bodyType => bodyType.SpecialType == SpecialType.System_Object);

        private IEnumerable<ITypeSymbol> ReturnedTypes(IMethodSymbol handler)
        {
            var followed = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { Implementation(handler) };
            var arguments = new Dictionary<ISymbol, List<IOperation>>(SymbolEqualityComparer.Default);
            var pending = new Stack<IOperation>(ReturnedValues(handler));
            while (pending.TryPop(out var value))
            {
                if (value.Type is not { } type)
                    continue;

                if (!WritesObject(type))
                {
                    yield return type;
                    continue;
                }

                var sources = value switch
                {
                    ILocalReferenceOperation local when followed.Add(local.Local) => WrittenValues(local, local.Local),
                    IParameterReferenceOperation { Parameter: var parameter } reference when followed.Add(parameter) =>
                        WrittenValues(reference, parameter).Concat(arguments.GetValueOrDefault(parameter, [])),
                    IInvocationOperation call when context.IsSolutionSymbol(call.TargetMethod) => FollowCall(call, followed, arguments),
                    _ => InnerValues(value)
                };
                foreach (var source in sources)
                    pending.Push(source);
            }
        }

        private static IEnumerable<IOperation> InnerValues(IOperation value) => value switch
        {
            IConversionOperation conversion => [conversion.Operand],
            IConditionalOperation { WhenFalse: { } whenFalse } conditional => [conditional.WhenTrue, whenFalse],
            ICoalesceOperation coalesce => [coalesce.Value, coalesce.WhenNull],
            ISwitchExpressionOperation choice => choice.Arms.Select(static arm => arm.Value),
            IAssignmentOperation assignment => [assignment.Target, assignment.Value],
            IAwaitOperation { Operation: IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } task } } => [task],
            IAwaitOperation awaited => [awaited.Operation],
            IInvocationOperation { TargetMethod: { Name: "FromResult" } factory, Arguments: [var argument] }
                when TaskFactories.Any(name => FrameworkTypes.Is(factory.ContainingType, name)) => [argument.Value],
            IObjectCreationOperation { Type: { } created, Arguments: [var argument] }
                when ValueWrappers.Any(name => FrameworkTypes.Is(created, name)) => [argument.Value],
            _ => []
        };

        private List<IOperation> FollowCall(
            IInvocationOperation call, HashSet<ISymbol> followed, Dictionary<ISymbol, List<IOperation>> arguments)
        {
            var method = Implementation(call.TargetMethod);
            var values = new List<IOperation>();
            foreach (var argument in call.Arguments)
            {
                if (argument.Parameter is not { } declared)
                    continue;

                var parameter = method.Parameters[declared.Ordinal];
                if (followed.Contains(parameter))
                    values.Add(argument.Value);
                else if (arguments.TryGetValue(parameter, out var passed))
                    passed.Add(argument.Value);
                else
                    arguments.Add(parameter, [argument.Value]);
            }

            if (followed.Add(method))
                values.AddRange(ReturnedValues(method));
            return values;
        }

        private static IEnumerable<IOperation> WrittenValues(IOperation reference, ISymbol variable)
        {
            var root = reference;
            while (root.Parent is { } parent)
                root = parent;

            foreach (var operation in MinimalRoutes.Walk(root, includeLambdas: true, includeLocalFunctions: true))
            {
                switch (operation)
                {
                    case IVariableDeclaratorOperation declarator when IsVariable(declarator.Symbol) &&
                        declarator.GetVariableInitializer() is { } initializer:
                        yield return initializer.Value;
                        break;
                    case IAssignmentOperation { Target: ILocalReferenceOperation local } assignment when IsVariable(local.Local):
                        yield return assignment.Value;
                        break;
                    case IAssignmentOperation { Target: IParameterReferenceOperation parameter } assignment when IsVariable(parameter.Parameter):
                        yield return assignment.Value;
                        break;
                }
            }

            bool IsVariable(ISymbol symbol) => SymbolEqualityComparer.Default.Equals(symbol, variable);
        }

        private static IMethodSymbol Implementation(IMethodSymbol method) =>
            (method.PartialImplementationPart ?? method).OriginalDefinition;

        private IEnumerable<IOperation> ReturnedValues(IMethodSymbol method)
        {
            foreach (var reference in Implementation(method).DeclaringSyntaxReferences)
            {
                var syntax = reference.GetSyntax();
                IOperation? body = context.GetDeclaringSemanticModel(syntax.SyntaxTree)?.GetOperation(syntax) switch
                {
                    IMethodBodyOperation declaration => declaration.BlockBody ?? declaration.ExpressionBody,
                    ILocalFunctionOperation local => local.Body,
                    IAnonymousFunctionOperation lambda => lambda.Body,
                    _ => null
                };
                if (body == null)
                    continue;

                foreach (var operation in MinimalRoutes.Walk(body, includeLambdas: false))
                {
                    if (operation is IReturnOperation { ReturnedValue: { } value })
                        yield return value;
                }
            }
        }

        private void AddMembers(ITypeSymbol type, SerializationAdapter.BindDirection direction, HandlerSite site)
        {
            foreach (var (memberId, contract) in SerializationAdapter.BoundMembers(type, direction, context, _boundMembers))
                AddFact(memberId, contract, site);
        }

        private void AddFact(ISymbol member, string contract, HandlerSite site)
        {
            if (context.MakeSymbolId(member.OriginalDefinition) is { } memberId)
                AddFact(memberId, contract, site);
        }

        private void AddFact(string memberId, string contract, HandlerSite site)
        {
            if (site.Location.path is { } documentPath && _added.Add((memberId, contract, documentPath)))
                annotations.Add(new AnnotationRecord(memberId, SerializationAdapter.SerializationContract, contract, documentPath));
        }

        private IEnumerable<ITypeSymbol> BodyTypes(ITypeSymbol returnType)
        {
            var pending = new Stack<ITypeSymbol>();
            pending.Push(returnType);
            while (pending.TryPop(out var type))
            {
                var writesItself = type.AllInterfaces.Any(contract => SelfWritingResults.Any(name => FrameworkTypes.Is(contract, name)));
                if (type is INamedTypeSymbol named &&
                    (ValueWrappers.Any(name => FrameworkTypes.Is(named, name)) || writesItself && !context.IsSolutionSymbol(named)))
                {
                    foreach (var argument in named.TypeArguments)
                        pending.Push(argument);
                }
                else if (!writesItself)
                {
                    yield return type;
                }
            }
        }
    }
}
