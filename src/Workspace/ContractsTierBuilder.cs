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

    ContextTierContext IContextTierBuilder.Context => context;

    IEnumerable<ContextTierCandidate> IContextTierBuilder.EnumerateCandidates()
    {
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
        {
            context.TraversalGraph.PrepareDeclaringTypes(dispatchSources, context.CancellationToken);
            var ownerTypes = dispatchSources
                .SelectMany(id => context.TraversalGraph.GetDeclaringTypeIds(id, context.CancellationToken))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (ownerTypes.Count > 0)
                context.PrefetchSymbols(ownerTypes);
        }

        foreach (var symbolId in effective)
        {
            context.ThrowIfCancellationRequested();
            var outgoing = outgoingBySymbol.GetValueOrDefault(symbolId, [])
                .Where(edge => _allowedKinds.Contains(edge.Kind) && edge.TargetSymbolId != symbolId)
                .ToList();
            outgoing.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: false));
            foreach (var edge in outgoing)
            {
                context.ThrowIfCancellationRequested();
                if (!seen.Add(edge.TargetSymbolId))
                    continue;

                yield return new ContextTierCandidate(edge.TargetSymbolId, edge.Kind, edge.Provenance,
                    "Contract directly inherited, implemented, or overridden by the anchor.",
                    ExternalContract: true);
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

                yield return new ContextTierCandidate(edge.SourceSymbolId, edge.Kind, edge.Provenance,
                    "Interface member implemented by the anchor.");
            }
        }
    }
}
