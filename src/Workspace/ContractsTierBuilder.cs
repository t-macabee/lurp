using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

/// <summary>
///     Surfaces the anchor's contracts: base types, implemented interfaces, and
///     overridden members. Member-level contract edges (Overrides) are reached
///     through the effective anchor scope, so a type anchor surfaces the same
///     contracts its members carry. Targets declared outside the snapshot (e.g.
///     framework base types from referenced assemblies) are surfaced as items
///     derived from the persisted edge instead of being dropped, so an external
///     contract is never reported as absent; the inclusion reason marks them as
///     external.
/// </summary>
internal sealed class ContractsTierBuilder(ContextTierContext context) : IContextTierBuilder
{
    private static readonly HashSet<string> _allowedKinds =
    [
        nameof(EdgeKind.Inherits),
        nameof(EdgeKind.Implements),
        nameof(EdgeKind.Overrides)
    ];

    string IContextTierBuilder.Name => "contracts";

    string IContextTierBuilder.InclusionReason => "Compiler-resolved contracts implemented or overridden by the anchor.";

    TierBindingScope IContextTierBuilder.BindingScope => TierBindingScope.AnchorDocuments;

    List<CapsuleItem> IContextTierBuilder.Build()
    {
        var results = new List<CapsuleItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var effective = context.EffectiveSymbolIds;
        var outgoingBySymbol = context.TraversalGraph.ReadOutgoing(effective, _allowedKinds, context.CancellationToken);
        var incomingBySymbol = context.TraversalGraph.ReadIncoming(effective, [nameof(EdgeKind.MayDispatchTo)], context.CancellationToken);
        var dispatchSources = incomingBySymbol.Values
            .SelectMany(static edges => edges)
            .Where(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))
            .Select(static edge => edge.SourceSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (dispatchSources.Count > 0)
            context.TraversalGraph.PrepareDeclaringTypes(dispatchSources, context.CancellationToken);

        foreach (var symbolId in effective)
        {
            context.ThrowIfCancellationRequested();
            var outgoing = outgoingBySymbol.GetValueOrDefault(symbolId, [])
                .Where(edge => _allowedKinds.Contains(edge.Kind) && edge.TargetSymbolId != symbolId)
                .ToList();
            outgoing.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: false));
            foreach (var edge in outgoing)
            {
                if (!seen.Add(edge.TargetSymbolId))
                    continue;

                var item = context.BuildCapsuleItem(edge.TargetSymbolId, edge.Kind, edge.Provenance,
                    "Contract directly inherited, implemented, or overridden by the anchor.");
                if (item != null)
                {
                    results.Add(item);
                    continue;
                }

                if (context.GetSymbolInfo(edge.TargetSymbolId) != null)
                    continue;

                var external = BuildExternalItem(edge);
                if (external != null)
                    results.Add(external);
            }

            var incoming = incomingBySymbol.GetValueOrDefault(symbolId, [])
                .Where(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo) && context.IsProvedInterfaceDispatch(edge))
                .ToList();
            incoming.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: true));
            foreach (var edge in incoming)
            {
                context.ThrowIfCancellationRequested();
                if (!seen.Add(edge.SourceSymbolId))
                    continue;

                if (context.BuildCapsuleItem(edge.SourceSymbolId, edge.Kind, edge.Provenance,
                        "Interface member implemented by the anchor.") is { } item)
                    results.Add(item);
            }
        }

        return results;
    }

    private static CapsuleItem? BuildExternalItem(EdgeRecord edge)
    {
        var symbolId = SymbolId.Parse(edge.TargetSymbolId);
        var kind = ExternalSymbolKind(symbolId.DocCommentId);
        if (kind == null)
            return null;

        return new CapsuleItem(
            edge.TargetSymbolId,
            kind,
            symbolId.DocCommentId[(symbolId.DocCommentId.IndexOf(':') + 1)..],
            edge.Provenance,
            edge.Kind,
            null,
            null,
            "External contract: base type, interface, or overridden member declared outside this snapshot.");
    }

    private static string? ExternalSymbolKind(string docCommentId)
    {
        if (docCommentId.Length < 2 || docCommentId[1] != ':')
            return null;

        return docCommentId[0] switch
        {
            'T' => nameof(IndexedSymbolKind.Type),
            'M' => nameof(IndexedSymbolKind.Method),
            'P' => nameof(IndexedSymbolKind.Property),
            'F' => nameof(IndexedSymbolKind.Field),
            'E' => nameof(IndexedSymbolKind.Event),
            'N' => nameof(IndexedSymbolKind.Namespace),
            _ => null
        };
    }
}