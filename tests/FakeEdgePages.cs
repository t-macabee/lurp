using System.Text;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

internal static class FakeEdgePages
{
    private const int PageSize = 256;

    internal static List<EdgeRecord> ReadAllIncoming(IEdgeStore store, string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds = null)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new List<EdgeRecord>();
        IncomingEdgeContinuation? after = null;
        do
        {
            var page = store.ReadIncomingPage(snapshotId, owners, kinds, after);
            foreach (var group in page.Groups)
                result.AddRange(group.Edges);
            after = page.Next;
        } while (after != null);
        return result;
    }

    internal static List<EdgeRecord> ReadAllOutgoing(IEdgeStore store, string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds = null)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new List<EdgeRecord>();
        OutgoingEdgeContinuation? after = null;
        do
        {
            var page = store.ReadOutgoingPage(snapshotId, owners, kinds, after);
            foreach (var group in page.Groups)
                result.AddRange(group.Edges);
            after = page.Next;
        } while (after != null);
        return result;
    }

    internal static List<EdgeRecord> ReadIncoming(IEdgeStore store, string snapshotId, string ownerId, IReadOnlyCollection<string>? kinds = null) =>
        ReadAllIncoming(store, snapshotId, [ownerId], kinds);

    internal static List<EdgeRecord> ReadOutgoing(IEdgeStore store, string snapshotId, string ownerId, IReadOnlyCollection<string>? kinds = null) =>
        ReadAllOutgoing(store, snapshotId, [ownerId], kinds);

    internal static long CountIncoming(IReadOnlyList<EdgeRecord> edges, string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds)
    {
        var owners = ownerIds.ToHashSet(StringComparer.Ordinal);
        return edges.LongCount(edge => edge.SnapshotId == snapshotId && owners.Contains(edge.TargetSymbolId) &&
                                       (kinds == null || kinds.Contains(edge.Kind)));
    }

    internal static long CountOutgoing(IReadOnlyList<EdgeRecord> edges, string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds)
    {
        var owners = ownerIds.ToHashSet(StringComparer.Ordinal);
        return edges.LongCount(edge => edge.SnapshotId == snapshotId && owners.Contains(edge.SourceSymbolId) &&
                                       (kinds == null || kinds.Contains(edge.Kind)));
    }

    private static int CompareSqliteBinary(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));

    internal static IncomingEdgePage ReadIncomingPage(IReadOnlyList<EdgeRecord> edges, string snapshotId,
        IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, IncomingEdgeContinuation? after,
        CancellationToken cancellationToken)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (owners.Count == 0 || kinds is { Count: 0 })
            return new IncomingEdgePage([], null);
        var kindSet = kinds?.ToHashSet(StringComparer.Ordinal);
        var rows = edges
            .Where(edge => edge.SnapshotId == snapshotId && owners.Contains(edge.TargetSymbolId) &&
                           (kindSet == null || kindSet.Contains(edge.Kind)))
            .OrderBy(static edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(static edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(static edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .Where(edge => after is not { } continuation ||
                           CompareSqliteBinary(edge.TargetSymbolId, continuation.TargetSymbolId) > 0 ||
                           (edge.TargetSymbolId == continuation.TargetSymbolId &&
                            (CompareSqliteBinary(edge.Kind, continuation.Kind) > 0 ||
                             (edge.Kind == continuation.Kind &&
                              CompareSqliteBinary(edge.SourceSymbolId, continuation.SourceSymbolId) > 0))))
            .ToList();
        return new IncomingEdgePage(Group(rows, static edge => edge.TargetSymbolId),
            rows.Count > PageSize ? new IncomingEdgeContinuation(rows[PageSize - 1].TargetSymbolId, rows[PageSize - 1].Kind, rows[PageSize - 1].SourceSymbolId) : null);
    }

    internal static OutgoingEdgePage ReadOutgoingPage(IReadOnlyList<EdgeRecord> edges, string snapshotId,
        IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, OutgoingEdgeContinuation? after,
        CancellationToken cancellationToken)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (owners.Count == 0 || kinds is { Count: 0 })
            return new OutgoingEdgePage([], null);
        var kindSet = kinds?.ToHashSet(StringComparer.Ordinal);
        var rows = edges
            .Where(edge => edge.SnapshotId == snapshotId && owners.Contains(edge.SourceSymbolId) &&
                           (kindSet == null || kindSet.Contains(edge.Kind)))
            .OrderBy(static edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(static edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(static edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .Where(edge => after is not { } continuation ||
                           CompareSqliteBinary(edge.SourceSymbolId, continuation.SourceSymbolId) > 0 ||
                           (edge.SourceSymbolId == continuation.SourceSymbolId &&
                            (CompareSqliteBinary(edge.TargetSymbolId, continuation.TargetSymbolId) > 0 ||
                             (edge.TargetSymbolId == continuation.TargetSymbolId &&
                              CompareSqliteBinary(edge.Kind, continuation.Kind) > 0))))
            .ToList();
        return new OutgoingEdgePage(Group(rows, static edge => edge.SourceSymbolId),
            rows.Count > PageSize ? new OutgoingEdgeContinuation(rows[PageSize - 1].SourceSymbolId, rows[PageSize - 1].TargetSymbolId, rows[PageSize - 1].Kind) : null);
    }

    internal static ScopedEvidence ReadScopedEvidence(IReadOnlyList<EdgeRecord> edges, string snapshotId,
        string anchorSymbolId, IEnumerable<string> rootSymbolIds, bool includeGenerated, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshotEdges = edges.Where(edge => edge.SnapshotId == snapshotId).ToList();
        var roots = rootSymbolIds.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        roots.Add(anchorSymbolId);
        var anchorNeighbors = snapshotEdges.Where(RegistrationFacts.IsNeighbor)
            .Where(edge => edge.TargetSymbolId == anchorSymbolId || edge.SourceSymbolId == anchorSymbolId)
            .SelectMany(edge => new[] { edge.SourceSymbolId, edge.TargetSymbolId })
            .Where(id => id != anchorSymbolId)
            .ToHashSet(StringComparer.Ordinal);
        var scopeIds = roots.Concat(anchorNeighbors).Distinct(StringComparer.Ordinal).ToList();
        var scopeSet = scopeIds.ToHashSet(StringComparer.Ordinal);
        var scope = scopeIds.Order(StringComparer.Ordinal)
            .Select(id => new ScopedEvidenceSymbol(id, roots.Contains(id), anchorNeighbors.Contains(id)))
            .ToList();

        var visibleEdges = snapshotEdges.Where(RegistrationFacts.IsNeighbor).Where(edge => includeGenerated || !edge.IsCrossGenerated).ToList();
        var dispatchSources = visibleEdges
            .Where(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))
            .Select(edge => edge.SourceSymbolId)
            .ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<(string Source, string Target, string Kind), ScopedEvidenceEdge>();
        foreach (var edge in snapshotEdges.Where(edge => scopeSet.Contains(edge.SourceSymbolId)))
        {
            var visibility = RegistrationFacts.Visibility(edge);
            if (visibility < (includeGenerated ? 1 : 2))
                continue;
            var source = edge.SourceSymbolId;
            result[(source, source, edge.Kind)] = new ScopedEvidenceEdge(source, source, edge.Kind,
                Provenance.RuntimeUnknown, null, visibility == 1, roots.Contains(source), roots.Contains(source), false);
        }
        foreach (var edge in visibleEdges)
        {
            var incident = IsIncidentEvidence(edge);
            var outgoing = edge.Kind == nameof(EdgeKind.MayDispatchTo) && edge.Provenance != Provenance.CompilerProved;
            var call = edge.Kind == nameof(EdgeKind.Calls) && dispatchSources.Contains(edge.TargetSymbolId);
            var relevant = outgoing
                ? scopeSet.Contains(edge.SourceSymbolId)
                : call
                    ? scopeSet.Contains(edge.SourceSymbolId)
                    : incident && (scopeSet.Contains(edge.SourceSymbolId) || scopeSet.Contains(edge.TargetSymbolId));
            if (!relevant)
                continue;
            var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
            if (result.ContainsKey(key))
                continue;
            result[key] = new ScopedEvidenceEdge(
                edge.SourceSymbolId,
                edge.TargetSymbolId,
                edge.Kind,
                edge.Provenance ?? string.Empty,
                edge.ReceiverTypeConstraintsJson,
                edge.IsCrossGenerated,
                roots.Contains(edge.SourceSymbolId),
                roots.Contains(edge.TargetSymbolId),
                call);
        }
        var resultEdges = result.Values
            .OrderBy(edge => edge.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(edge => edge.TargetSymbolId, StringComparer.Ordinal)
            .ThenBy(edge => edge.Kind, StringComparer.Ordinal)
            .ToList();
        return new ScopedEvidence(scope, resultEdges);
    }

    private static bool IsIncidentEvidence(EdgeRecord edge)
    {
        if (edge.Kind is nameof(EdgeKind.ReflectionNameCandidate) or nameof(EdgeKind.ReflectionTargetUnknown))
            return true;
        if (edge.Provenance == Provenance.Convention &&
            edge.Kind is nameof(EdgeKind.RoutesTo) or nameof(EdgeKind.Handles) or nameof(EdgeKind.Registers))
            return true;
        return edge.Kind == nameof(EdgeKind.Registers) && edge.Provenance == Provenance.RuntimeUnknown;
    }

    private static List<EdgePageGroup> Group(List<EdgeRecord> rows, Func<EdgeRecord, string> ownerOf)
    {
        var groups = new List<EdgePageGroup>();
        for (var index = 0; index < Math.Min(rows.Count, PageSize);)
        {
            var owner = ownerOf(rows[index]);
            var start = index;
            while (index < Math.Min(rows.Count, PageSize) && ownerOf(rows[index]) == owner)
                index++;
            groups.Add(new EdgePageGroup(owner, rows.Skip(start).Take(index - start).ToList()));
        }
        return groups;
    }
}
