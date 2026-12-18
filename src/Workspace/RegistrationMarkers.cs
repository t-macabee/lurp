namespace Lurp.Workspace;

internal sealed record RegistrationMarkerSet(
    IReadOnlyList<string> Seeds,
    IReadOnlyList<string> ScopeIds,
    IReadOnlyList<string> OwnerIds,
    IReadOnlyList<EdgeRecord> Markers);

internal static class RegistrationMarkers
{
    internal static IReadOnlyList<string> Seeds(TraversalGraph graph, string anchorId, CancellationToken token) =>
        SeedResolver.ResolveSeeds(graph, anchorId, ImpactDirection.Upstream, null, token);

    internal static List<string> ComputeScope(TraversalGraph graph, string anchorId, CancellationToken token) =>
        ComputeScope(graph, Seeds(graph, anchorId, token), token);

    internal static List<string> ComputeScope(TraversalGraph graph, IReadOnlyList<string> seeds, CancellationToken token)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var declaring = graph.ReadIncoming(seeds, [nameof(EdgeKind.Declares)], token);

        foreach (var symbolId in seeds)
        {
            token.ThrowIfCancellationRequested();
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

    internal static List<string> ComputeOwners(TraversalGraph graph, IReadOnlyList<string> scope, CancellationToken token)
    {
        var incoming = graph.ReadIncoming(scope, [nameof(EdgeKind.Registers)], token);
        return scope.Concat(incoming.Values.SelectMany(rows => rows).Select(edge => edge.SourceSymbolId))
            .Distinct(StringComparer.Ordinal).ToList();
    }

    internal static List<EdgeRecord> ReadVisibleMarkers(TraversalGraph graph, IReadOnlyList<string> owners,
        bool includeGenerated, CancellationToken token)
    {
        var outgoing = graph.ReadRawOutgoing(owners, [nameof(EdgeKind.Registers)], token);
        var threshold = includeGenerated ? 1 : 2;
        return outgoing.Values.SelectMany(rows => rows)
            .Where(edge => RegistrationFacts.Visibility(edge) >= threshold)
            .ToList();
    }

    internal static RegistrationMarkerSet Resolve(TraversalGraph graph, string anchorId, bool includeGenerated,
        CancellationToken token)
    {
        var seeds = Seeds(graph, anchorId, token);
        var scope = ComputeScope(graph, seeds, token);
        var owners = ComputeOwners(graph, scope, token);
        var markers = ReadVisibleMarkers(graph, owners, includeGenerated, token);
        return new RegistrationMarkerSet(seeds, scope, owners, markers);
    }
}
