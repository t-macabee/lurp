using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

internal sealed class SurroundingSiblingsTierBuilder(ContextTierContext context) : IContextTierBuilder
{
    private const string SiblingInclusionReason =
        "Sibling declaration sharing the anchor's containing declaration.";

    string IContextTierBuilder.Name => "surrounding_source";

    string IContextTierBuilder.InclusionReason => "Sibling declarations sharing the anchor's containing declaration.";

    TierBindingScope IContextTierBuilder.BindingScope => TierBindingScope.AnchorDocuments;

    /// <summary>
    ///     The number of siblings that the last <see cref="IContextTierBuilder.Build" /> left out
    ///     because the anchor source already holds all of their source. Always 0 on a standalone
    ///     tier page, which has no anchor source.
    /// </summary>
    internal int AnchorCoveredCount { get; private set; }

    List<CapsuleItem> IContextTierBuilder.Build()
    {
        var siblings = new List<(string SymbolId, string EdgeKind, string Provenance)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (context.SymbolId.IsType)
        {
            // A type anchor's surrounding/local source is its own declared
            // members (and the nested types it contains). Namespaces are not
            // graph nodes, so no namespace sibling relationship is invented.
            AddSiblings(siblings, seen, context.SymbolId.Value, includeDeclares: true, includeContains: true);

            // Nested types retain distinct Contains semantics: a nested type's
            // siblings are the other nested types of its containing type.
            var containingParent = FindOuterParentId();
            if (containingParent != null)
                AddSiblings(siblings, seen, containingParent, includeDeclares: false, includeContains: true);
        }
        else
        {
            // A member anchor resolves its containing type through the incoming
            // Declares edge (type -> member); Contains is accepted where it carries
            // distinct nested-type containment semantics.
            var parentId = FindContainingParentId();
            if (parentId != null)
                AddSiblings(siblings, seen, parentId, includeDeclares: true, includeContains: true);
        }

        var covered = FindAnchorCovered(siblings);
        AnchorCoveredCount = covered.Count;

        var results = new List<CapsuleItem>();
        foreach (var (symbolId, edgeKind, provenance) in siblings)
        {
            if (covered.Contains(symbolId))
                continue;
            var item = context.BuildCapsuleItem(symbolId, edgeKind, provenance, SiblingInclusionReason);
            if (item != null)
                results.Add(item);
        }

        return results;
    }

    /// <summary>
    ///     In an assembled capsule, the siblings whose every delivered source span lies inside a
    ///     span of the anchor source in the same document version: the members that the anchor's
    ///     declaration parts contain, and the accessors of a property or event anchor. Repeating
    ///     them would deliver the same source twice. A sibling with no delivered source repeats
    ///     nothing and stays.
    /// </summary>
    private HashSet<string> FindAnchorCovered(List<(string SymbolId, string EdgeKind, string Provenance)> siblings)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        if (context.AnchorSourceSpans is not { Count: > 0 } anchorSpans || siblings.Count == 0)
            return covered;

        context.ThrowIfCancellationRequested();
        var spansBySymbol = context.DeclarationStore.GetDeclarationSourceSpans(context.SnapshotId,
            siblings.Select(static sibling => sibling.SymbolId).Distinct(StringComparer.Ordinal), context.IncludeGenerated);
        foreach (var (symbolId, spans) in spansBySymbol)
            if (spans.Count > 0 && spans.All(span => anchorSpans.Any(span.IsInside)))
                covered.Add(symbolId);

        return covered;
    }

    private string? FindContainingParentId()
    {
        context.ThrowIfCancellationRequested();
        var candidates = context.GetIncomingEdges(context.SymbolId.Value)
            .Where(edge => edge.Kind == nameof(EdgeKind.Declares) || edge.Kind == nameof(EdgeKind.Contains))
            .ToList();
        candidates.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: true));
        return candidates.Select(edge => edge.SourceSymbolId).FirstOrDefault();
    }

    private string? FindOuterParentId()
    {
        context.ThrowIfCancellationRequested();
        var candidates = context.GetIncomingEdges(context.SymbolId.Value)
            .Where(edge => edge.Kind == nameof(EdgeKind.Contains) &&
                           SymbolId.DocCommentIdOf(edge.SourceSymbolId) is ['T', ':', ..])
            .ToList();
        candidates.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: true));
        return candidates.Select(edge => edge.SourceSymbolId).FirstOrDefault();
    }

    private void AddSiblings(List<(string SymbolId, string EdgeKind, string Provenance)> siblings,
        HashSet<string> seen, string parentId, bool includeDeclares, bool includeContains)
    {
        context.ThrowIfCancellationRequested();
        var candidates = context.GetOutgoingEdges(parentId)
            .Where(edge =>
            {
                var isDeclares = edge.Kind == nameof(EdgeKind.Declares);
                var isContains = edge.Kind == nameof(EdgeKind.Contains);
                return (isDeclares && includeDeclares) || (isContains && includeContains);
            })
            .Where(edge => edge.TargetSymbolId != context.SymbolId.Value)
            .ToList();
        candidates.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: false));
        foreach (var edge in candidates)
        {
            if (!seen.Add(edge.TargetSymbolId))
                continue;

            siblings.Add((edge.TargetSymbolId, edge.Kind, edge.Provenance));
        }
    }
}
