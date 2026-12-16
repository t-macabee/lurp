using System.Text;
using Lurp.Storage;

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
