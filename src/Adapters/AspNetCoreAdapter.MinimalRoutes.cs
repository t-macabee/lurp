using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

public sealed partial class AspNetCoreAdapter
{
    internal static readonly AsyncLocal<Action<IMethodSymbol>?> BuiltBodyProbe = new();

    private sealed class MinimalRoutes(AdapterExtractionContext context, List<EdgeRecord> edges, HandlerContracts contracts)
    {
        private const int MaxDepth = 32;
        private const int MaxValueDepth = 128;
        private const int MaxSteps = 4096;
        private readonly Dictionary<IMethodSymbol, Body?> _bodies = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol, Summary> _summaries = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol, bool> _reachesDeferredRoute = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol, Compilation?> _declaringCompilations = new(SymbolEqualityComparer.Default);

        public sealed class Body(ISymbol owner, IOperation[] roots)
        {
            public ISymbol Owner { get; } = owner;
            public IOperation[] Roots { get; } = roots;
            public List<IInvocationOperation> Calls { get; } = [];
            public Dictionary<ILocalSymbol, IOperation> Initializers { get; } = new(SymbolEqualityComparer.Default);
            public HashSet<IParameterSymbol> EndpointParameters { get; } = new(SymbolEqualityComparer.Default);
            public HashSet<IParameterSymbol> LocalFunctionParameters { get; } = new(SymbolEqualityComparer.Default);
        }

        private sealed record Frame(Body Body, Dictionary<IParameterSymbol, Value>? Bindings = null);
        private sealed record Value(IOperation Operation, Frame Frame);
        private sealed record Summary(IInvocationOperation[] Routes, IInvocationOperation[] Calls);
        private sealed record Evaluation(string[] Prefix, string Template, string[] Verbs, IOperation? Handler, bool IsRequestDelegate, bool Deferred);
        private enum ValueKind { Prefix, Text, Verb, Verbs, Handler }

        private sealed class Budget
        {
            public int Steps;
            public bool Deferred;
            public HashSet<IMethodSymbol> Methods { get; } = new(SymbolEqualityComparer.Default);
            public HashSet<IFieldSymbol> Fields { get; } = new(SymbolEqualityComparer.Default);
        }

        public static BodyBuilder CreateBodyBuilder(ISymbol owner, IOperation[] roots)
        {
            return new BodyBuilder(owner, roots);
        }

        public sealed class BodyBuilder
        {
            private readonly ISymbol _owner;
            private readonly Body _body;
            private readonly HashSet<ILocalSymbol> _writes = new(SymbolEqualityComparer.Default);

            internal BodyBuilder(ISymbol owner, IOperation[] roots)
            {
                _owner = owner;
                var declaredMethod = roots.OfType<IMethodBodyOperation>()
                    .Select(root => root.SemanticModel?.GetDeclaredSymbol(root.Syntax))
                    .OfType<IMethodSymbol>().FirstOrDefault();
                _body = new Body(declaredMethod ?? owner, roots);
            }

            public void Observe(IOperation operation)
            {
                switch (operation)
                {
                    case IVariableDeclaratorOperation { Initializer.Value: { } initializer } local:
                        _body.Initializers[local.Symbol] = initializer;
                        break;
                    case ILocalReferenceOperation local when OperationShapeExtractor.ClassifyAccess(local, _owner).Writes:
                        _writes.Add(local.Local);
                        break;
                    case IInvocationOperation call:
                        _body.Calls.Add(call);
                        if (Kind(call) == FrameworkCall.UseEndpoints &&
                            UnwrapHandler(Argument(call, 1)) is IAnonymousFunctionOperation lambda)
                            _body.EndpointParameters.Add(lambda.Symbol.Parameters[0].OriginalDefinition);
                        break;
                    case ILocalFunctionOperation localFunction:
                        foreach (var parameter in localFunction.Symbol.Parameters)
                            _body.LocalFunctionParameters.Add(parameter.OriginalDefinition);
                        break;
                }
            }

            public Body Complete()
            {
                foreach (var local in _writes)
                    _body.Initializers.Remove(local);
                return _body;
            }
        }

        // Reuse a main-walk body only when it holds the method's own body. Another root of the
        // same owner (a parameter default of a partial definition part) is not the inlined body.
        public void Register(Body body)
        {
            if (body.Owner is IMethodSymbol method && body.Roots.Any(root => root is IMethodBodyOperation))
                _bodies.TryAdd(BodyKey(method), body);
        }

        // A call binds the definition part of a partial method; its body is the implementation part.
        private static IMethodSymbol BodyKey(IMethodSymbol method) =>
            (method.PartialImplementationPart ?? method).OriginalDefinition;

        public void Record(IInvocationOperation call, Body body, FrameworkCall kind, string ownerId)
        {
            var frame = new Frame(body);
            if (kind == FrameworkCall.Route)
            {
                Emit(EvaluateRoute(call, frame), SiteOf(call, ownerId));
                return;
            }

            if (CanInline(call) && ReachesDeferredRoute(Definition(call)))
                Inline(call, frame, SiteOf(call, ownerId), new Budget(), 0, []);
        }

        private HandlerSite SiteOf(IInvocationOperation call, string ownerId) =>
            new(ownerId, context.LocationResolver.Resolve(call.Syntax.GetLocation()));

        private static FrameworkCall Kind(IInvocationOperation call) => ClassifyCall(call.TargetMethod, false, true);

        private static IMethodSymbol Definition(IInvocationOperation call) =>
            (call.TargetMethod.ReducedFrom ?? call.TargetMethod).OriginalDefinition;

        // Read an argument by its receiver-first ordinal (see ReceiverFirstParameters). A call to an
        // extension block member gives its receiver in Instance, and its own arguments start at 0.
        private static IOperation? Argument(IInvocationOperation call, int ordinal)
        {
            if (HasBlockReceiver(call.TargetMethod))
            {
                if (ordinal == 0)
                    return call.Instance;
                ordinal--;
            }

            return call.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == ordinal)?.Value;
        }

        private static IOperation? UnwrapHandler(IOperation? operation)
        {
            while (true)
            {
                operation = ExtractionUtils.WithoutConversions(operation);
                switch (operation)
                {
                    case IParenthesizedOperation parenthesized:
                        operation = parenthesized.Operand;
                        break;
                    case IDelegateCreationOperation creation:
                        operation = creation.Target;
                        break;
                    default:
                        return operation;
                }
            }
        }

        private Evaluation EvaluateRoute(IInvocationOperation call, Frame frame)
        {
            var deferred = false;
            var method = Definition(call);
            var parameters = ReceiverFirstParameters(method);
            var parameterCount = parameters.Length;
            var prefix = (string[]?)Read(0, ValueKind.Prefix) ?? ["?"];
            var template = parameterCount == 2 ? "{*path:nonfile}" :
                (string?)Read(1, ValueKind.Text) ?? "?";
            string[] verbs = method.Name switch
            {
                "Map" or "MapFallback" => ["ANY"],
                "MapMethods" => (string[]?)Read(2, ValueKind.Verbs) ?? ["?"],
                _ => [method.Name[3..].ToUpperInvariant()]
            };
            var handler = (IOperation?)Read(parameterCount - 1, ValueKind.Handler);
            var isRequestDelegate = FrameworkTypes.Is(parameters[^1].Type, RequestDelegate);
            return new Evaluation(prefix, template, verbs, handler, isRequestDelegate, deferred);

            object? Read(int position, ValueKind kind)
            {
                var budget = new Budget();
                var value = Evaluate(Argument(call, position), frame, kind, budget, 0);
                deferred |= budget.Deferred;
                return value;
            }
        }

        private object? Evaluate(IOperation? operation, Frame frame, ValueKind kind, Budget budget, int depth)
        {
            if (operation == null || depth >= MaxValueDepth || ++budget.Steps > MaxSteps)
                return null;

            if (kind == ValueKind.Prefix)
            {
                if (FrameworkTypes.DerivesFrom(operation.Type, "Microsoft.AspNetCore.Builder.WebApplication"))
                    return Array.Empty<string>();

                if (operation is IInvocationOperation call)
                {
                    if (Kind(call) == FrameworkCall.MapGroup)
                    {
                        var prefix = (string[]?)Evaluate(Argument(call, 0), frame, kind, budget, depth + 1) ?? ["?"];
                        var text = (string?)Evaluate(Argument(call, 1), frame, ValueKind.Text, budget, depth + 1) ?? "?";
                        return prefix.Append(text).ToArray();
                    }

                    if (IsConvention(call))
                        return Evaluate(Argument(call, 0), frame, kind, budget, depth + 1);

                    return EvaluateReturns(call, frame, budget, depth + 1);
                }
            }

            if (kind is ValueKind.Text or ValueKind.Verb && operation.ConstantValue is { HasValue: true, Value: string textValue })
                return textValue;

            switch (operation)
            {
                case IConversionOperation conversion:
                    return Evaluate(conversion.Operand, frame, kind, budget, depth + 1);
                case IParenthesizedOperation parenthesized:
                    return Evaluate(parenthesized.Operand, frame, kind, budget, depth + 1);
                case IDelegateCreationOperation creation when kind == ValueKind.Handler:
                    return Evaluate(creation.Target, frame, kind, budget, depth + 1);
                case ILocalReferenceOperation local when frame.Body.Initializers.TryGetValue(local.Local, out var initializer):
                    return Evaluate(initializer, frame, kind, budget, depth + 1);
                case IParameterReferenceOperation reference:
                    var parameter = reference.Parameter.OriginalDefinition;
                    if (kind == ValueKind.Prefix && frame.Body.EndpointParameters.Contains(parameter))
                        return Array.Empty<string>();
                    if (frame.Bindings?.TryGetValue(parameter, out var bound) == true)
                        return Evaluate(bound.Operation, bound.Frame, kind, budget, depth + 1);
                    if (IsBodyParameter(parameter, frame.Body))
                        budget.Deferred = true;
                    return null;
                case IFieldReferenceOperation { Field.IsStatic: true, Field.IsReadOnly: true } field
                    when kind is ValueKind.Text or ValueKind.Verb or ValueKind.Verbs:
                    if (kind == ValueKind.Verb && FrameworkTypes.Is(field.Field.ContainingType, "Microsoft.AspNetCore.Http.HttpMethods"))
                        return field.Field.Name.ToUpperInvariant();
                    if (ReadFieldInitializer(field.Field, context, budget.Fields) is not { } value)
                        return null;
                    try
                    {
                        return Evaluate(value, frame, kind, budget, depth + 1);
                    }
                    finally
                    {
                        budget.Fields.Remove(field.Field.OriginalDefinition);
                    }
            }

            return kind switch
            {
                ValueKind.Verbs => EvaluateVerbs(operation, frame, budget, depth + 1),
                ValueKind.Handler when operation is IMethodReferenceOperation or IAnonymousFunctionOperation => operation,
                _ => null
            };
        }

        private string[]? EvaluateVerbs(IOperation operation, Frame frame, Budget budget, int depth)
        {
            if (operation is IInvocationOperation { TargetMethod: { Name: "Empty", Parameters.Length: 0 } method } &&
                method.ContainingType.SpecialType == SpecialType.System_Array &&
                method.TypeArguments is [{ SpecialType: SpecialType.System_String }])
                return [];

            var elements = operation switch
            {
                IArrayCreationOperation { Initializer: { } initializer } => initializer.ElementValues,
                ICollectionExpressionOperation collection => collection.Elements,
                _ => default
            };
            if (elements.IsDefault)
                return null;

            var verbs = new List<string>();
            foreach (var element in elements)
            {
                if (budget.Steps >= MaxSteps)
                    return null;
                if (element is ISpreadOperation spread)
                {
                    verbs.AddRange((string[]?)Evaluate(spread.Operand, frame, ValueKind.Verbs, budget, depth) ?? ["?"]);
                    continue;
                }

                var text = (string?)Evaluate(element, frame, ValueKind.Verb, budget, depth);
                verbs.Add(string.IsNullOrWhiteSpace(text) ? "?" : text.ToUpperInvariant());
            }

            return verbs.ToArray();
        }

        private bool IsConvention(IInvocationOperation call)
        {
            var method = Definition(call);
            if (!(method.IsExtensionMethod || HasBlockReceiver(method)) || context.IsSolutionSymbol(method))
                return false;

            var receiver = ReceiverFirstParameters(method)[0];
            if (Kind(call) == FrameworkCall.AddEndpointFilter &&
                FrameworkTypes.Is(receiver.Type, "Microsoft.AspNetCore.Routing.RouteGroupBuilder"))
                return true;

            return method.ReturnType is ITypeParameterSymbol parameter &&
                SymbolEqualityComparer.Default.Equals(parameter, receiver.Type) &&
                HasConventionConstraint(parameter);
        }

        private static bool HasConventionConstraint(ITypeParameterSymbol parameter) =>
            parameter.ConstraintTypes.Any(type =>
                FrameworkTypes.Is(type, EndpointRouteBuilder) ||
                FrameworkTypes.Is(type, "Microsoft.AspNetCore.Builder.IEndpointConventionBuilder") ||
                type.AllInterfaces.Any(contract => FrameworkTypes.Is(contract, EndpointRouteBuilder) ||
                    FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Builder.IEndpointConventionBuilder")) ||
                type is ITypeParameterSymbol nested && HasConventionConstraint(nested));

        private static bool IsBodyParameter(IParameterSymbol parameter, Body body)
        {
            if (body.LocalFunctionParameters.Contains(parameter))
                return true;

            return body.Owner is IMethodSymbol method &&
                (method.Parameters.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, parameter)) ||
                 SymbolEqualityComparer.Default.Equals(method.ContainingType.ExtensionParameter?.OriginalDefinition, parameter) ||
                 SymbolEqualityComparer.Default.Equals(method.PartialDefinitionPart?.Parameters.ElementAtOrDefault(parameter.Ordinal),
                     parameter));
        }

        private bool CanInline(IInvocationOperation call)
        {
            var method = Definition(call);
            return context.IsSolutionSymbol(method) && !ExtractionUtils.IsDispatchPoint(method) &&
                !method.IsAbstract && method.ContainingType.TypeKind != TypeKind.Interface;
        }

        // D9, P1: Check for route calls in the declaring compilation and its project references.
        // Skip deferred route analysis when this graph has no route calls.
        private bool CanReachRoutes(IMethodSymbol method)
        {
            var definition = BodyKey(method);
            if (!_declaringCompilations.TryGetValue(definition, out var compilation))
            {
                compilation = DeclaringCompilation(definition);
                _declaringCompilations.Add(definition, compilation);
            }

            return compilation != null && ReachesRoutes(compilation, context);
        }

        private Compilation? DeclaringCompilation(IMethodSymbol method)
        {
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                if (context.GetDeclaringCompilation(reference.SyntaxTree) is { } compilation)
                    return compilation;
            }

            return null;
        }

        private Body? GetBody(IMethodSymbol method)
        {
            var implementation = BodyKey(method);
            if (_bodies.TryGetValue(implementation, out var body))
                return body;

            foreach (var reference in implementation.DeclaringSyntaxReferences)
            {
                var syntax = reference.GetSyntax();
                if (context.GetDeclaringSemanticModel(syntax.SyntaxTree) is not { } model)
                    continue;

                var root = model.GetOperation(syntax);
                var executable = root switch
                {
                    IMethodBodyOperation methodBody => methodBody.BlockBody ?? methodBody.ExpressionBody,
                    ILocalFunctionOperation local => local.Body,
                    _ => null
                };
                if (executable == null)
                    continue;

                var owner = model.GetDeclaredSymbol(syntax) as IMethodSymbol ?? implementation;
                var builder = CreateBodyBuilder(owner, [executable]);
                foreach (var operation in executable.DescendantsAndSelf())
                    builder.Observe(operation);
                body = builder.Complete();
                BuiltBodyProbe.Value?.Invoke(owner);
                break;
            }

            _bodies.Add(implementation, body);
            return body;
        }

        private static Frame Bind(IInvocationOperation call, Frame caller, Body body)
        {
            var method = Definition(call);
            if (method.MethodKind == MethodKind.LocalFunction)
                return BindLocalFunction(call, caller);

            var bindings = new Dictionary<IParameterSymbol, Value>(SymbolEqualityComparer.Default);
            foreach (var argument in call.Arguments)
            {
                if (argument.Parameter is not { } parameter)
                    continue;

                BindParameter(parameter.OriginalDefinition, argument.Value);
            }

            if (body.Owner.ContainingType.ExtensionParameter is { } receiver)
            {
                if (call.Instance is { } instance)
                {
                    bindings[receiver.OriginalDefinition] = new Value(instance, caller);
                }
                // A static-form call binds the outer implementation method. The receiver is not a
                // parameter of the block method, so it arrives as argument zero of the outer method.
                else if (body.Owner is IMethodSymbol declaration && !method.ContainingType.IsExtension &&
                    method.Parameters.Length == declaration.Parameters.Length + 1 &&
                    Argument(call, 0) is { } instanceArgument)
                {
                    bindings[receiver.OriginalDefinition] = new Value(instanceArgument, caller);
                }
            }

            return new Frame(body, bindings);

            void BindParameter(IParameterSymbol parameter, IOperation operation)
            {
                // Use the parameter from the declaring model. A project reference can retarget its symbol.
                // The implementation of a partial method can declare a different parameter name.
                var name = method.PartialImplementationPart?.Parameters[parameter.Ordinal].Name ?? parameter.Name;
                if (body.Owner is IMethodSymbol declaration &&
                    declaration.Parameters.FirstOrDefault(candidate => candidate.Name == name) is { } declared)
                    bindings[declared.OriginalDefinition] = new Value(operation, caller);
            }
        }

        // Only the body that declares a local function can call it, so the caller's frame holds the
        // captured locals and parameters. Keep that frame and add the local function's parameters.
        // The local function and its caller share one compilation, so the parameter symbols match.
        private static Frame BindLocalFunction(IInvocationOperation call, Frame caller)
        {
            var bindings = caller.Bindings == null
                ? new Dictionary<IParameterSymbol, Value>(SymbolEqualityComparer.Default)
                : new Dictionary<IParameterSymbol, Value>(caller.Bindings, SymbolEqualityComparer.Default);
            foreach (var argument in call.Arguments)
            {
                if (argument.Parameter is { } parameter)
                    bindings[parameter.OriginalDefinition] = new Value(argument.Value, caller);
            }

            return caller with { Bindings = bindings };
        }

        private string[]? EvaluateReturns(IInvocationOperation call, Frame caller, Budget budget, int depth)
        {
            if (budget.Methods.Count >= MaxDepth || !CanInline(call) || GetBody(Definition(call)) is not { } body)
                return null;
            var method = Definition(call);
            if (!budget.Methods.Add(method))
                return null;

            try
            {
                var frame = Bind(call, caller, body);
                string[]? common = null;
                var allEqual = true;
                foreach (var operation in body.Roots.SelectMany(root => Walk(root, includeLambdas: false)))
                {
                    if (++budget.Steps > MaxSteps)
                        return null;
                    if (operation is not IReturnOperation { ReturnedValue: { } value })
                        continue;

                    var prefix = (string[]?)Evaluate(value, frame, ValueKind.Prefix, budget, depth);
                    if (prefix == null || common != null && !common.SequenceEqual(prefix))
                        allEqual = false;
                    common ??= prefix;
                }

                return allEqual ? common : null;
            }
            finally
            {
                budget.Methods.Remove(method);
            }
        }

        internal static IEnumerable<IOperation> Walk(IOperation root, bool includeLambdas, bool includeLocalFunctions = false)
        {
            var pending = new Stack<IOperation>();
            pending.Push(root);
            while (pending.TryPop(out var operation))
            {
                yield return operation;
                if ((operation is ILocalFunctionOperation && !includeLocalFunctions) ||
                    (!includeLambdas && operation is IAnonymousFunctionOperation))
                    continue;

                foreach (var child in operation.ChildOperations.Reverse())
                    pending.Push(child);
            }
        }

        private static bool AllowsSummary(IMethodSymbol method) =>
            method.Parameters.Length != 0 || method.ContainingType.IsExtension;

        private Summary GetSummary(IMethodSymbol method, Body body)
        {
            if (_summaries.TryGetValue(method, out var summary))
                return summary;

            var frame = new Frame(body);
            var routes = new List<IInvocationOperation>();
            var calls = new List<IInvocationOperation>();
            foreach (var call in body.Roots.SelectMany(root =>
                         Walk(root, includeLambdas: true, includeLocalFunctions: true)).OfType<IInvocationOperation>())
            {
                if (Kind(call) == FrameworkCall.Route)
                {
                    if (EvaluateRoute(call, frame).Deferred)
                        routes.Add(call);
                }
                else if (AllowsSummary(Definition(call)) && CanInline(call))
                {
                    calls.Add(call);
                }
            }

            summary = new Summary(routes.ToArray(), calls.ToArray());
            _summaries.Add(method, summary);
            return summary;
        }

        // A method is worth inlining only when one of its reachable bodies has a deferred mapping
        // call. Resolve that once, for the whole call graph, so a cycle without such a call
        // settles to false once instead of being walked again at every call site.
        private bool ReachesDeferredRoute(IMethodSymbol method)
        {
            if (_reachesDeferredRoute.TryGetValue(method, out var reaches))
                return reaches;

            // Walk only the part of the call graph that is not settled yet. A method that is
            // already in the memo keeps its stored value, so an earlier root does not walk its
            // subgraph again.
            var graph = new Dictionary<IMethodSymbol, Summary>(SymbolEqualityComparer.Default);
            var pending = new Stack<IMethodSymbol>();
            pending.Push(method);
            while (pending.TryPop(out var current))
            {
                if (graph.ContainsKey(current) || _reachesDeferredRoute.ContainsKey(current))
                    continue;

                if (!AllowsSummary(current) || !CanReachRoutes(current) || GetBody(current) is not { } body)
                {
                    graph[current] = new Summary([], []);
                    continue;
                }

                var summary = GetSummary(current, body);
                graph[current] = summary;
                foreach (var next in summary.Calls.Select(Definition))
                {
                    if (!graph.ContainsKey(next) && !_reachesDeferredRoute.ContainsKey(next))
                        pending.Push(next);
                }
            }

            // A method reaches a deferred route when it has one itself or calls a method that
            // does. Seed those and mark callers over the reverse edges, so each method and each
            // call edge is visited once and cycles settle in the same pass.
            var callers = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
            var reachable = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var pendingReachable = new Stack<IMethodSymbol>();
            foreach (var (candidate, summary) in graph)
            {
                if (summary.Routes.Length != 0 && reachable.Add(candidate))
                    pendingReachable.Push(candidate);

                foreach (var next in summary.Calls.Select(Definition))
                {
                    if (!callers.TryGetValue(next, out var list))
                        callers[next] = list = [];
                    list.Add(candidate);

                    // A settled callee already tells whether it reaches a deferred route.
                    if (_reachesDeferredRoute.TryGetValue(next, out var nextReaches) && nextReaches &&
                        reachable.Add(next))
                        pendingReachable.Push(next);
                }
            }

            while (pendingReachable.TryPop(out var current))
            {
                if (!callers.TryGetValue(current, out var currentCallers))
                    continue;
                foreach (var caller in currentCallers)
                {
                    if (reachable.Add(caller))
                        pendingReachable.Push(caller);
                }
            }

            foreach (var candidate in graph.Keys)
                _reachesDeferredRoute[candidate] = reachable.Contains(candidate);
            return _reachesDeferredRoute[method];
        }

        // Emit the routes of a method that reaches a deferred call and recurse into its summary's
        // calls. A method that is not worth inlining, or that the budget stops, contributes nothing.
        private void Inline(IInvocationOperation call, Frame caller, HandlerSite site, Budget budget,
            int depth, Frame[] earlierCallers)
        {
            var method = Definition(call);
            if (!ReachesDeferredRoute(method))
                return;
            if (depth >= MaxDepth || ++budget.Steps > MaxSteps || !budget.Methods.Add(method))
                return;

            try
            {
                var body = GetBody(method)!;
                var summary = GetSummary(method, body);
                var frame = Bind(call, caller, body);
                var earlierFrames = earlierCallers.Select(earlier => Bind(call, earlier, body)).ToArray();
                foreach (var route in summary.Routes)
                {
                    if (++budget.Steps > MaxSteps)
                        return;
                    // Keep the route at an inner site if its values resolve in that body.
                    if (earlierFrames.All(earlier => EvaluateRoute(route, earlier).Deferred))
                        Emit(EvaluateRoute(route, frame), site);
                }

                // The root context of a local function is the root context of the body that declares it.
                var innerCallers = earlierFrames.Append(new Frame(frame.Body)).ToArray();
                foreach (var next in summary.Calls)
                    Inline(next, frame, site, budget, depth + 1, innerCallers);
            }
            finally
            {
                budget.Methods.Remove(method);
            }
        }

        private void Emit(Evaluation route, HandlerSite site)
        {
            if (route.Deferred || route.Handler == null || route.Verbs.Length == 0)
                return;

            if (!route.IsRequestDelegate && HandlerMethod(route.Handler) is { } handler)
                contracts.AddMinimalHandler(handler, route.Verbs, site);

            var template = "/" + string.Join("/", route.Prefix.Append(route.Template)
                .Select(part => part.Trim('/')).Where(part => part.Length != 0));
            foreach (var target in HandlerTargets(route.Handler).Distinct<IMethodSymbol>(SymbolEqualityComparer.Default))
            {
                if (!context.IsSolutionSymbol(target) || context.MakeSymbolId(target) is not { } targetId)
                    continue;

                foreach (var verb in route.Verbs.Distinct(StringComparer.Ordinal))
                    edges.Add(context.MakeEdge($"{GraphNodeIds.RoutePrefix}{verb} {template}", targetId,
                        nameof(EdgeKind.RoutesTo), Provenance.FrameworkDerived, AdapterVersion, site.Location,
                        sourceIsBoundary: true));
            }
        }

        private static IMethodSymbol? HandlerMethod(IOperation handler) => handler switch
        {
            IAnonymousFunctionOperation lambda => lambda.Symbol,
            IMethodReferenceOperation reference => reference.Method,
            _ => null
        };

        private IEnumerable<IMethodSymbol> HandlerTargets(IOperation handler)
        {
            if (handler is IMethodReferenceOperation { Method: { MethodKind: not MethodKind.LocalFunction } named })
                return [named];

            return handler switch
            {
                IAnonymousFunctionOperation lambda => CollectTargets(lambda.Body),
                IMethodReferenceOperation local => CollectLocalTargets(local.Method),
                _ => []
            };
        }

        private IEnumerable<IMethodSymbol> CollectTargets(IOperation root)
        {
            var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            return CollectTargets(new Stack<IOperation>([root]), visited);
        }

        private IEnumerable<IMethodSymbol> CollectLocalTargets(IMethodSymbol method)
        {
            var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { method.OriginalDefinition };
            if (GetBody(method.OriginalDefinition) is not { } body)
                return [];

            return CollectTargets(new Stack<IOperation>(body.Roots.Reverse()), visited);
        }

        // The operation tree is finite, so the visited set is enough to end the walk.
        private IEnumerable<IMethodSymbol> CollectTargets(
            Stack<IOperation> pending, HashSet<IMethodSymbol> visited)
        {
            var operationTargets = new List<OperationShapeExtractor.OperationTarget>();
            var callTargets = new List<IMethodSymbol>();
            while (pending.TryPop(out var operation))
            {
                if (context.GetDeclaringSemanticModel(operation.Syntax.SyntaxTree) is not { } model)
                    continue;

                callTargets.Clear();
                OperationShapeExtractor.CollectCallTargets(operation, model, operationTargets, callTargets);
                foreach (var target in callTargets)
                {
                    if (target.MethodKind != MethodKind.LocalFunction)
                    {
                        yield return target;
                        continue;
                    }

                    if (!visited.Add(target.OriginalDefinition) ||
                        GetBody(target.OriginalDefinition) is not { } local)
                        continue;

                    foreach (var root in local.Roots.Reverse())
                        pending.Push(root);
                }

                // A local function's body is reached only through a call to it, so the
                // visited set also guards recursive local functions.
                if (operation is ILocalFunctionOperation)
                    continue;
                foreach (var child in operation.ChildOperations.Reverse())
                    pending.Push(child);
            }
        }
    }
}
