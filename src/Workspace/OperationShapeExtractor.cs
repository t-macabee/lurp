using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System.Text.Json;
using EdgeKind = Lurp.Storage.EdgeKind;
using Provenance = Lurp.Storage.Provenance;

namespace Lurp.Workspace;

/// <summary>
///     The one member-body pass (S01-F22): it walks the Roslyn operations of every
///     executable root (method, accessor, operator, conversion and destructor bodies,
///     field/property/event initializers, constructor initializers, primary-constructor
///     base arguments, parameter defaults, attribute arguments and top-level statements)
///     and writes <c>Calls</c>, <c>Constructs</c>, <c>Reads</c>, <c>Writes</c>,
///     <c>MethodGroupRef</c>, <c>ExtensionReceiver</c>, <c>Throws</c> and body <c>References</c>, with
///     receiver-type constraints on <c>Calls</c>. D22: an access whose target can dispatch at run
///     time also gets the <c>StaticallyCalls</c> marker. It covers the explicit call shapes and
///     the compiler-lowered ones (method groups, event subscriptions, user-defined
///     operators and conversions, and the implicit invocations behind await, foreach,
///     using, deconstruction, collection initializers, interpolated-string handlers, and
///     the C# pattern, index/range and collection-expression shapes). Event references
///     are <c>Reads</c> or <c>Writes</c> to the event. Await, foreach and deconstruction
///     read their bound members from Roslyn's binding APIs (<c>GetAwaitExpressionInfo</c>,
///     <c>GetForEachStatementInfo</c> and <c>GetDeconstructionInfo</c>). An operation that
///     does not bind (<c>IInvalidOperation</c>) or binds late (<c>dynamic</c>) is recorded
///     as binding incompleteness.
///     B30 type uses (<c>is</c> and type patterns, explicit casts, <c>default(T)</c>,
///     <c>sizeof</c>, array creation, local declarations, <c>catch</c> types, method and
///     constructor type arguments) are <c>References</c> to the type and to the types
///     nested inside it; <c>typeof</c> is left to <c>ReflectionTypeRef</c>.
///     A generic call whose type parameter declares activation of its type argument also writes
///     <c>convention</c> <c>Constructs</c> and <c>Calls</c> edges (T07, <see cref="AddDeclaredActivation" />).
///     The roots and their owners come from <see cref="ExecutableRoots" /> (D8, D20).
/// </summary>
internal sealed class OperationShapeExtractor(MemberEdgeExtractionContext context) : IMemberEdgeExtractor
{
    private readonly Dictionary<InvocationExpressionSyntax, bool> _nameOfInvocations = new();
    private Action<string, ISymbol, AccessorAccess>? _bodyTargetObserver;
    private bool _suppressEdgeConstruction;

    List<EdgeRecord> IMemberEdgeExtractor.Extract()
    {
        var consumer = new OperationShapeBodyConsumer(this);
        var pass = new ExecutableBodyPass(context.Inputs);
        var registration = pass.Add(consumer);
        pass.Run();
        ExecutableBodyPass.ThrowIfFailed(registration);
        return consumer.Edges;
    }

    internal void ExtractAttribute(ISymbol owner, AttributeData attribute, List<EdgeRecord> edges)
    {
        var ownerId = context.MakeOwnerId(owner);
        if (ownerId == null)
            return;

        var syntax = owner is IAssemblySymbol
            ? attribute.ApplicationSyntaxReference?.GetSyntax()
            : context.DeclaringSyntaxOrContainingType(owner);
        ExtractAttribute(owner, attribute, ownerId, syntax, edges);
    }

    internal void ExtractBodyRoot(
        ExecutableBodyRoot root, List<EdgeRecord> edges, Action<string, ISymbol, AccessorAccess>? onBodyTarget,
        bool targetOnly = false)
    {
        var ownerId = context.MakeSymbolId(root.Owner);
        if (ownerId == null)
            return;

        var node = root.Node;
        var model = root.Model;

        var previousObserver = _bodyTargetObserver;
        var previousSuppressEdgeConstruction = _suppressEdgeConstruction;
        _bodyTargetObserver = onBodyTarget;
        _suppressEdgeConstruction = targetOnly && onBodyTarget != null;
        try
        {
            if (node is ConstructorInitializerSyntax ctorInitializer &&
                model.GetSymbolInfo(ctorInitializer).Symbol is IMethodSymbol initializerTarget)
                AddCall(ownerId, initializerTarget, ctorInitializer, edges);

            if (node is PrimaryConstructorBaseTypeSyntax primaryBase)
                AddPrimaryBaseConstructor(ownerId, primaryBase, model, edges);

            Walk(root.Operations, root.Owner, ownerId, model, edges);
        }
        finally
        {
            _bodyTargetObserver = previousObserver;
            _suppressEdgeConstruction = previousSuppressEdgeConstruction;
        }
    }

    private void Walk(
        IEnumerable<IOperation> operations,
        ISymbol owner,
        string ownerId,
        SemanticModel model,
        List<EdgeRecord> edges)
    {
        var targets = new List<OperationTarget>();
        foreach (var operation in operations)
        {
            switch (operation)
            {
                // A binding that failed (missing member, overload resolution failure)
                // or that binds at run time (dynamic) has no target the graph can name.
                // A nameof argument is a compile-time name, not a binding.
                case IInvalidOperation when !NameOfReflectionExtractor.IsInsideNameOf(operation.Syntax, model, _nameOfInvocations):
                case IDynamicInvocationOperation:
                case IDynamicIndexerAccessOperation:
                case IDynamicMemberReferenceOperation when operation.Parent is not IDynamicInvocationOperation:
                    context.RecordUnresolvedBinding(model.GetSymbolInfo(operation.Syntax), operation.Syntax, model);
                    break;

                // C#: a dynamic object creation fixes the created type at compile time; only the
                // constructor binds at run time, so the call is recorded as binding incompleteness.
                case IDynamicObjectCreationOperation dynamicCreation:
                    if (dynamicCreation.Type is { } dynamicType)
                    {
                        AddConstructs(ownerId, dynamicType, operation.Syntax, edges);
                        foreach (var nestedType in ExtractionUtils.NestedTypeUses(dynamicType))
                            AddTypeUses(ownerId, nestedType, operation.Syntax, edges);
                    }

                    context.RecordUnresolvedBinding(model.GetSymbolInfo(operation.Syntax), operation.Syntax, model);
                    break;

                // D35: an interpolated-string handler creation is an object creation like any other.
                case IObjectCreationOperation creation:
                    if (creation.Type is { } createdType)
                    {
                        AddConstructs(ownerId, createdType, operation.Syntax, edges);
                        foreach (var nestedType in ExtractionUtils.NestedTypeUses(createdType))
                            AddTypeUses(ownerId, nestedType, operation.Syntax, edges);
                    }

                    AddLazyActivation(ownerId, creation, edges);
                    break;

                case IThrowOperation { Exception: { } thrown }:
                    AddThrows(ownerId, thrown, operation.Syntax, edges);
                    break;

                case IPropertyReferenceOperation propertyReference:
                    AddMemberAccess(owner, ownerId, propertyReference.Property, propertyReference, model, edges);
                    AddStaticReceiverReference(ownerId, operation, propertyReference.Property, model, edges);
                    break;

                case IFieldReferenceOperation fieldReference:
                    AddMemberAccess(owner, ownerId, fieldReference.Field, fieldReference, model, edges);
                    AddStaticReceiverReference(ownerId, operation, fieldReference.Field, model, edges);
                    break;

                case IEventReferenceOperation eventReference:
                    AddMemberAccess(owner, ownerId, eventReference.Event, operation, model, edges);
                    AddStaticReceiverReference(ownerId, operation, eventReference.Event, model, edges);
                    break;

                case IRecursivePatternOperation recursivePattern:
                    AddTypeUses(ownerId, recursivePattern.MatchedType, operation.Syntax, edges);
                    break;

                case ICollectionExpressionOperation { ConstructMethod: { MethodKind: MethodKind.Constructor } constructor }:
                    AddConstructs(ownerId, constructor.ContainingType, operation.Syntax, edges);
                    break;

                // B30: every source type named in a body is a References target;
                // typeof is left to ReflectionTypeRef.
                case IIsTypeOperation isType:
                    AddTypeUses(ownerId, isType.TypeOperand, operation.Syntax, edges);
                    break;

                case IDeclarationPatternOperation declarationPattern:
                    AddTypeUses(ownerId, declarationPattern.MatchedType, operation.Syntax, edges);
                    break;

                case ITypePatternOperation typePattern:
                    AddTypeUses(ownerId, typePattern.MatchedType, operation.Syntax, edges);
                    break;

                case ISizeOfOperation sizeOf:
                    AddTypeUses(ownerId, sizeOf.TypeOperand, operation.Syntax, edges);
                    break;

                case IArrayCreationOperation arrayCreation:
                    AddTypeUses(ownerId, arrayCreation.Type, operation.Syntax, edges);
                    break;

                case IVariableDeclaratorOperation declarator:
                    AddTypeUses(ownerId, declarator.Symbol.Type, operation.Syntax, edges);
                    break;

                case ICatchClauseOperation catchClause:
                    AddTypeUses(ownerId, catchClause.ExceptionType, operation.Syntax, edges);
                    AddCatch(ownerId, catchClause, operation.Syntax, model, edges);
                    break;

                case IDefaultValueOperation defaultValue when defaultValue.Syntax is DefaultExpressionSyntax:
                    AddTypeUses(ownerId, defaultValue.Type, operation.Syntax, edges);
                    break;

                // B58: a local function is not a snapshot symbol, so the enclosing member
                // names the types in its signature.
                case ILocalFunctionOperation localFunction:
                    foreach (var parameter in localFunction.Symbol.Parameters)
                        AddTypeUses(ownerId, parameter.Type, operation.Syntax, edges);
                    AddTypeUses(ownerId, localFunction.Symbol.ReturnType, operation.Syntax, edges);
                    break;

                // D12, D136: a lambda or anonymous method depends on the type of each parameter and on
                // its return type, written or inferred, so a syntax-only rewrite changes no fact.
                case IAnonymousFunctionOperation anonymousFunction:
                    foreach (var parameter in anonymousFunction.Symbol.Parameters)
                        AddTypeUses(ownerId, parameter.Type, operation.Syntax, edges);
                    AddTypeUses(ownerId, anonymousFunction.Symbol.ReturnType, operation.Syntax, edges);
                    break;
            }

            CollectOperationTargets(operation, model, targets);
            foreach (var (symbol, syntax, kind) in targets)
            {
                switch (kind)
                {
                    case OperationTargetKind.Invocation:
                        var invocation = (IInvocationOperation)operation;
                        AddCall(ownerId, (IMethodSymbol?)symbol, syntax, edges,
                            GetReceiverTypeConstraints(invocation, owner, model), IsBaseAccess(invocation.Instance));
                        break;
                    case OperationTargetKind.Call:
                        AddCall(ownerId, (IMethodSymbol?)symbol, syntax, edges);
                        break;
                    case OperationTargetKind.Interceptor when symbol != null:
                        AddEdge(ownerId, symbol, nameof(EdgeKind.Calls), syntax, edges);
                        break;
                    case OperationTargetKind.MethodGroup when symbol is IMethodSymbol method && IsMemberMethod(method):
                        AddEdge(ownerId, method, nameof(EdgeKind.MethodGroupRef), syntax, edges);
                        break;
                    case OperationTargetKind.Read:
                        AddMemberRead(ownerId, symbol as IPropertySymbol, syntax, edges);
                        break;
                }
            }

            switch (operation)
            {
                case IInvocationOperation invocation:
                    AddInvocationDependencies(ownerId, invocation, model, edges);
                    AddDeclaredActivation(ownerId, invocation, edges);
                    break;
                case IMethodReferenceOperation methodReference:
                    AddStaticReceiverReference(ownerId, operation, methodReference.Method, model, edges);
                    break;
                case IConversionOperation { IsImplicit: false } conversion:
                    AddTypeUses(ownerId, conversion.Type, operation.Syntax, edges);
                    break;
                case IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol indexerProperty }:
                    AddMemberAccess(owner, ownerId, indexerProperty, operation, model, edges);
                    break;
            }
        }
    }

    private void AddTypeUses(
        string ownerId,
        ITypeSymbol? type,
        SyntaxNode syntax,
        List<EdgeRecord> edges)
    {
        if (type == null)
            return;

        foreach (var used in ExtractionUtils.TypeUses(type))
            AddEdge(ownerId, used, nameof(EdgeKind.References), syntax, edges);
    }

    private void ExtractAttribute(
        ISymbol owner,
        AttributeData attribute,
        string sourceId,
        SyntaxNode? syntax,
        List<EdgeRecord> edges)
    {
        var attributeClass = attribute.AttributeClass;
        if (attributeClass == null)
            return;

        var targetId = context.MakeSymbolId(attributeClass);
        if (targetId == null)
            return;

        Emit(edges, sourceId, targetId, nameof(EdgeKind.Constructs), syntax, attributeClass);
        foreach (var typeArgument in ExtractionUtils.NestedTypeUses(attributeClass))
            AddEdge(sourceId, typeArgument, nameof(EdgeKind.References), syntax, edges);

        // B28: an attribute application calls its constructor when the
        // constructor is declared in source.
        if (attribute.AttributeConstructor is { IsImplicitlyDeclared: false } attributeConstructor)
            AddEdge(sourceId, attributeConstructor, nameof(EdgeKind.Calls), syntax, edges);

        // B33: an attribute argument is a root; walk its expression.
        if (attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax { ArgumentList: { } argumentList } &&
            context.IsInScope(argumentList.SyntaxTree))
        {
            var model = context.GetOrCreateSemanticModel(argumentList.SyntaxTree);
            foreach (var argument in argumentList.Arguments)
            {
                if (argument.NameEquals is { Name: var name } && model.GetSymbolInfo(name).Symbol is { } member)
                {
                    AddEdge(sourceId, member, nameof(EdgeKind.Writes), name, edges,
                        accessorAccess: member is IPropertySymbol ? AccessorAccess.Set : AccessorAccess.None);
                    if (member is IPropertySymbol)
                        AddDispatchMarker(sourceId, member, name, edges);
                }

                if (model.GetOperation(argument.Expression) is { } argumentOperation)
                    Walk(argumentOperation.DescendantsAndSelf(), owner, sourceId, model, edges);
            }
        }
    }

    /// <summary>
    ///     Records one edge from <paramref name="ownerId" /> to <paramref name="target" />. A target
    ///     with no snapshot id is recorded as filtered external. An edge from a member to itself is
    ///     a fact (D13, D134); the readers ignore it.
    /// </summary>
    private void AddEdge(
        string ownerId,
        ISymbol target,
        string kind,
        SyntaxNode? syntax,
        List<EdgeRecord> edges,
        string? receiverConstraintsJson = null,
        AccessorAccess accessorAccess = AccessorAccess.None,
        string? typeArgumentsJson = null)
    {
        context.RecordFilteredExternal(target, syntax);
        var targetId = context.MakeSymbolId(target);
        if (targetId == null)
            return;

        Emit(edges, ownerId, targetId, kind, syntax, target, receiverConstraintsJson, accessorAccess: accessorAccess,
            typeArgumentsJson: typeArgumentsJson);
    }

    private void AddInvocationDependencies(
        string ownerId,
        IInvocationOperation invocation,
        SemanticModel model,
        List<EdgeRecord> edges)
    {
        var syntax = invocation.Syntax;
        var method = invocation.TargetMethod;
        AddExtensionReceiver(invocation, edges);
        AddStaticReceiverReference(ownerId, invocation, method, model, edges);
        foreach (var typeArgument in method.TypeArguments)
            AddTypeUses(ownerId, typeArgument, syntax, edges);
    }

    /// <summary>
    ///     Read activation markers on method type parameters and on <c>Type</c> parameters that get
    ///     a <c>typeof</c> argument. Add convention edges to the concrete solution type and its
    ///     explicit instance constructors that the marker covers.
    /// </summary>
    private void AddDeclaredActivation(string ownerId, IInvocationOperation invocation, List<EdgeRecord> edges)
    {
        var method = invocation.TargetMethod;
        var typeParameters = method.OriginalDefinition.TypeParameters;
        for (var i = 0; i < method.TypeArguments.Length; i++)
        {
            if (method.TypeArguments[i] is INamedTypeSymbol type)
                AddActivationEdges(ownerId, invocation.Syntax, type, ActivatedConstructors(typeParameters[i]), edges);
        }

        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter ||
                ReflectionSinkPatterns.TypeOfArgument(parameter, argument.Value) is not { } type)
                continue;

            if (type.IsUnboundGenericType)
                type = type.OriginalDefinition;

            AddActivationEdges(ownerId, invocation.Syntax, type, ActivatedConstructors(parameter.OriginalDefinition), edges);
        }
    }

    private void AddLazyActivation(string ownerId, IObjectCreationOperation creation, List<EdgeRecord> edges)
    {
        if (creation.Constructor is not { ContainingType: { TypeArguments: [INamedTypeSymbol type] } lazy } constructor ||
            !ExtractionUtils.HasFullMetadataName(lazy.OriginalDefinition, "System.Lazy`1") ||
            !constructor.OriginalDefinition.Parameters.All(static parameter =>
                parameter.Type is { SpecialType: SpecialType.System_Boolean } or { TypeKind: TypeKind.Enum }))
            return;

        AddActivationEdges(ownerId, creation.Syntax, type, Activation.PublicParameterless, edges);
    }

    private void AddActivationEdges(
        string ownerId, SyntaxNode site, INamedTypeSymbol type, Activation activated, List<EdgeRecord> edges)
    {
        if (activated == Activation.None ||
            type is not { IsAbstract: false, TypeKind: TypeKind.Class or TypeKind.Struct } ||
            !context.IsSolutionAssembly(type.ContainingAssembly) ||
            context.MakeSymbolId(type) is not { } typeId)
            return;

        Emit(edges, ownerId, typeId, nameof(EdgeKind.Constructs), site, type, provenance: Provenance.Convention);
        foreach (var constructor in type.InstanceConstructors)
        {
            var required = constructor.DeclaredAccessibility != Accessibility.Public
                ? Activation.NonPublicAll
                : constructor.Parameters.IsEmpty ? Activation.PublicParameterless : Activation.PublicAll;

            if (!constructor.IsImplicitlyDeclared &&
                (activated & required) == required &&
                context.MakeSymbolId(constructor) is { } constructorId)
                Emit(edges, ownerId, constructorId, nameof(EdgeKind.Calls), site, constructor,
                    provenance: Provenance.Convention);
        }
    }

    // These values match the constructor flags in DynamicallyAccessedMemberTypes.
    [Flags]
    private enum Activation
    {
        None = 0,
        PublicParameterless = 0x1,
        PublicAll = 0x3,
        NonPublicAll = 0x4
    }

    private static Activation ActivatedConstructors(ISymbol parameter)
    {
        var activation = parameter is ITypeParameterSymbol { HasConstructorConstraint: true }
            ? Activation.PublicParameterless
            : Activation.None;
        foreach (var attribute in parameter.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "DynamicallyAccessedMembersAttribute" } attributeClass ||
                attributeClass.ToDisplayString() != "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute" ||
                attribute.ConstructorArguments is not [{ Value: int members }])
                continue;

            activation |= (Activation)members & (Activation.PublicAll | Activation.NonPublicAll);
        }

        return activation;
    }

    /// <summary>
    ///     The static receiver type of a call site, as a constraint the dispatch tiers can
    ///     replay: the receiver expression's type, the containing type for an implicit
    ///     <c>this</c>, and none for a static call, a <c>base</c> call or a type-name receiver.
    /// </summary>
    private string? GetReceiverTypeConstraints(IInvocationOperation invocation, ISymbol owner, SemanticModel model)
    {
        if (invocation.Syntax is not InvocationExpressionSyntax syntax)
            return null;
        if (model.GetSymbolInfo(syntax).Symbol is not IMethodSymbol callee ||
            callee is { IsStatic: true, ReducedFrom: null })
            return null;

        var receiverType = syntax.Expression switch
        {
            MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } => null,
            MemberAccessExpressionSyntax memberAccess
                when model.GetSymbolInfo(memberAccess.Expression).Symbol is INamedTypeSymbol => null,
            MemberAccessExpressionSyntax memberAccess => model.GetTypeInfo(memberAccess.Expression).Type,
            MemberBindingExpressionSyntax => syntax.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } conditional
                ? model.GetTypeInfo(conditional.Expression).Type
                : null,
            IdentifierNameSyntax or GenericNameSyntax when !owner.IsStatic => owner.ContainingType,
            _ => null
        };

        return ReceiverTypeConstraints.FromReceiverType(receiverType, context);
    }

    /// <summary>
    ///     A reduced extension call (<c>x.M()</c>, or an extension <c>Add</c> of a collection
    ///     initializer) binds its receiver type to the extension method. The receiver is the
    ///     first argument, which the source does not write as an argument.
    /// </summary>
    private void AddExtensionReceiver(
        IInvocationOperation invocation,
        List<EdgeRecord> edges)
    {
        if (!invocation.TargetMethod.IsExtensionMethod ||
            invocation.Arguments.Length == 0 ||
            invocation.Arguments[0].Syntax is ArgumentSyntax)
            return;

        var receiver = ExtractionUtils.WithoutImplicitConversions(invocation.Arguments[0].Value);
        if (receiver.Type is not INamedTypeSymbol receiverType)
            return;

        var receiverTypeId = context.MakeSymbolId(receiverType);
        var methodId = context.MakeSymbolId(invocation.TargetMethod);
        if (receiverTypeId == null || methodId == null)
            return;

        Emit(edges, receiverTypeId, methodId, nameof(EdgeKind.ExtensionReceiver), invocation.Syntax, invocation.TargetMethod);
    }

    private void AddCall(
        string ownerId,
        IMethodSymbol? method,
        SyntaxNode syntax,
        List<EdgeRecord> edges,
        string? receiverConstraintsJson = null,
        bool throughBase = false)
    {
        if (method == null || !IsCallTarget(method))
            return;

        var typeArgumentsJson = throughBase ? null : AccessTypeArguments.ForMember(method);
        AddEdge(ownerId, method, nameof(EdgeKind.Calls), syntax, edges, receiverConstraintsJson,
            typeArgumentsJson: typeArgumentsJson);
        if (!throughBase)
            AddDispatchMarker(ownerId, method, syntax, edges);
    }

    private static bool IsCallTarget(IMethodSymbol method) =>
        IsMemberMethod(method) && method is not { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true };

    private static bool IsMemberMethod(IMethodSymbol method) =>
        method.MethodKind is not (MethodKind.AnonymousFunction or MethodKind.LocalFunction);

    /// <summary>
    ///     D22: an access whose target can dispatch at run time (<see cref="ExtractionUtils.IsDispatchPoint" />)
    ///     is also a <c>StaticallyCalls</c> fact, so a reader finds every dispatch point from one edge kind.
    ///     The caller leaves out a <c>base.</c> access, which never dispatches.
    /// </summary>
    private void AddDispatchMarker(
        string ownerId,
        ISymbol target,
        SyntaxNode syntax,
        List<EdgeRecord> edges)
    {
        if (ExtractionUtils.IsDispatchPoint(target) && context.MakeSymbolId(target) is { } targetId)
            Emit(edges, ownerId, targetId, nameof(EdgeKind.StaticallyCalls), syntax, target);
    }

    /// <summary>True when <paramref name="instance" /> is <c>base</c>: the access calls the base member without dispatch.</summary>
    private static bool IsBaseAccess(IOperation? instance)
    {
        return instance?.Syntax is BaseExpressionSyntax;
    }

    /// <summary>
    ///     D22: the accesses that run an accessor of the member, so they dispatch like a call: a
    ///     property or indexer access (also an implicit index or range access) and an event
    ///     <c>+=</c> or <c>-=</c>. Another use of an event (a raise of a field-like event) reads its
    ///     field and runs no accessor. A <c>base.</c> access does not dispatch.
    /// </summary>
    private static bool RunsAccessor(IOperation operation)
    {
        return operation switch
        {
            IPropertyReferenceOperation property => !IsBaseAccess(property.Instance),
            IImplicitIndexerReferenceOperation implicitIndexer => !IsBaseAccess(implicitIndexer.Instance),
            IEventReferenceOperation eventReference =>
                eventReference.Parent is IEventAssignmentOperation && !IsBaseAccess(eventReference.Instance),
            _ => false
        };
    }

    /// <summary>
    ///     The thrown type of a <c>throw</c>: the static type of the thrown expression before the
    ///     implicit conversion to <see cref="Exception" />.
    /// </summary>
    private void AddThrows(
        string ownerId,
        IOperation thrown,
        SyntaxNode throwSyntax,
        List<EdgeRecord> edges)
    {
        thrown = ExtractionUtils.WithoutImplicitConversions(thrown);
        if (thrown.Type is not INamedTypeSymbol { TypeKind: not TypeKind.Error } exceptionType)
            return;

        var external = context.ExternalTypeTarget(exceptionType);
        var targetId = context.MakeSymbolId(exceptionType);
        if (targetId != null)
            Emit(edges, ownerId, targetId, nameof(EdgeKind.Throws), throwSyntax, exceptionType,
                targetIsBoundary: external != null || context.IsOutsideSolution(exceptionType),
                targetAssemblyIdentity: external?.AssemblyIdentity);
    }

    private void AddCatch(
        string ownerId,
        ICatchClauseOperation catchClause,
        SyntaxNode syntax,
        SemanticModel model,
        List<EdgeRecord> edges)
    {
        if (syntax is not CatchClauseSyntax { Declaration.Type: { } typeSyntax } catchSyntax)
            return;
        if (catchClause.ExceptionType is not INamedTypeSymbol { TypeKind: not TypeKind.Error } exceptionType)
            return;
        if (model.GetSymbolInfo(typeSyntax).Symbol is not INamedTypeSymbol { TypeKind: not TypeKind.Error })
            return;
        var external = context.ExternalTypeTarget(exceptionType);
        var targetId = context.MakeSymbolId(exceptionType);
        if (targetId == null)
            return;

        string? catchFilterJson = null;
        if (catchSyntax.Filter is { } filter)
        {
            var span = filter.GetLocation().GetLineSpan();
            catchFilterJson = JsonSerializer.Serialize(new[]
            {
                span.StartLinePosition.Line,
                span.StartLinePosition.Character,
                span.EndLinePosition.Line,
                span.EndLinePosition.Character
            });
        }

        Emit(edges, ownerId, targetId, nameof(EdgeKind.Catches), catchSyntax, exceptionType,
            targetIsBoundary: external != null || context.IsOutsideSolution(exceptionType), catchFilterJson: catchFilterJson,
            targetAssemblyIdentity: external?.AssemblyIdentity);
    }

    /// <summary>
    ///     C# 12.15.3: a user-defined <c>x &amp;&amp; y</c> runs <c>T.false(x)</c>, a user-defined
    ///     <c>x || y</c> runs <c>T.true(x)</c>, where T declares the selected <c>&amp;</c> or <c>|</c>
    ///     operator and both <c>true</c> and <c>false</c>. Roslyn keeps this operator internal.
    /// </summary>
    private static IMethodSymbol? ShortCircuitOperator(IBinaryOperation binary)
    {
        var name = binary.OperatorKind switch
        {
            BinaryOperatorKind.ConditionalAnd => WellKnownMemberNames.FalseOperatorName,
            BinaryOperatorKind.ConditionalOr => WellKnownMemberNames.TrueOperatorName,
            _ => null
        };
        if (name == null || binary.OperatorMethod is not { } selected)
            return null;

        return selected.ContainingType.GetMembers(name).OfType<IMethodSymbol>()
            .FirstOrDefault(method => method.Parameters.Length == 1 &&
                                      SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, selected.ReturnType));
    }

    private void AddConstructs(
        string ownerId,
        ITypeSymbol type,
        SyntaxNode syntax,
        List<EdgeRecord> edges)
    {
        AddEdge(ownerId, type, nameof(EdgeKind.Constructs), syntax, edges);
    }

    private void AddMemberRead(
        string ownerId,
        IPropertySymbol? property,
        SyntaxNode syntax,
        List<EdgeRecord> edges)
    {
        if (property == null)
            return;

        var typeArgumentsJson = AccessTypeArguments.ForMember(property);
        AddEdge(ownerId, property, nameof(EdgeKind.Reads), syntax, edges, accessorAccess: AccessorAccess.Get,
            typeArgumentsJson: typeArgumentsJson);
        AddDispatchMarker(ownerId, property, syntax, edges);
    }

    private void AddMemberAccess(
        ISymbol owner,
        string ownerId,
        ISymbol member,
        IOperation operation,
        SemanticModel model,
        List<EdgeRecord> edges)
    {
        if (NameOfReflectionExtractor.IsInsideNameOf(operation.Syntax, model, _nameOfInvocations))
            return;

        context.RecordFilteredExternal(member, operation.Syntax);
        var targetId = context.MakeSymbolId(member);
        if (targetId == null)
            return;

        var (reads, writes) = ClassifyAccess(operation, owner);
        var typeArgumentsJson = RunsAccessor(operation) ? AccessTypeArguments.ForMember(member) : null;
        if (reads)
        {
            var readAccess = member is IPropertySymbol ? AccessorAccess.Get : AccessorAccess.None;
            Emit(edges, ownerId, targetId, nameof(EdgeKind.Reads), operation.Syntax, member,
                accessorAccess: readAccess, typeArgumentsJson: typeArgumentsJson);
        }
        if (writes)
        {
            var writeAccess = member switch
            {
                IPropertySymbol => AccessorAccess.Set,
                IEventSymbol when operation.Parent is IEventAssignmentOperation eventAssignment &&
                    ReferenceEquals(eventAssignment.EventReference, operation) =>
                    eventAssignment.Adds ? AccessorAccess.Add : AccessorAccess.Remove,
                _ => AccessorAccess.None
            };
            Emit(edges, ownerId, targetId, nameof(EdgeKind.Writes), operation.Syntax, member,
                accessorAccess: writeAccess, typeArgumentsJson: typeArgumentsJson);
        }
        if (RunsAccessor(operation))
            AddDispatchMarker(ownerId, member, operation.Syntax, edges);
    }

    /// <summary>
    ///     D11: '=', an out argument and a tuple target of a deconstruction write. A compound
    ///     assignment, '??=', '++', '--', a ref argument and a writable ref alias (a ref local,
    ///     a ref return, a ref reassignment) read and write. A ref readonly alias, an in
    ///     argument and every other use read. An event: '+=' and '-=' write.
    /// </summary>
    internal static (bool Reads, bool Writes) ClassifyAccess(IOperation operation, ISymbol owner)
    {
        switch (operation.Parent)
        {
            case IEventAssignmentOperation eventAssignment when ReferenceEquals(eventAssignment.EventReference, operation):
                return (false, true);
            case ICompoundAssignmentOperation compound when ReferenceEquals(compound.Target, operation):
            case ICoalesceAssignmentOperation coalesce when ReferenceEquals(coalesce.Target, operation):
            case IIncrementOrDecrementOperation increment when ReferenceEquals(increment.Target, operation):
                return (true, true);
            case ISimpleAssignmentOperation assignment when ReferenceEquals(assignment.Target, operation):
                return (false, true);
            case ISimpleAssignmentOperation { IsRef: true } refAssignment:
                return Alias(RefKindOf(refAssignment.Target));
            case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                return Alias(declarator.Symbol.RefKind);
            case IReturnOperation returnOperation:
                return Alias(ReturnRefKind(returnOperation, owner));
            case IConditionalOperation { IsRef: true } conditional when !ReferenceEquals(conditional.Condition, operation):
                return ClassifyAccess(conditional, owner);
            case ITupleOperation tuple:
                return IsDeconstructionTarget(tuple) ? (false, true) : (true, false);
            case IArgumentOperation argument:
                return argument.Parameter?.RefKind switch
                {
                    RefKind.Out => (false, true),
                    RefKind.Ref => (true, true),
                    _ => (true, false)
                };
            default:
                return (true, false);
        }

        static (bool Reads, bool Writes) Alias(RefKind refKind) => (true, refKind == RefKind.Ref);
    }

    private static RefKind RefKindOf(IOperation target)
    {
        return target switch
        {
            ILocalReferenceOperation local => local.Local.RefKind,
            IParameterReferenceOperation parameter => parameter.Parameter.RefKind,
            IFieldReferenceOperation field => field.Field.RefKind,
            _ => RefKind.None
        };
    }

    /// <summary>The ref kind that the function around <paramref name="returnOperation" /> returns.</summary>
    private static RefKind ReturnRefKind(IReturnOperation returnOperation, ISymbol owner)
    {
        for (var current = returnOperation.Parent; current != null; current = current.Parent)
        {
            switch (current)
            {
                case IAnonymousFunctionOperation anonymousFunction:
                    return anonymousFunction.Symbol.RefKind;
                case ILocalFunctionOperation localFunction:
                    return localFunction.Symbol.RefKind;
            }
        }

        return owner is IMethodSymbol method ? method.RefKind : RefKind.None;
    }

    /// <summary>True when <paramref name="tuple" /> is (inside) the target of a deconstruction.</summary>
    private static bool IsDeconstructionTarget(ITupleOperation tuple)
    {
        IOperation outer = tuple;
        while (outer.Parent is ITupleOperation parentTuple)
            outer = parentTuple;
        return outer.Parent is IDeconstructionAssignmentOperation deconstruction &&
               ReferenceEquals(deconstruction.Target, outer);
    }

    /// <summary>
    ///     D124: a static member access names its receiver type (an invocation, a method group, a
    ///     field, a property, an event or a constant), with the type's arguments. An unqualified
    ///     access and a <c>nameof</c> argument name no receiver.
    /// </summary>
    private void AddStaticReceiverReference(
        string ownerId,
        IOperation operation,
        ISymbol member,
        SemanticModel model,
        List<EdgeRecord> edges)
    {
        if (!member.IsStatic)
            return;

        var accessSyntax = operation.Syntax is InvocationExpressionSyntax invocation ? invocation.Expression : operation.Syntax;
        if (accessSyntax is not MemberAccessExpressionSyntax memberAccess ||
            NameOfReflectionExtractor.IsInsideNameOf(memberAccess, model, _nameOfInvocations))
            return;
        if (model.GetSymbolInfo(memberAccess.Expression).Symbol is not INamedTypeSymbol receiverType)
            return;

        // The edge sits on the receiver name. The filtered-external site is the access itself,
        // so one access stays one site (D16).
        foreach (var used in ExtractionUtils.TypeUses(receiverType))
        {
            context.RecordFilteredExternal(used, operation.Syntax);
            if (context.MakeSymbolId(used) is { } targetId)
                Emit(edges, ownerId, targetId, nameof(EdgeKind.References), memberAccess.Expression, used);
        }
    }

    private void AddPrimaryBaseConstructor(
        string ownerId,
        PrimaryConstructorBaseTypeSyntax primaryBase,
        SemanticModel model,
        List<EdgeRecord> edges)
    {
        // Roslyn exposes the bound base constructor for a primary-constructor base
        // clause directly. When the binding fails (error-state code), emit no edge
        // and record the unresolved binding instead of guessing a target.
        var symbolInfo = model.GetSymbolInfo(primaryBase);
        if (symbolInfo.Symbol is not IMethodSymbol resolved)
        {
            context.RecordUnresolvedBinding(symbolInfo, primaryBase, model);
            return;
        }

        AddCall(ownerId, resolved, primaryBase, edges);
    }

    private static IEnumerable<IMethodSymbol?> GetDisposeMethods(
        IOperation? resources, bool isAsync, Compilation compilation)
    {
        if (resources is IVariableDeclarationGroupOperation group)
        {
            foreach (var declaration in group.Declarations)
            foreach (var declarator in declaration.Declarators)
                yield return ResolveDisposeMethod(declarator.Symbol.Type, isAsync, compilation);
        }
        else if (resources?.Type is { } type)
        {
            yield return ResolveDisposeMethod(type, isAsync, compilation);
        }
    }

    /// <summary>
    ///     D10: the member that implements <c>IDisposable.Dispose</c> (<c>IAsyncDisposable.DisposeAsync</c>)
    ///     on the static type of the resource; a ref struct uses its own Dispose pattern method. A type
    ///     parameter resolves through its effective base class, else to the interface method. A nullable
    ///     value type disposes its underlying type. <c>dynamic</c> has no target.
    /// </summary>
    private static IMethodSymbol? ResolveDisposeMethod(ITypeSymbol type, bool isAsync, Compilation compilation)
    {
        var methodName = isAsync ? "DisposeAsync" : "Dispose";
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];

        if (type is INamedTypeSymbol { IsRefLikeType: true } refStruct)
            return refStruct.GetMembers(methodName).OfType<IMethodSymbol>()
                .FirstOrDefault(method => method is { IsStatic: false, Parameters.Length: 0 });

        var disposableType = isAsync
            ? compilation.GetTypeByMetadataName("System.IAsyncDisposable")
            : compilation.GetSpecialType(SpecialType.System_IDisposable);
        if (disposableType is null || disposableType.TypeKind == TypeKind.Error)
            return null;
        var interfaceMethod = disposableType.GetMembers(methodName).OfType<IMethodSymbol>()
            .FirstOrDefault(method => method.Parameters.Length == 0);
        if (interfaceMethod == null)
            return null;

        var implementingType = type switch
        {
            ITypeParameterSymbol typeParameter => EffectiveBaseClass(typeParameter),
            INamedTypeSymbol named => named,
            _ => null
        };
        if (implementingType == null)
            return type is ITypeParameterSymbol ? interfaceMethod : null;

        return implementingType.FindImplementationForInterfaceMember(interfaceMethod) as IMethodSymbol ?? interfaceMethod;
    }

    /// <summary>The class constraint of <paramref name="typeParameter" />, also through another type parameter.</summary>
    private static INamedTypeSymbol? EffectiveBaseClass(ITypeParameterSymbol typeParameter)
    {
        var visited = new HashSet<ITypeParameterSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<ITypeParameterSymbol>([typeParameter]);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
                continue;
            foreach (var constraint in current.ConstraintTypes)
            {
                switch (constraint)
                {
                    case INamedTypeSymbol { TypeKind: TypeKind.Class } classType:
                        return classType;
                    case ITypeParameterSymbol other:
                        pending.Push(other);
                        break;
                }
            }
        }

        return null;
    }

    internal enum OperationTargetKind { Call, Invocation, Interceptor, MethodGroup, Read }

    [Flags]
    internal enum AccessorAccess
    {
        None = 0,
        Get = 1,
        Set = 2,
        Add = 4,
        Remove = 8
    }

    internal readonly record struct OperationTarget(ISymbol? Symbol, SyntaxNode Syntax, OperationTargetKind Kind);

    /// <summary>Adds call and method group targets before symbol ID and solution checks.</summary>
    internal static void CollectCallTargets(
        IOperation operation, SemanticModel model, List<OperationTarget> targets, List<IMethodSymbol> methods)
    {
        CollectOperationTargets(operation, model, targets);
        foreach (var (symbol, _, kind) in targets)
        {
            if (symbol is IMethodSymbol method && kind switch
                {
                    OperationTargetKind.Call => IsCallTarget(method),
                    OperationTargetKind.Invocation => IsCallTarget(method) || method.MethodKind == MethodKind.LocalFunction,
                    OperationTargetKind.MethodGroup => method.MethodKind != MethodKind.AnonymousFunction,
                    OperationTargetKind.Interceptor => true,
                    _ => false
                })
                methods.Add(method);
        }
    }

    private static void CollectOperationTargets(IOperation operation, SemanticModel model, List<OperationTarget> targets)
    {
        targets.Clear();
        var syntax = operation.Syntax;
        const OperationTargetKind call = OperationTargetKind.Call;
        const OperationTargetKind read = OperationTargetKind.Read;
        switch (operation)
        {
            case IInvocationOperation invocation:
                targets.Add(new OperationTarget(invocation.TargetMethod, syntax, OperationTargetKind.Invocation));
                if (syntax is InvocationExpressionSyntax callSite)
                    targets.Add(new OperationTarget(model.GetInterceptorMethod(callSite), syntax, OperationTargetKind.Interceptor));
                break;
            case IObjectCreationOperation creation:
                targets.Add(new OperationTarget(creation.Constructor, syntax, call));
                break;
            case IWithOperation with:
                targets.Add(new OperationTarget(with.CloneMethod, syntax, call));
                break;
            case IMethodReferenceOperation reference:
                targets.Add(new OperationTarget(reference.Method, syntax, OperationTargetKind.MethodGroup));
                break;
            case IInterpolatedStringAppendOperation { AppendCall: IInvocationOperation append }:
                targets.Add(new OperationTarget(append.TargetMethod, syntax, call));
                break;
            case IAwaitOperation when syntax is AwaitExpressionSyntax awaitSyntax:
                var awaitInfo = model.GetAwaitExpressionInfo(awaitSyntax);
                targets.Add(new OperationTarget(awaitInfo.GetAwaiterMethod, syntax, call));
                targets.Add(new OperationTarget(awaitInfo.GetResultMethod, syntax, call));
                targets.Add(new OperationTarget(awaitInfo.IsCompletedProperty, syntax, read));
                break;
            case IForEachLoopOperation when syntax is CommonForEachStatementSyntax loop:
                AddEnumerationTargets(model.GetForEachStatementInfo(loop), syntax, targets);
                if (loop is ForEachVariableStatementSyntax variable)
                {
                    foreach (var method in GetDeconstructionMethods(model.GetDeconstructionInfo(variable)))
                        targets.Add(new OperationTarget(method, syntax, call));
                }
                break;
            case ISpreadOperation when syntax is SpreadElementSyntax spread:
                if (SpeculativePatterns.ForEach(model, spread.Expression) is { } enumeration)
                    AddEnumerationTargets(enumeration, syntax, targets);
                break;
            case IUsingDeclarationOperation declaration:
                foreach (var method in GetDisposeMethods(declaration.DeclarationGroup, declaration.IsAsynchronous, model.Compilation))
                    targets.Add(new OperationTarget(method, syntax, call));
                break;
            case IUsingOperation use:
                foreach (var method in GetDisposeMethods(use.Resources, use.IsAsynchronous, model.Compilation))
                    targets.Add(new OperationTarget(method, syntax, call));
                break;
            case IDeconstructionAssignmentOperation when syntax is AssignmentExpressionSyntax assignment:
                foreach (var method in GetDeconstructionMethods(model.GetDeconstructionInfo(assignment)))
                    targets.Add(new OperationTarget(method, syntax, call));
                break;
            case IUnaryOperation unary:
                targets.Add(new OperationTarget(unary.OperatorMethod, syntax, call));
                break;
            case IBinaryOperation { OperatorMethod: { } method } binary:
                targets.Add(new OperationTarget(method, syntax, call));
                targets.Add(new OperationTarget(ShortCircuitOperator(binary), syntax, call));
                break;
            case ICompoundAssignmentOperation compound:
                targets.Add(new OperationTarget(compound.OperatorMethod, syntax, call));
                break;
            case IIncrementOrDecrementOperation increment:
                targets.Add(new OperationTarget(increment.OperatorMethod, syntax, call));
                break;
            case IConversionOperation conversion:
                targets.Add(new OperationTarget(conversion.OperatorMethod, syntax, call));
                break;
            case IRecursivePatternOperation { DeconstructSymbol: IMethodSymbol deconstruct }:
                targets.Add(new OperationTarget(deconstruct, syntax, call));
                break;
            case IListPatternOperation list:
                targets.Add(new OperationTarget(list.LengthSymbol, syntax, MemberTargetKind(list.LengthSymbol)));
                targets.Add(new OperationTarget(list.IndexerSymbol, syntax, MemberTargetKind(list.IndexerSymbol)));
                break;
            case ISlicePatternOperation slice:
                targets.Add(new OperationTarget(slice.SliceSymbol, syntax, MemberTargetKind(slice.SliceSymbol)));
                break;
            case IImplicitIndexerReferenceOperation indexer:
                targets.Add(new OperationTarget(indexer.LengthSymbol, syntax, MemberTargetKind(indexer.LengthSymbol)));
                targets.Add(new OperationTarget(indexer.IndexerSymbol as IMethodSymbol, syntax, call));
                break;
            case ICollectionExpressionOperation { ConstructMethod: { } constructMethod } collection:
                targets.Add(new OperationTarget(constructMethod, syntax, call));
                if (constructMethod.MethodKind == MethodKind.Constructor)
                {
                    foreach (var add in GetCollectionAddMethods(collection, model))
                        targets.Add(new OperationTarget(add, syntax, call));
                }
                break;
        }
    }

    private static OperationTargetKind MemberTargetKind(ISymbol? member) =>
        member is IMethodSymbol ? OperationTargetKind.Call : OperationTargetKind.Read;

    private static void AddEnumerationTargets(ForEachStatementInfo info, SyntaxNode syntax, List<OperationTarget> targets)
    {
        targets.Add(new OperationTarget(info.GetEnumeratorMethod, syntax, OperationTargetKind.Call));
        targets.Add(new OperationTarget(info.MoveNextMethod, syntax, OperationTargetKind.Call));
        targets.Add(new OperationTarget(info.CurrentProperty, syntax, OperationTargetKind.Read));
        targets.Add(new OperationTarget(info.DisposeMethod, syntax, OperationTargetKind.Call));
    }

    private static IEnumerable<IMethodSymbol?> GetCollectionAddMethods(
        ICollectionExpressionOperation collection, SemanticModel model)
    {
        if (collection.Type is not { } collectionType)
            yield break;

        foreach (var element in collection.Elements)
        {
            var argument = element switch
            {
                ISpreadOperation { ElementType: { } elementType } => SpeculativePatterns.ItemOf(elementType),
                ISpreadOperation => null,
                _ => element.Syntax as ExpressionSyntax
            };
            if (argument != null)
                yield return SpeculativePatterns.AddMethod(model, collection.Syntax.SpanStart, collectionType, argument);
        }
    }

    private static IEnumerable<IMethodSymbol?> GetDeconstructionMethods(DeconstructionInfo info)
    {
        yield return info.Method;
        foreach (var nested in info.Nested)
        foreach (var method in GetDeconstructionMethods(nested))
            yield return method;
    }

    /// <summary>
    ///     Adds one edge record for each site (D19, D155.5). The store collapses by
    ///     <c>(source, target, kind)</c>, keeps every site, and unions receiver-type constraints.
    /// </summary>
    private void Emit(
        List<EdgeRecord> edges,
        string sourceId,
        string targetId,
        string kind,
        SyntaxNode? syntax,
        ISymbol targetSymbol,
        string? receiverConstraintsJson = null,
        string provenance = Provenance.CompilerProved,
        AccessorAccess accessorAccess = AccessorAccess.None,
        bool targetIsBoundary = false,
        string? catchFilterJson = null,
        string? typeArgumentsJson = null,
        string? targetAssemblyIdentity = null)
    {
        _bodyTargetObserver?.Invoke(kind, targetSymbol, accessorAccess);
        if (_suppressEdgeConstruction)
            return;
        var location = syntax != null
            ? context.GetLocationInfo(syntax.GetLocation())
            : ((string? path, int? sl, int? sc, int? el, int? ec)?)null;
        edges.Add(context.MakeEdge(
            sourceId, targetId, kind, ExtractorConstants.OperationShapesExtractor, location, provenance,
            typeArgumentsJson: typeArgumentsJson,
            targetIsBoundary: targetIsBoundary, receiverTypeConstraintsJson: receiverConstraintsJson,
            catchFilterJson: catchFilterJson, targetAssemblyIdentity: targetAssemblyIdentity));
    }
}

internal sealed class OperationShapeBodyConsumer : IExecutableBodyConsumer
{
    private readonly OperationShapeExtractor _extractor;
    private readonly Action<ISymbol, SyntaxNode>? _onRoot;
    private readonly Action<ISymbol, SyntaxNode, string, ISymbol, OperationShapeExtractor.AccessorAccess>? _onTarget;
    private readonly bool _targetOnly;

    internal OperationShapeBodyConsumer(
        OperationShapeExtractor extractor,
        Action<ISymbol, SyntaxNode>? onRoot = null,
        Action<ISymbol, SyntaxNode, string, ISymbol, OperationShapeExtractor.AccessorAccess>? onTarget = null,
        bool targetOnly = false)
    {
        _extractor = extractor;
        _onRoot = onRoot;
        _onTarget = onTarget;
        _targetOnly = targetOnly;
    }

    internal List<EdgeRecord> Edges { get; } = [];

    public void OnAttribute(ISymbol owner, AttributeData attribute)
    {
        _extractor.ExtractAttribute(owner, attribute, Edges);
    }

    public void OnBodyRoot(ExecutableBodyRoot root)
    {
        _onRoot?.Invoke(root.Owner, root.Node);
        _extractor.ExtractBodyRoot(root, Edges, _onTarget == null
            ? null
            : (kind, target, accessors) => _onTarget(root.Owner, root.Node, kind, target, accessors), _targetOnly);
    }

    public void OnComplete()
    {
    }
}
