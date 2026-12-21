using Lurp.Adapters;
using Lurp.Helpers;
using Microsoft.CodeAnalysis;
using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace Lurp.Workspace;

public static class CompilationFactExtractor
{
    internal static readonly AsyncLocal<Action<string>?> DeclarationTestFault = new();
    internal static readonly AsyncLocal<Action<ISymbol, SyntaxNode>?> BodyRootTestFault = new();
    internal static readonly AsyncLocal<Func<IReadOnlySet<string>?, IFrameworkAdapter[]>?> AdapterProviderTestOverride = new();
    /// <summary>
    ///     Shared factory for the pipeline options : one WARNING console format
    ///     (line-oriented, no padding) used by every indexing pipeline (full,
    ///     incremental, and the cross-document refresh), so the same extractor message
    ///     renders identically regardless of which pipeline emitted it.
    /// </summary>
    public static ExtractionOptions CreateOptions(
        IReadOnlySet<string>? skipAdapters = null,
        IReadOnlySet<DocumentId>? scopeDocuments = null,
        IOutputSink? output = null,
        bool skipAnalyzers = false,
        string? projectName = null)
    {
        var sink = output ?? ConsoleOutputSink.Instance;
        var prefix = projectName == null ? "" : $"  [{projectName}] ";
        return new ExtractionOptions(
            skipAdapters,
            ScopeDocuments: scopeDocuments,
            LogWarning: msg => sink.WriteErrorLine($"{prefix}WARNING: {msg}"),
            SkipAnalyzers: skipAnalyzers);
    }

    /// <summary>
    ///     Runs one extraction stage that may degrade (D34): an exception is logged as a
    ///     warning, kept in <see cref="ExtractionResult.StageFailures" /> and recorded as one
    ///     <c>extractor_failure</c> site on each document of the project, and the other stages
    ///     still run. Only the declaration stage is required; it does not go through here.
    ///     Internal so the failure contract can be unit-tested directly.
    /// </summary>
    internal static void RunStage(
        StageContext ctx,
        string stageName,
        string? adapterName,
        Action<string>? log,
        Func<string, string> describeFailure,
        Action stage)
    {
        try
        {
            stage();
        }
        catch (Exception ex) when (ex is not InvalidFileLocalDocumentException)
        {
            log?.Invoke(describeFailure(ex.Message));
            ctx.Failures.Add(new ExtractionFailure(stageName, ctx.ProjectName, adapterName, ex.Message, ex));
            RecordStageFailure(ctx, stageName, adapterName);
        }
    }

    private static void RecordStageFailure(StageContext ctx, string stageName, string? adapterName)
    {
        var stage = adapterName == null ? stageName : $"{stageName}:{adapterName}";
        ctx.Incompleteness.RecordExtractorFailure(stage, $"{stage} ({ctx.AssemblyIdentity})", ctx.Documents);
    }

    /// <inheritdoc cref="RunStage(StageContext, string, string?, Action{string}?, Func{string, string}, Action)" />
    /// <remarks>Value-returning overload for stages that produce a result rather than mutating a shared list; <paramref name="onFailure" /> is the result used when the stage throws.</remarks>
    internal static T RunStage<T>(
        StageContext ctx,
        string stageName,
        string? adapterName,
        Action<string>? log,
        Func<string, string> describeFailure,
        Func<T> stage,
        T onFailure)
    {
        try
        {
            return stage();
        }
        catch (Exception ex) when (ex is not InvalidFileLocalDocumentException)
        {
            log?.Invoke(describeFailure(ex.Message));
            ctx.Failures.Add(new ExtractionFailure(stageName, ctx.ProjectName, adapterName, ex.Message, ex));
            RecordStageFailure(ctx, stageName, adapterName);
            return onFailure;
        }
    }

    public static ExtractionResult ExtractAll(Compilation compilation, WorkspaceInfo workspaceInfo, string snapshotId, string projectName, ExtractionOptions? options = null)
    {
        return ExtractAll(compilation, workspaceInfo, snapshotId, projectName, project: null, options);
    }

    /// <summary>
    ///     Extracts every fact of one project. The declaration stage is required: when it
    ///     throws, the exception leaves this method and the caller records the project as
    ///     unreadable. Every other stage degrades (<see cref="RunStage" />): the result keeps
    ///     the facts of the stages that succeeded (D34).
    /// </summary>
    public static ExtractionResult ExtractAll(Compilation compilation, WorkspaceInfo workspaceInfo, string snapshotId, string projectName, Project? project, ExtractionOptions? options = null)
    {
        var skipAdapters = options?.SkipAdapters;
        var logWarning = options?.LogWarning;
        var scopeDocuments = options?.ScopeDocuments;
        var adapterProvider = options?.AdapterProvider ?? AdapterProviderTestOverride.Value ?? AdapterRegistry.GetAdapters;

        var failures = new List<ExtractionFailure>();
        var measurements = new List<ExtractionMeasurement>();
        var documentIds = workspaceInfo.GetDocumentIds(compilation, project?.Id);
        var locations = new EdgeLocationResolver(documentIds, workspaceInfo.GeneratedDocuments, workspaceInfo.ResolveDocumentId);
        var incompleteness = new BindingIncompletenessCollector(projectName, locations);
        foreach (var excludedPath in workspaceInfo.GetExcludedDocuments(project, projectName))
            incompleteness.RecordExcludedDocument(excludedPath);

        var documents = documentIds.Values
            .Where(id => scopeDocuments == null || scopeDocuments.Contains(id))
            .Distinct()
            .ToList();
        var ctx = new StageContext(projectName, failures, incompleteness, documents, compilation.Assembly.Identity.GetDisplayName());

        var inputs = new ProjectExtractionInputs(
            compilation, snapshotId, locations,
            scopeDocuments, incompleteness, [], GetSolutionAssemblyIdentities(compilation, workspaceInfo),
            workspaceInfo.AssemblyNames.Values.ToHashSet(StringComparer.Ordinal));

        var symbolExtractor = new SymbolExtractor(inputs, workspaceInfo);

        DeclarationTestFault.Value?.Invoke(projectName);
        var declarations = Measure("SymbolExtractor", measurements, symbolExtractor.ExtractAll);

        var edges = RunStage(
            ctx, "StructuralEdge", null, logWarning,
            msg => $"Edge extraction failed for project '{projectName}': {msg}",
            () => Measure("StructuralEdge", measurements, symbolExtractor.ExtractEdges),
            []);

        var adapters = adapterProvider(skipAdapters);
        var adapterContext = new AdapterExtractionContext(inputs);
        var testTargetCache = adapters.Any(static adapter => adapter is TestAdapter) &&
            TestFrameworks.IsTestProjectReferenceSet(compilation.ReferencedAssemblyNames.Select(static name => name.Name))
            ? new ExecutableBodyTargetCache()
            : null;

        var memberEdgeExtractor = new MemberEdgeExtractor(inputs);
        var memberEdges = new List<EdgeRecord>();
        Exception? memberFailure = null;
        var memberNonBodySucceeded = true;
        try
        {
            memberEdges.AddRange(memberEdgeExtractor.ExtractNonBody());
        }
        catch (Exception ex) when (ex is not InvalidFileLocalDocumentException)
        {
            memberNonBodySucceeded = false;
            memberFailure = ex;
        }

        IExecutableBodyConsumer? reflectionConsumer = null;
        Func<ReflectionExtractionOutput>? reflectionResult = null;
        Exception? reflectionFailure = null;
        try
        {
            var reflectionExtractor = new ReflectionExtractor(inputs);
            reflectionConsumer = reflectionExtractor.CreateBodyConsumer(out reflectionResult);
        }
        catch (Exception ex)
        {
            reflectionFailure = ex;
        }

        var streamedStates = new Dictionary<IFrameworkAdapter, StreamedAdapterState>();
        foreach (var adapter in adapters)
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var stopwatch = Stopwatch.StartNew();
            IExecutableBodyConsumer? consumer = null;
            Func<AdapterExtractionResult>? getResult = null;
            Exception? setupFailure = null;
            try
            {
                consumer = CreateStreamedConsumer(adapter, adapterContext, out getResult);
            }
            catch (Exception ex)
            {
                setupFailure = ex;
            }

            stopwatch.Stop();
            if (consumer != null || setupFailure != null)
            {
                streamedStates.Add(adapter, new StreamedAdapterState(
                    consumer, getResult, setupFailure, stopwatch.ElapsedMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread() - allocatedBefore));
            }
        }

        var pass = new ExecutableBodyPass(inputs);
        OperationShapeBodyConsumer? operationShapeConsumer = null;
        ExecutableBodyConsumerRegistration? operationShapeRegistration = null;
        if (memberNonBodySucceeded)
        {
            operationShapeConsumer = new OperationShapeBodyConsumer(
                memberEdgeExtractor.OperationShape,
                onRoot: testTargetCache == null ? null : (owner, node) => testTargetCache.ObserveRoot(compilation, owner, node),
                onTarget: testTargetCache == null ? null : (owner, node, kind, target, accessors) =>
                    testTargetCache.AddTarget(compilation, owner, node, kind, target, accessors));
            operationShapeRegistration = pass.Add(operationShapeConsumer, "OperationShapeExtractor");
        }

        ExecutableBodyConsumerRegistration? reflectionRegistration = reflectionConsumer == null
            ? null
            : pass.Add(reflectionConsumer);
        foreach (var adapter in adapters)
        {
            if (streamedStates.TryGetValue(adapter, out var state) && state.Consumer != null)
                state.Registration = pass.Add(state.Consumer);
        }

        pass.Run();

        var memberStageSucceeded = memberNonBodySucceeded &&
            operationShapeRegistration is { Failure: null, Completed: true };
        if (memberStageSucceeded && testTargetCache != null)
        {
            testTargetCache.IsComplete = true;
            adapterContext.TestBodyTargetCache = testTargetCache;
        }

        RunStage(
            ctx, "MemberEdge", null, logWarning,
            msg => $"Member edge extraction failed for project '{projectName}': {msg}",
            () =>
            {
                if (memberFailure != null)
                    ExceptionDispatchInfo.Capture(memberFailure).Throw();
                if (operationShapeRegistration?.Failure is { } operationFailure)
                    ExceptionDispatchInfo.Capture(operationFailure).Throw();
                if (operationShapeConsumer == null || operationShapeRegistration == null)
                    throw new InvalidOperationException("Operation shape extraction did not run.");
                edges.AddRange(memberEdges);
                edges.AddRange(operationShapeConsumer.Edges);
                measurements.AddRange(memberEdgeExtractor.Measurements);
                measurements.Add(new ExtractionMeasurement(
                    "OperationShapeExtractor",
                    operationShapeRegistration.ElapsedMilliseconds,
                    operationShapeRegistration.AllocatedBytes));
            });

        RunStage(
            ctx, "Polymorphism", null, logWarning,
            msg => $"Polymorphism extraction failed for project '{projectName}': {msg}",
            () => Measure("PolymorphismExtractor", measurements, () => edges.AddRange(new PolymorphismExtractor(inputs).ExtractAll())));

        RunStage(
            ctx, "Reflection", null, logWarning,
            msg => $"Reflection extraction failed: {msg}",
            () =>
            {
                if (reflectionFailure != null)
                    ExceptionDispatchInfo.Capture(reflectionFailure).Throw();
                if (reflectionRegistration?.Failure is { } reflectionStageFailure)
                    ExceptionDispatchInfo.Capture(reflectionStageFailure).Throw();
                var output = reflectionResult!();
                edges.AddRange(output.Edges);
                measurements.AddRange(output.Measurements);
            });

        var annotations = new List<AnnotationRecord>();

        foreach (var adapter in adapters)
        {
            if (streamedStates.TryGetValue(adapter, out var state))
            {
                RunStage(
                    ctx, "Adapter", adapter.Name, logWarning,
                    msg => $"Adapter '{adapter.Name}' failed: {msg}",
                    () =>
                    {
                        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                        var stopwatch = Stopwatch.StartNew();
                        try
                        {
                            if (state.SetupFailure != null)
                                ExceptionDispatchInfo.Capture(state.SetupFailure).Throw();
                            if (state.Registration?.Failure is { } adapterFailure)
                                ExceptionDispatchInfo.Capture(adapterFailure).Throw();
                            var result = state.GetResult!();
                            edges.AddRange(result.Edges);
                            annotations.AddRange(result.Annotations);
                        }
                        finally
                        {
                            stopwatch.Stop();
                            measurements.Add(new ExtractionMeasurement(
                                adapter.GetType().Name,
                                state.SetupElapsedMilliseconds +
                                (state.Registration?.ElapsedMilliseconds ?? 0) +
                                stopwatch.ElapsedMilliseconds,
                                state.SetupAllocatedBytes +
                                (state.Registration?.AllocatedBytes ?? 0) +
                                GC.GetAllocatedBytesForCurrentThread() - allocatedBefore));
                        }
                    });
            }
            else
            {
                RunStage(
                    ctx, "Adapter", adapter.Name, logWarning,
                    msg => $"Adapter '{adapter.Name}' failed: {msg}",
                    () => Measure(adapter.GetType().Name, measurements, () =>
                    {
                        var result = adapter.Extract(adapterContext);
                        edges.AddRange(result.Edges);
                        annotations.AddRange(result.Annotations);
                    }));
            }
        }

        var diagnostics = project != null
            ? CompilationHelper.GetDiagnostics(project, compilation, logWarning, measurements, options?.SkipAnalyzers ?? false, locations)
            : CompilationHelper.GetCompilerDiagnostics(projectName, compilation, measurements, locations);

        return new ExtractionResult(declarations, edges, diagnostics, [.. incompleteness.ToRecords()], measurements, annotations, failures);
    }

    private static IExecutableBodyConsumer? CreateStreamedConsumer(
        IFrameworkAdapter adapter, AdapterExtractionContext context, out Func<AdapterExtractionResult>? getResult)
    {
        switch (adapter)
        {
            case DependencyInjectionAdapter dependencyInjection:
                return dependencyInjection.CreateBodyConsumer(context, out getResult);
            case SerializationAdapter serialization:
                return serialization.CreateBodyConsumer(context, out getResult);
            case AspNetCoreAdapter:
                return AspNetCoreAdapter.CreateBodyConsumer(context, out getResult);
            default:
                getResult = null;
                return null;
        }
    }

    private sealed class StreamedAdapterState(
        IExecutableBodyConsumer? consumer, Func<AdapterExtractionResult>? getResult, Exception? setupFailure,
        long setupElapsedMilliseconds, long setupAllocatedBytes)
    {
        internal IExecutableBodyConsumer? Consumer { get; } = consumer;
        internal Func<AdapterExtractionResult>? GetResult { get; } = getResult;
        internal Exception? SetupFailure { get; } = setupFailure;
        internal long SetupElapsedMilliseconds { get; } = setupElapsedMilliseconds;
        internal long SetupAllocatedBytes { get; } = setupAllocatedBytes;
        internal ExecutableBodyConsumerRegistration? Registration { get; set; }
    }

    private static T Measure<T>(string name, List<ExtractionMeasurement> measurements, Func<T> action)
    {
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return action();
        }
        finally
        {
            stopwatch.Stop();
            measurements.Add(new ExtractionMeasurement(
                name,
                stopwatch.ElapsedMilliseconds,
                GC.GetAllocatedBytesForCurrentThread() - allocatedBefore));
        }
    }

    private static void Measure(string name, List<ExtractionMeasurement> measurements, Action action)
    {
        Measure<object?>(name, measurements, () =>
        {
            action();
            return null;
        });
    }

    internal static HashSet<AssemblyIdentity> GetSolutionAssemblyIdentities(Compilation compilation, WorkspaceInfo workspaceInfo)
    {
        var projectAssemblies = workspaceInfo.AssemblyNames.Values.ToHashSet(StringComparer.Ordinal);
        var identities = new HashSet<AssemblyIdentity> { compilation.Assembly.Identity };
        var visited = new HashSet<Compilation>(ReferenceEqualityComparer.Instance) { compilation };
        var pending = new Stack<Compilation>();
        pending.Push(compilation);

        // A project reference can be nested in another compilation. Follow compilation
        // references to reach it. Package and reference assemblies use metadata references.
        while (pending.TryPop(out var current))
        {
            foreach (var reference in current.References.OfType<CompilationReference>())
            {
                var referenced = reference.Compilation;
                if (!visited.Add(referenced))
                    continue;

                var identity = referenced.Assembly.Identity;
                if (projectAssemblies.Contains(identity.Name))
                    identities.Add(identity);

                pending.Push(referenced);
            }
        }

        return identities;
    }

    public sealed record ExtractionFailure(string Stage, string ProjectName, string? AdapterName, string Message, Exception Exception);

    public sealed record ExtractionMeasurement(string Extractor, long ElapsedMilliseconds, long AllocatedBytes);

    public sealed record ExtractionResult(
        List<SymbolDeclaration> Declarations,
        List<EdgeRecord> Edges,
        List<DiagnosticRecord> Diagnostics,
        List<BindingIncompletenessRecord> BindingIncompleteness,
        List<ExtractionMeasurement> Measurements,
        List<AnnotationRecord> Annotations,
        IReadOnlyList<ExtractionFailure> StageFailures);

    public sealed record ExtractionOptions(
        IReadOnlySet<string>? SkipAdapters = null,
        Action<string>? LogWarning = null,
        IReadOnlySet<DocumentId>? ScopeDocuments = null,
        Func<IReadOnlySet<string>?, IFrameworkAdapter[]>? AdapterProvider = null,
        bool SkipAnalyzers = false
    );

    /// <summary>
    ///     Shared state a <see cref="RunStage" /> call records a failure against:
    ///     the project a stage failed for, the accumulated failure list, the
    ///     binding-incompleteness collector, and the in-scope document IDs that
    ///     receive the <c>extractor_failure</c> site.
    /// </summary>
    internal sealed record StageContext(string ProjectName, List<ExtractionFailure> Failures, BindingIncompletenessCollector Incompleteness, IReadOnlyList<DocumentId> Documents, string AssemblyIdentity);
}
