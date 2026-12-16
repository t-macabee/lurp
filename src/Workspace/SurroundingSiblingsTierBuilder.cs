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
    ///     The number of siblings that the last <see cref="IContextTierBuilder.EnumerateCandidates" /> left out
    ///     because the anchor source already holds all of their source. Always 0 on a standalone
    ///     tier page, which has no anchor source.
    /// </summary>
    internal int AnchorCoveredCount { get; private set; }

    ContextTierContext IContextTierBuilder.Context => context;

    IEnumerable<ContextTierCandidate> IContextTierBuilder.EnumerateCandidates()
    {
        var siblings = new List<(string SymbolId, string EdgeKind, string Provenance)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var anchorId = context.SymbolId.Value;
        var pairKinds = new[] { nameof(EdgeKind.Declares), nameof(EdgeKind.Contains) };
        var anchorIncoming = context.TraversalGraph.ReadIncoming(anchorId, pairKinds, context.CancellationToken);
        var outgoingOwners = new List<string> { anchorId };
        string? parentId = null;
        var includeDeclares = true;
        var includeContains = true;
        if (context.SymbolId.IsType)
        {
            // A type anchor's surrounding/local source is its own declared
            // members (and the nested types it contains). Namespaces are not
            // graph nodes, so no namespace sibling relationship is invented.
            // Nested types retain distinct Contains semantics: a nested type's
            // siblings are the other nested types of its containing type.
            parentId = FirstParent(anchorIncoming, edge => edge.Kind == nameof(EdgeKind.Contains) &&
                                                           SymbolId.DocCommentIdOf(edge.SourceSymbolId) is ['T', ':', ..]);
            if (parentId != null)
                outgoingOwners.Add(parentId);
            else
                includeDeclares = false;
        }
        else
        {
            // A member anchor resolves its containing type through the incoming
            // Declares edge (type -> member); Contains is accepted where it carries
            // distinct nested-type containment semantics.
            parentId = FirstParent(anchorIncoming, edge => edge.Kind == nameof(EdgeKind.Declares) || edge.Kind == nameof(EdgeKind.Contains));
            if (parentId != null)
                outgoingOwners.Add(parentId);
        }

        var outgoingByOwner = context.TraversalGraph.ReadOutgoing(outgoingOwners, pairKinds, context.CancellationToken);
        if (context.SymbolId.IsType)
        {
            AddSiblings(siblings, seen, outgoingByOwner.GetValueOrDefault(anchorId, []), anchorId, includeDeclares: true, includeContains: true);
            if (parentId != null)
                AddSiblings(siblings, seen, outgoingByOwner.GetValueOrDefault(parentId, []), anchorId, includeDeclares: false, includeContains: true);
        }
        else if (parentId != null)
        {
            AddSiblings(siblings, seen, outgoingByOwner.GetValueOrDefault(parentId, []), anchorId, includeDeclares: includeDeclares, includeContains: includeContains);
        }

        var covered = FindAnchorCovered(siblings);
        AnchorCoveredCount = covered.Count;

        foreach (var (symbolId, edgeKind, provenance) in siblings)
        {
            context.ThrowIfCancellationRequested();
            if (covered.Contains(symbolId))
                continue;
            yield return new ContextTierCandidate(symbolId, edgeKind, provenance, SiblingInclusionReason);
        }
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
        var spansBySymbol = context.GetDeclarationSourceSpans(siblings.Select(static sibling => sibling.SymbolId));
        foreach (var (symbolId, spans) in spansBySymbol)
            if (spans.Count > 0 && spans.All(span => anchorSpans.Any(span.IsInside)))
                covered.Add(symbolId);

        return covered;
    }

    private string? FirstParent(List<EdgeRecord> incoming, Func<EdgeRecord, bool> filter)
    {
        context.ThrowIfCancellationRequested();
        var candidates = incoming.Where(filter).ToList();
        candidates.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: true));
        return candidates.Select(edge => edge.SourceSymbolId).FirstOrDefault();
    }

    private void AddSiblings(List<(string SymbolId, string EdgeKind, string Provenance)> siblings,
        HashSet<string> seen, List<EdgeRecord> outgoing, string anchorId, bool includeDeclares, bool includeContains)
    {
        context.ThrowIfCancellationRequested();
        var candidates = outgoing
            .Where(edge =>
            {
                var isDeclares = edge.Kind == nameof(EdgeKind.Declares);
                var isContains = edge.Kind == nameof(EdgeKind.Contains);
                return (isDeclares && includeDeclares) || (isContains && includeContains);
            })
            .Where(edge => edge.TargetSymbolId != anchorId)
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
