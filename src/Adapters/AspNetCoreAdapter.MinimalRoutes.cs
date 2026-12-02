using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Adapters;

public sealed partial class AspNetCoreAdapter
{
    private sealed class MinimalRoutes(AdapterExtractionContext context, List<EdgeRecord> edges)
    {
        private const int MaxDepth = 32;
        private const int MaxValueDepth = 128;
        private const int MaxSteps = 4096;
        private readonly Dictionary<IMethodSymbol, Body?> _bodies = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol, Summary> _summaries = new(SymbolEqualityComparer.Default);

        public sealed class Body(ISymbol owner, IOperation[] roots)
        {
            public ISymbol Owner { get; } = owner;
            public IOperation[] Roots { get; } = roots;
            public List<IInvocationOperation> Calls { get; } = [];
            public Dictionary<ILocalSymbol, IOperation> Initializers { get; } = new(SymbolEqualityComparer.Default);
            public HashSet<IParameterSymbol> EndpointParameters { get; } = new(SymbolEqualityComparer.Default);
        }

        private sealed record Frame(Body Body, Dictionary<IParameterSymbol, Value>? Bindings = null);
        private sealed record Value(IOperation Operation, Frame Frame);
        private sealed record Summary(IInvocationOperation[] Routes, IInvocationOperation[] Calls);
        private sealed record Evaluation(string[] Prefix, string Template, string[] Verbs, IOperation? Handler, bool Deferred);
        private enum ValueKind { Prefix, Text, Verb, Verbs, Handler }

        private sealed class Budget
        {
            public int Steps;
            public bool Deferred;
            public HashSet<IMethodSymbol> Methods { get; } = new(SymbolEqualityComparer.Default);
            public HashSet<IFieldSymbol> Fields { get; } = new(SymbolEqualityComparer.Default);
        }

        public static Body CreateBody(ISymbol owner, IOperation[] roots)
        {
            // A C# 14 extension method body uses the block member's parameters.
            var declaredMethod = roots.OfType<IMethodBodyOperation>()
                .Select(root => root.SemanticModel?.GetDeclaredSymbol(root.Syntax))
                .OfType<IMethodSymbol>().FirstOrDefault();
            var body = new Body(declaredMethod ?? owner, roots);
            var writes = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            foreach (var operation in roots.SelectMany(root => root.DescendantsAndSelf()))
            {
                switch (operation)
                {
                    case IVariableDeclaratorOperation { Initializer.Value: { } initializer } local:
                        body.Initializers[local.Symbol] = initializer;
                        break;
                    case ILocalReferenceOperation local when OperationShapeExtractor.ClassifyAccess(local, owner).Writes:
                        writes.Add(local.Local);
                        break;
                    case IInvocationOperation call:
                        body.Calls.Add(call);
                        if (Kind(call) == FrameworkCall.UseEndpoints &&
                            UnwrapHandler(Argument(call, 1)) is IAnonymousFunctionOperation lambda)
                            body.EndpointParameters.Add(lambda.Symbol.Parameters[0].OriginalDefinition);
                        break;
                }
            }

            foreach (var local in writes)
                body.Initializers.Remove(local);
            return body;
        }

        public void Record(IInvocationOperation call, Body body)
        {
            var frame = new Frame(body);
            if (Kind(call) == FrameworkCall.Route)
            {
                Emit(EvaluateRoute(call, frame), call);
                return;
            }

            if (CanInline(call))
                Inline(call, frame, call, new Budget(), 0, []);
        }

        private static FrameworkCall Kind(IInvocationOperation call) => ClassifyCall(call.TargetMethod, false, true);

        private static IMethodSymbol Definition(IInvocationOperation call) =>
            (call.TargetMethod.ReducedFrom ?? call.TargetMethod).OriginalDefinition;

        private static IOperation? Argument(IInvocationOperation call, int ordinal)
        {
            if (call.TargetMethod.ReducedFrom != null)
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
                switch (operation)
                {
                    case IConversionOperation conversion:
                        operation = conversion.Operand;
                        break;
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
            var prefix = (string[]?)Read(0, ValueKind.Prefix) ?? ["?"];
            var template = method.Parameters.Length == 2 ? "{*path:nonfile}" :
                (string?)Read(1, ValueKind.Text) ?? "?";
            string[] verbs = method.Name switch
            {
                "Map" or "MapFallback" => ["ANY"],
                "MapMethods" => (string[]?)Read(2, ValueKind.Verbs) ?? ["?"],
                _ => [method.Name[3..].ToUpperInvariant()]
            };
            var handler = (IOperation?)Read(method.Parameters.Length - 1, ValueKind.Handler);
            return new Evaluation(prefix, template, verbs, handler, deferred);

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
                    if (IsBodyParameter(parameter, frame.Body.Owner))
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
            if (!method.IsExtensionMethod || context.IsSolutionSymbol(method))
                return false;

            if (Kind(call) == FrameworkCall.AddEndpointFilter &&
                FrameworkTypes.Is(method.Parameters[0].Type, "Microsoft.AspNetCore.Routing.RouteGroupBuilder"))
                return true;

            return method.ReturnType is ITypeParameterSymbol parameter && method.Parameters.Length > 0 &&
                SymbolEqualityComparer.Default.Equals(parameter, method.Parameters[0].Type) &&
                HasConventionConstraint(parameter);
        }

        private static bool HasConventionConstraint(ITypeParameterSymbol parameter) =>
            parameter.ConstraintTypes.Any(type =>
                FrameworkTypes.Is(type, EndpointRouteBuilder) ||
                FrameworkTypes.Is(type, "Microsoft.AspNetCore.Builder.IEndpointConventionBuilder") ||
                type.AllInterfaces.Any(contract => FrameworkTypes.Is(contract, EndpointRouteBuilder) ||
                    FrameworkTypes.Is(contract, "Microsoft.AspNetCore.Builder.IEndpointConventionBuilder")) ||
                type is ITypeParameterSymbol nested && HasConventionConstraint(nested));

        private static bool IsBodyParameter(IParameterSymbol parameter, ISymbol owner) =>
            owner is IMethodSymbol method &&
            (method.Parameters.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, parameter)) ||
             SymbolEqualityComparer.Default.Equals(method.ContainingType.ExtensionParameter?.OriginalDefinition, parameter) ||
             SymbolEqualityComparer.Default.Equals(method.PartialDefinitionPart?.Parameters.ElementAtOrDefault(parameter.Ordinal),
                 parameter));

        private bool CanInline(IInvocationOperation call)
        {
            var method = Definition(call);
            return context.IsSolutionSymbol(method) && !ExtractionUtils.IsDispatchPoint(method) &&
                !method.IsAbstract && method.ContainingType.TypeKind != TypeKind.Interface;
        }

        private Body? GetBody(IMethodSymbol method)
        {
            if (_bodies.TryGetValue(method, out var body))
                return body;

            var implementation = method.PartialImplementationPart ?? method;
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
                body = CreateBody(owner, [executable]);
                break;
            }

            _bodies.Add(method, body);
            return body;
        }

        private static Frame Bind(IInvocationOperation call, Frame caller, Body body)
        {
            var method = Definition(call);
            var bindings = new Dictionary<IParameterSymbol, Value>(SymbolEqualityComparer.Default);
            foreach (var argument in call.Arguments)
            {
                if (argument.Parameter is not { } parameter)
                    continue;

                var original = call.TargetMethod.ReducedFrom == null ? parameter.OriginalDefinition :
                    method.Parameters.FirstOrDefault(candidate => candidate.Name == parameter.Name);
                if (original != null)
                    BindParameter(original, argument.Value);
            }

            if (call.TargetMethod.ReducedFrom != null && call.Instance is { } reducedReceiver)
                BindParameter(method.Parameters[0], reducedReceiver);

            if (body.Owner.ContainingType.ExtensionParameter is { } receiver && call.Instance is { } instance)
                bindings[receiver.OriginalDefinition] = new Value(instance, caller);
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

        private static IEnumerable<IOperation> Walk(IOperation root, bool includeLambdas)
        {
            var pending = new Stack<IOperation>();
            pending.Push(root);
            while (pending.TryPop(out var operation))
            {
                yield return operation;
                if (operation is ILocalFunctionOperation || !includeLambdas && operation is IAnonymousFunctionOperation)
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
            foreach (var call in body.Roots.SelectMany(root => Walk(root, includeLambdas: true)).OfType<IInvocationOperation>())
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

        // Return false only when the method and its reachable helpers have no deferred calls.
        private bool Inline(IInvocationOperation call, Frame caller, IInvocationOperation site, Budget budget,
            int depth, Frame[] earlierCallers)
        {
            var method = Definition(call);
            if (!AllowsSummary(method))
                return false;
            if (depth >= MaxDepth || ++budget.Steps > MaxSteps || !budget.Methods.Add(method))
                return true;

            try
            {
                if (GetBody(method) is not { } body)
                    return false;

                var summary = GetSummary(method, body);
                if (summary.Routes.Length == 0 && summary.Calls.Length == 0)
                    return false;

                var frame = Bind(call, caller, body);
                var earlierFrames = earlierCallers.Select(earlier => Bind(call, earlier, body)).ToArray();
                foreach (var route in summary.Routes)
                {
                    if (++budget.Steps > MaxSteps)
                        return true;
                    // Keep the route at an inner site if its values resolve in that body.
                    if (earlierFrames.All(earlier => EvaluateRoute(route, earlier).Deferred))
                        Emit(EvaluateRoute(route, frame), site);
                }

                var innerCallers = earlierFrames.Append(new Frame(body)).ToArray();
                var candidates = new List<IInvocationOperation>();
                foreach (var next in summary.Calls)
                {
                    if (Inline(next, frame, site, budget, depth + 1, innerCallers))
                        candidates.Add(next);
                }

                if (candidates.Count < summary.Calls.Length)
                    _summaries[method] = summary with { Calls = candidates.ToArray() };
                return summary.Routes.Length > 0 || candidates.Count > 0;
            }
            finally
            {
                budget.Methods.Remove(method);
            }
        }

        private void Emit(Evaluation route, IInvocationOperation site)
        {
            if (route.Deferred || route.Handler == null || route.Verbs.Length == 0)
                return;

            var location = context.LocationResolver.Resolve(site.Syntax.GetLocation());
            var template = "/" + string.Join("/", route.Prefix.Append(route.Template)
                .Select(part => part.Trim('/')).Where(part => part.Length != 0));
            foreach (var target in HandlerTargets(route.Handler).Distinct<IMethodSymbol>(SymbolEqualityComparer.Default))
            {
                if (!context.IsSolutionSymbol(target) || context.MakeSymbolId(target) is not { } targetId)
                    continue;

                foreach (var verb in route.Verbs.Distinct(StringComparer.Ordinal))
                    edges.Add(context.MakeEdge($"{GraphNodeIds.RoutePrefix}{verb} {template}", targetId,
                        nameof(EdgeKind.RoutesTo), Provenance.FrameworkDerived, AdapterVersion, location,
                        sourceIsBoundary: true));
            }
        }

        private IEnumerable<IMethodSymbol> HandlerTargets(IOperation handler)
        {
            if (handler is IMethodReferenceOperation { Method: { MethodKind: not MethodKind.LocalFunction } named })
                return [named];

            var budget = new Budget();
            return handler switch
            {
                IAnonymousFunctionOperation lambda => CollectTargets(lambda.Body, budget, 0),
                IMethodReferenceOperation local => CollectLocalTargets(local.Method, budget, 0),
                _ => []
            };
        }

        private IEnumerable<IMethodSymbol> CollectTargets(IOperation root, Budget budget, int depth)
        {
            if (context.GetDeclaringSemanticModel(root.Syntax.SyntaxTree) is not { } model ||
                depth >= MaxDepth || ++budget.Steps > MaxSteps)
                yield break;

            foreach (var target in OperationShapeExtractor.CollectCallTargets(Operations(), model))
            {
                if (target.MethodKind != MethodKind.LocalFunction)
                {
                    yield return target;
                    continue;
                }

                foreach (var nested in CollectLocalTargets(target, budget, depth + 1))
                    yield return nested;
            }

            IEnumerable<IOperation> Operations()
            {
                foreach (var operation in Walk(root, includeLambdas: true))
                {
                    if (++budget.Steps > MaxSteps)
                        yield break;
                    yield return operation;
                }
            }
        }

        private IEnumerable<IMethodSymbol> CollectLocalTargets(IMethodSymbol method, Budget budget, int depth)
        {
            if (depth >= MaxDepth || !budget.Methods.Add(method.OriginalDefinition) ||
                GetBody(method.OriginalDefinition) is not { } body)
                yield break;

            foreach (var root in body.Roots)
            foreach (var target in CollectTargets(root, budget, depth))
                yield return target;
        }
    }
}
