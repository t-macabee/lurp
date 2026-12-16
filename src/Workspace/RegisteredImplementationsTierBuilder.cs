using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

internal sealed class RegisteredImplementationsTierBuilder(ContextTierContext context) : IContextTierBuilder
{
    string IContextTierBuilder.Name => "registered_implementations";

    string IContextTierBuilder.InclusionReason => "Persisted dispatch, registration, or handler targets relevant at runtime.";

    TierBindingScope IContextTierBuilder.BindingScope => TierBindingScope.CallerProjects;

    string? IContextTierBuilder.EmptyReason =>
        context.HasUnmodeledRegistrations() ? "unmodeled_construct" : null;

    ContextTierContext IContextTierBuilder.Context => context;

    IEnumerable<ContextTierCandidate> IContextTierBuilder.EnumerateCandidates()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var incomingKinds = new HashSet<string>
        {
            nameof(EdgeKind.MayDispatchTo),
            nameof(EdgeKind.Registers)
        };
        var outgoingKinds = new HashSet<string>
        {
            nameof(EdgeKind.MayDispatchTo),
            nameof(EdgeKind.Handles),
            nameof(EdgeKind.Registers)
        };

        // DI registration is a type-level fact: `AddHostedService<TPublisher>()`
        // registers the type, never the member the capsule is anchored on. A
        // member anchor must therefore also consult its declaring type, or the
        // registration that put the anchor on the runtime path is invisible in
        // the tier named after it (it would surface only as an uncertainty).
        // The type-anchor direction is already covered: EffectiveSymbolIds
        // expands a type anchor to its declared members.
        var scopeIds = RegistrationScopeIds();
        var incomingBySymbol = context.TraversalGraph.ReadIncoming(scopeIds, incomingKinds, context.CancellationToken);
        var outgoingBySymbol = context.TraversalGraph.ReadOutgoing(scopeIds, outgoingKinds, context.CancellationToken);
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

        foreach (var symbolId in scopeIds)
        {
            context.ThrowIfCancellationRequested();
            // D134: a self edge (a type registered as its own implementation) is no neighbour.
            var incomingEdges = incomingBySymbol.GetValueOrDefault(symbolId, [])
                .Where(edge => incomingKinds.Contains(edge.Kind) && edge.SourceSymbolId != symbolId &&
                               !context.IsProvedInterfaceDispatch(edge))
                .ToList();
            incomingEdges.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: true));
            foreach (var edge in incomingEdges)
            {
                context.ThrowIfCancellationRequested();
                var sourceId = edge.SourceSymbolId;
                if (!seen.Add(sourceId))
                    continue;

                yield return new ContextTierCandidate(sourceId, edge.Kind, edge.Provenance,
                    "Persisted runtime dispatch or registration source for the anchor.");
            }

            var outgoingEdges = outgoingBySymbol.GetValueOrDefault(symbolId, [])
                .Where(edge => outgoingKinds.Contains(edge.Kind) && edge.TargetSymbolId != symbolId)
                .ToList();
            outgoingEdges.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: false));
            foreach (var edge in outgoingEdges)
            {
                context.ThrowIfCancellationRequested();
                var targetId = edge.TargetSymbolId;
                if (!seen.Add(targetId))
                    continue;

                yield return new ContextTierCandidate(targetId, edge.Kind, edge.Provenance,
                    "Persisted runtime dispatch, handler, or registration target of the anchor.");
            }
        }
    }

    private List<string> RegistrationScopeIds()
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var effective = context.EffectiveSymbolIds;
        var declaring = context.TraversalGraph.ReadIncoming(effective, [nameof(EdgeKind.Declares)], context.CancellationToken);

        foreach (var symbolId in effective)
        {
            context.ThrowIfCancellationRequested();
            if (seen.Add(symbolId))
                ids.Add(symbolId);

            foreach (var owner in declaring.GetValueOrDefault(symbolId, [])
                         .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
                         .Select(edge => edge.SourceSymbolId)
                         .Distinct(StringComparer.Ordinal)
                         .Order(StringComparer.Ordinal))
                if (seen.Add(owner))
                    ids.Add(owner);
        }

        return ids;
    }
}