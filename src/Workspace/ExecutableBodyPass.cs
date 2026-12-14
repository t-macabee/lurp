using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Lurp.Workspace;

internal interface IExecutableBodyConsumer
{
    void OnAttribute(ISymbol owner, AttributeData attribute);

    void OnBodyRoot(ExecutableBodyRoot root);

    void OnComplete();
}

internal sealed record ExecutableBodyRoot(
    ISymbol Owner,
    SyntaxNode Node,
    SemanticModel Model,
    IReadOnlyList<IOperation> OuterOperations,
    IReadOnlyList<IOperation> Operations,
    IReadOnlyList<IInvocationOperation> Invocations);

internal sealed class ExecutableBodyConsumerRegistration
{
    internal ExecutableBodyConsumerRegistration(IExecutableBodyConsumer consumer, string? measurementName)
    {
        Consumer = consumer;
        MeasurementName = measurementName;
    }

    internal IExecutableBodyConsumer Consumer { get; }
    internal string? MeasurementName { get; }
    internal Exception? Failure { get; private set; }
    internal bool Completed { get; private set; }
    internal long ElapsedMilliseconds { get; private set; }
    internal long AllocatedBytes { get; private set; }

    internal void Invoke(Action action)
    {
        if (Failure != null)
            return;

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not InvalidFileLocalDocumentException)
        {
            Failure = ex;
        }
        finally
        {
            stopwatch.Stop();
            ElapsedMilliseconds += stopwatch.ElapsedMilliseconds;
            AllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        }
    }

    internal void MarkCompleted()
    {
        Completed = true;
    }

    internal void RecordFailure(Exception exception)
    {
        Failure ??= exception;
    }
}

internal sealed class ExecutableBodyPass
{
    private readonly ExecutableBodyPassContext _context;
    private readonly List<ExecutableBodyConsumerRegistration> _registrations = [];

    internal ExecutableBodyPass(ProjectExtractionInputs inputs)
    {
        _context = new ExecutableBodyPassContext(inputs);
    }

    internal ExecutableBodyConsumerRegistration Add(IExecutableBodyConsumer consumer, string? measurementName = null)
    {
        var registration = new ExecutableBodyConsumerRegistration(consumer, measurementName);
        _registrations.Add(registration);
        return registration;
    }

    internal void Run()
    {
        var driverFailed = false;
        try
        {
            foreach (var (owner, attribute) in ExecutableRoots.Attributes(_context))
            {
                foreach (var registration in _registrations)
                    registration.Invoke(() => registration.Consumer.OnAttribute(owner, attribute));
            }
        }
        catch (Exception ex) when (ex is not InvalidFileLocalDocumentException)
        {
            driverFailed = true;
            RecordDriverFailure(ex);
        }

        if (!driverFailed)
        {
            try
            {
                foreach (var (owner, node) in ExecutableRoots.Bodies(_context))
                {
                    var root = BuildRoot(_context, owner, node);
                    foreach (var registration in _registrations)
                        registration.Invoke(() => registration.Consumer.OnBodyRoot(root));
                }
            }
            catch (Exception ex) when (ex is not InvalidFileLocalDocumentException)
            {
                RecordDriverFailure(ex);
            }
        }

        foreach (var registration in _registrations)
        {
            registration.Invoke(registration.Consumer.OnComplete);
            if (registration.Failure == null)
                registration.MarkCompleted();
        }
    }

    private void RecordDriverFailure(Exception exception)
    {
        foreach (var registration in _registrations)
            registration.RecordFailure(exception);
    }

    internal static ExecutableBodyRoot BuildRoot(ExtractionContextBase context, ISymbol owner, SyntaxNode node)
    {
        CompilationFactExtractor.BodyRootTestFault.Value?.Invoke(owner, node);
        var model = context.GetOrCreateSemanticModel(node.SyntaxTree);
        var outer = ExecutableRoots.Operations(node, model).ToArray();
        var operations = new List<IOperation>();
        var invocations = new List<IInvocationOperation>();
        foreach (var rootOperation in outer)
        {
            foreach (var operation in rootOperation.DescendantsAndSelf())
            {
                operations.Add(operation);
                if (operation is IInvocationOperation invocation)
                    invocations.Add(invocation);
            }
        }

        return new ExecutableBodyRoot(owner, node, model, outer, operations, invocations);
    }

    internal static void DispatchRoot(
        ExtractionContextBase context, ISymbol owner, SyntaxNode node, IExecutableBodyConsumer consumer)
    {
        consumer.OnBodyRoot(BuildRoot(context, owner, node));
    }

    internal static void ThrowIfFailed(ExecutableBodyConsumerRegistration registration)
    {
        if (registration.Failure is { } failure)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class ExecutableBodyPassContext(ProjectExtractionInputs inputs) : ExtractionContextBase(inputs);
}
