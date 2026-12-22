using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using System.Diagnostics;

namespace Lurp.Workspace;

public sealed class ReflectionExtractor
{
    internal static readonly AsyncLocal<Action<SyntaxNode>?> CandidateScanObserver = new();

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
    private readonly Dictionary<SyntaxTree, ReflectionCandidates> _candidates = [];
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
        {
            _context.RegisterBoundOperation(operation);
            var syntax = operation.Syntax;
            if (ReflectionCandidates.IsCandidate(syntax))
                CandidatesOf(syntax.SyntaxTree).Add(syntax);

            if (operation is ILocalFunctionOperation or IAnonymousFunctionOperation)
                AddAttributeCandidates(syntax);
        }
    }

    public void OnComplete()
    {
        var index = new Dictionary<SyntaxTree, List<(TextSpan Span, ISymbol Owner)>>();
        foreach (var (tree, entries) in _rootIndex)
            GetOrAdd(index, tree).AddRange(entries);
        foreach (var (tree, entries) in _attributeIndex)
            GetOrAdd(index, tree).AddRange(entries);
        _context.SetRootIndex(index);
        foreach (var declaration in ExecutableRoots.Declarations(_context))
            AddAttributeCandidates(declaration);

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

            AddAttributeCandidates(syntaxTree.GetRoot());
            if (!_candidates.Remove(syntaxTree, out var candidates))
            {
                _context.ClearBoundOperations(syntaxTree);
                continue;
            }

            candidates.SortBySyntaxOrder();
            var semanticModel = _context.GetOrCreateSemanticModel(syntaxTree);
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

    private void AddAttributeCandidates(SyntaxNode declaration)
    {
        foreach (var attributeList in ExecutableRoots.AttributeListsOf(declaration))
            CandidatesOf(attributeList.SyntaxTree).AddSubtree(attributeList);
    }

    private ReflectionCandidates CandidatesOf(SyntaxTree tree)
    {
        if (!_candidates.TryGetValue(tree, out var candidates))
        {
            candidates = new ReflectionCandidates();
            _candidates.Add(tree, candidates);
        }

        return candidates;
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

    private sealed class ReflectionCandidates
    {
        private readonly HashSet<(SyntaxKind Kind, TextSpan Span)> _seen = [];

        internal List<TypeOfExpressionSyntax> TypeOfs { get; } = [];
        internal List<InvocationExpressionSyntax> Invocations { get; } = [];
        internal List<LiteralExpressionSyntax> Literals { get; } = [];

        internal static bool IsCandidate(SyntaxNode node) =>
            node.Kind() is SyntaxKind.TypeOfExpression or SyntaxKind.InvocationExpression or SyntaxKind.StringLiteralExpression;

        internal void Add(SyntaxNode node)
        {
            if (!_seen.Add((node.Kind(), node.Span)))
                return;

            switch (node)
            {
                case TypeOfExpressionSyntax typeOf:
                    TypeOfs.Add(typeOf);
                    break;
                case InvocationExpressionSyntax invocation:
                    Invocations.Add(invocation);
                    break;
                case LiteralExpressionSyntax literal:
                    Literals.Add(literal);
                    break;
            }
        }

        internal void AddSubtree(AttributeListSyntax attributeList)
        {
            ReflectionExtractor.CandidateScanObserver.Value?.Invoke(attributeList);
            foreach (var node in attributeList.DescendantNodes())
            {
                if (IsCandidate(node))
                    Add(node);
            }
        }

        internal void SortBySyntaxOrder()
        {
            TypeOfs.Sort(CompareSyntaxOrder);
            Invocations.Sort(CompareSyntaxOrder);
            Literals.Sort(CompareSyntaxOrder);
        }

        private static int CompareSyntaxOrder(SyntaxNode left, SyntaxNode right)
        {
            var byStart = left.SpanStart.CompareTo(right.SpanStart);
            return byStart != 0 ? byStart : right.Span.Length.CompareTo(left.Span.Length);
        }
    }
}
