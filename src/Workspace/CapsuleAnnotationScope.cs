namespace Lurp.Workspace;

internal sealed class CapsuleAnnotationScope
{
    private const string MediatRPatternKind = "unmodeled_mediatr_pattern";

    private readonly IReadOnlyCollection<string> _containingTypes;
    private readonly bool _hasEffectiveHandles;
    private readonly CancellationToken _cancellationToken;
    private readonly List<AnnotationRecord> _constraints = [];
    private readonly List<AnnotationRecord> _patterns = [];

    internal CapsuleAnnotationScope(IReadOnlyCollection<string> containingTypes, bool hasEffectiveHandles,
        IEnumerable<AnnotationRecord> annotations, CancellationToken cancellationToken = default)
    {
        _containingTypes = containingTypes;
        _hasEffectiveHandles = hasEffectiveHandles;
        _cancellationToken = cancellationToken;
        foreach (var annotation in annotations)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (annotation.Kind == MediatRPatternKind)
                _patterns.Add(annotation);
            else if (IsConstraintKind(annotation.Kind))
                _constraints.Add(annotation);
        }
    }

    internal static CapsuleAnnotationScope Read(ContextTierContext context)
    {
        context.ThrowIfCancellationRequested();
        var rows = context.EdgeStore.GetAnnotations(context.SnapshotId);
        if (rows.Count == 0)
            return new CapsuleAnnotationScope([], false, []);

        var effective = context.EffectiveSymbolIds;
        var incomingHandles = context.TraversalGraph.ReadIncoming(effective, [nameof(EdgeKind.Handles)], context.CancellationToken);
        var outgoingHandles = context.TraversalGraph.ReadOutgoing(effective, [nameof(EdgeKind.Handles)], context.CancellationToken);
        var hasEffectiveHandles = effective.Any(id =>
            incomingHandles.GetValueOrDefault(id, []).Any(IsHandles) ||
            outgoingHandles.GetValueOrDefault(id, []).Any(IsHandles));
        return new CapsuleAnnotationScope(FindContainingTypes(context), hasEffectiveHandles, rows, context.CancellationToken);
    }

    internal void AddConstraints(ContextCapsule capsule)
    {
        if (_constraints.Count == 0)
            return;
        var scope = EmittedSymbols(capsule, out _);
        foreach (var annotation in _constraints)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (scope.Contains(annotation.SymbolId))
                capsule.Constraints.Add(ToConstraint(annotation));
        }
    }

    internal HashSet<string> ConstraintScope(ContextCapsule capsule) =>
        _constraints.Count == 0 ? new HashSet<string>(StringComparer.Ordinal) : EmittedSymbols(capsule, out _);

    internal IEnumerable<CapsuleConstraint> ConstraintsOf(string symbolId) =>
        _constraints.Where(annotation => string.Equals(annotation.SymbolId, symbolId, StringComparison.Ordinal)).Select(ToConstraint);

    private static CapsuleConstraint ToConstraint(AnnotationRecord annotation) =>
        new(annotation.Value, "annotation", annotation.Kind, annotation.SymbolId);

    internal void RetainConstraints(ContextCapsule capsule)
    {
        if (capsule.Constraints.Count == 0)
            return;
        var scope = EmittedSymbols(capsule, out _);
        capsule.Constraints.RemoveAll(constraint => constraint.SymbolId != null && !scope.Contains(constraint.SymbolId));
    }

    internal IEnumerable<AnnotationRecord> MediatRPatterns(ContextCapsule capsule)
    {
        if (_patterns.Count == 0)
            return [];
        var scope = EmittedSymbols(capsule, out var hasEmittedHandles);
        var hasHandles = _hasEffectiveHandles || hasEmittedHandles;
        return _patterns.Where(annotation => scope.Contains(annotation.SymbolId) ||
            (hasHandles && IsWrapper(annotation.Value)));
    }

    private HashSet<string> EmittedSymbols(ContextCapsule capsule, out bool hasHandles)
    {
        var ids = new HashSet<string>(_containingTypes, StringComparer.Ordinal) { capsule.Anchor.SymbolId };
        hasHandles = false;
        // affected_public_surfaces adds no symbol: each entry refers to the anchor or to an item
        // of a tier, and the trim order clears the surfaces before any tier.
        foreach (var item in ContextAssembler.EnumerateEmittedItems(capsule))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            ids.Add(item.SymbolId);
            hasHandles |= item.EdgeKind == nameof(EdgeKind.Handles);
        }

        foreach (var path in capsule.IncomingPaths.Concat(capsule.OutgoingPaths))
            foreach (var hop in path.Hops)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                ids.Add(hop.SourceSymbolId);
                ids.Add(hop.TargetSymbolId);
            }
        return ids;
    }

    private static HashSet<string> FindContainingTypes(ContextTierContext context)
    {
        var anchor = context.SymbolId.Value;
        var visited = new HashSet<string>(StringComparer.Ordinal) { anchor };
        var current = new List<string> { anchor };
        var kinds = new[] { nameof(EdgeKind.Declares), nameof(EdgeKind.Contains) };
        while (current.Count > 0)
        {
            var incomingBySymbol = context.TraversalGraph.ReadIncoming(current, kinds, context.CancellationToken);
            var next = new List<string>();
            foreach (var id in current)
            {
                context.ThrowIfCancellationRequested();
                var kind = SymbolId.DocCommentIdOf(id) is ['T', ':', ..]
                    ? nameof(EdgeKind.Contains)
                    : nameof(EdgeKind.Declares);
                foreach (var edge in incomingBySymbol.GetValueOrDefault(id, []))
                {
                    if (edge.Kind == kind && SymbolId.DocCommentIdOf(edge.SourceSymbolId) is ['T', ':', ..] &&
                        visited.Add(edge.SourceSymbolId))
                        next.Add(edge.SourceSymbolId);
                }
            }
            current = next;
        }
        visited.Remove(anchor);
        return visited;
    }

    private static bool IsHandles(EdgeRecord edge) => edge.Kind == nameof(EdgeKind.Handles);

    private static bool IsWrapper(string pattern) =>
        pattern is "IPipelineBehavior" or "IRequestPreProcessor" or "IRequestPostProcessor" or "IRequestExceptionHandler";

    private static bool IsConstraintKind(string kind) =>
        kind.Equals("constraint", StringComparison.OrdinalIgnoreCase) ||
        kind.Equals("invariant", StringComparison.OrdinalIgnoreCase) ||
        kind.EndsWith("_constraint", StringComparison.OrdinalIgnoreCase) ||
        kind.EndsWith("_invariant", StringComparison.OrdinalIgnoreCase);
}
