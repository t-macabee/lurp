using System.Diagnostics;

namespace Lurp.Workspace;

public sealed class MemberEdgeExtractor
{
    private readonly MemberEdgeExtractionContext _context;
    private readonly IMemberEdgeExtractor[] _nonBodyExtractors;

    internal MemberEdgeExtractor(ProjectExtractionInputs inputs)
    {
        _context = new MemberEdgeExtractionContext(inputs);

        _nonBodyExtractors =
        [
            new DeclaresEdgeExtractor(_context),
            new OverridesEdgeExtractor(_context),
            new ReturnsEdgeExtractor(_context),
            new ParameterDependencyEdgeExtractor(_context)
        ];
        OperationShape = new OperationShapeExtractor(_context);
    }

    internal OperationShapeExtractor OperationShape { get; }

    public List<CompilationFactExtractor.ExtractionMeasurement> Measurements { get; } = [];

    internal List<EdgeRecord> ExtractNonBody()
    {
        var allEdges = new List<EdgeRecord>();
        foreach (var extractor in _nonBodyExtractors)
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var stopwatch = Stopwatch.StartNew();
            var extracted = extractor.Extract();
            stopwatch.Stop();
            allEdges.AddRange(extracted);
            Measurements.Add(new CompilationFactExtractor.ExtractionMeasurement(
                extractor.GetType().Name,
                stopwatch.ElapsedMilliseconds,
                GC.GetAllocatedBytesForCurrentThread() - allocatedBefore));
        }

        return allEdges;
    }

    public List<EdgeRecord> ExtractAll()
    {
        var allEdges = ExtractNonBody();
        var consumer = new OperationShapeBodyConsumer(OperationShape);
        var pass = new ExecutableBodyPass(_context.Inputs);
        var registration = pass.Add(consumer);
        pass.Run();
        ExecutableBodyPass.ThrowIfFailed(registration);
        allEdges.AddRange(consumer.Edges);
        Measurements.Add(new CompilationFactExtractor.ExtractionMeasurement(
            "OperationShapeExtractor",
            registration.ElapsedMilliseconds,
            registration.AllocatedBytes));
        return allEdges;
    }
}
