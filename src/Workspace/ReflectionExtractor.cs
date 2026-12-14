using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Diagnostics;

namespace Lurp.Workspace;

public sealed class ReflectionExtractor
{
    internal static readonly AsyncLocal<Action<SyntaxTree>?> CandidateScanObserver = new();

    private readonly ProjectExtractionInputs _inputs;
    private readonly ReflectionExtractionContext _context;

    internal ReflectionExtractor(ProjectExtractionInputs inputs)
    {
        _inputs = inputs;
        _context = new ReflectionExtractionContext(inputs);
    }

    public List<CompilationFactExtractor.ExtractionMeasurement> Measurements { get; } = [];

    public List<EdgeRecord> Extract()
    {
        var consumer = CreateBodyConsumer(out var getResult);
        var pass = new ExecutableBodyPass(_inputs);
        var registration = pass.Add(consumer);
        pass.Run();
        ExecutableBodyPass.ThrowIfFailed(registration);
        var output = getResult();
        Measurements.AddRange(output.Measurements);
        return output.Edges;
    }

    internal IExecutableBodyConsumer CreateBodyConsumer(out Func<ReflectionExtractionOutput> getResult)
    {
        var consumer = new ReflectionBodyConsumer(_context);
        getResult = () => consumer.Output;
        return consumer;
    }
}

internal sealed record ReflectionExtractionOutput(
    List<EdgeRecord> Edges,
    List<CompilationFactExtractor.ExtractionMeasurement> Measurements);

internal sealed class ReflectionBodyConsumer : IExecutableBodyConsumer
{
    private readonly ReflectionExtractionContext _context;
    private readonly Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>> _rootIndex = [];
    private readonly Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>> _attributeIndex = [];
    private readonly List<EdgeRecord> _edges = [];
    private readonly List<CompilationFactExtractor.ExtractionMeasurement> _measurements = [];
    private ReflectionExtractionOutput _output = new([], []);

    internal ReflectionBodyConsumer(ReflectionExtractionContext context)
    {
        _context = context;
    }

    internal ReflectionExtractionOutput Output => _output;

    public void OnAttribute(ISymbol owner, AttributeData attribute)
    {
        if (attribute.ApplicationSyntaxReference is { } application && _context.IsInScope(application.SyntaxTree))
            Add(_attributeIndex, application.SyntaxTree, application.Span, owner);
    }

    public void OnBodyRoot(ExecutableBodyRoot root)
    {
        Add(_rootIndex, root.Node.SyntaxTree, root.Node.Span, root.Owner);
        foreach (var operation in root.Operations)
            _context.RegisterBoundOperation(operation);
    }

    public void OnComplete()
    {
        var index = new Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>>();
        foreach (var (tree, entries) in _rootIndex)
            GetOrAdd(index, tree).AddRange(entries);
        foreach (var (tree, entries) in _attributeIndex)
            GetOrAdd(index, tree).AddRange(entries);
        _context.SetRootIndex(index);

        var typeOf = new TypeOfReflectionExtractor(_context);
        var nameOf = new NameOfReflectionExtractor(_context);
        var strings = new StringLiteralReflectionExtractor(_context);
        var unknown = new UnknownPatternReflectionExtractor(_context);
        var extractors = new (string Name, Func<ReflectionCandidates, SemanticModel, IEnumerable<EdgeRecord>> Run)[]
        {
            (nameof(TypeOfReflectionExtractor), (candidates, model) => typeOf.Extract(candidates.TypeOfs, model)),
            (nameof(NameOfReflectionExtractor), (candidates, model) => nameOf.Extract(candidates.Invocations, model)),
            (nameof(StringLiteralReflectionExtractor), (candidates, model) => strings.Extract(candidates.Literals, model)),
            (nameof(UnknownPatternReflectionExtractor), (candidates, model) => unknown.Extract(candidates.Invocations, model))
        };
        var measurements = new (long ElapsedMs, long AllocatedBytes)[extractors.Length];

        foreach (var syntaxTree in _context.Compilation.SyntaxTrees)
        {
            if (!_context.IsInScope(syntaxTree))
                continue;

            var root = syntaxTree.GetRoot();
            var semanticModel = _context.GetOrCreateSemanticModel(syntaxTree);
            var candidates = ReflectionCandidates.Collect(root);
            for (var i = 0; i < extractors.Length; i++)
            {
                var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                var stopwatch = Stopwatch.StartNew();
                _edges.AddRange(extractors[i].Run(candidates, semanticModel));
                stopwatch.Stop();
                measurements[i].ElapsedMs += stopwatch.ElapsedMilliseconds;
                measurements[i].AllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            }

            _context.ClearBoundOperations(syntaxTree);
        }

        for (var i = 0; i < extractors.Length; i++)
        {
            _measurements.Add(new CompilationFactExtractor.ExtractionMeasurement(
                extractors[i].Name,
                measurements[i].ElapsedMs,
                measurements[i].AllocatedBytes));
        }

        _output = new ReflectionExtractionOutput(_edges, _measurements);
    }

    private static void Add(
        Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>> index,
        SyntaxTree tree, TextSpan span, ISymbol owner)
    {
        GetOrAdd(index, tree).Add((span, owner));
    }

    private static List<(TextSpan Span, ISymbol Owner)> GetOrAdd(
        Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>> index, SyntaxTree tree)
    {
        if (!index.TryGetValue(tree, out var roots))
        {
            roots = [];
            index.Add(tree, roots);
        }

        return roots;
    }

    private sealed record ReflectionCandidates(
        List<TypeOfExpressionSyntax> TypeOfs,
        List<InvocationExpressionSyntax> Invocations,
        List<LiteralExpressionSyntax> Literals)
    {
        internal static ReflectionCandidates Collect(SyntaxNode root)
        {
            ReflectionExtractor.CandidateScanObserver.Value?.Invoke(root.SyntaxTree);
            var typeOfs = new List<TypeOfExpressionSyntax>();
            var invocations = new List<InvocationExpressionSyntax>();
            var literals = new List<LiteralExpressionSyntax>();
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case TypeOfExpressionSyntax typeOf:
                        typeOfs.Add(typeOf);
                        break;
                    case InvocationExpressionSyntax invocation:
                        invocations.Add(invocation);
                        break;
                    case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                        literals.Add(literal);
                        break;
                }
            }

            return new ReflectionCandidates(typeOfs, invocations, literals);
        }
    }
}
