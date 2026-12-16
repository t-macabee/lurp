using System.Text;

namespace Lurp.Storage;

public readonly record struct IncomingEdgeContinuation(string TargetSymbolId, string Kind, string SourceSymbolId);

public readonly record struct OutgoingEdgeContinuation(string SourceSymbolId, string TargetSymbolId, string Kind);

public sealed record EdgePageGroup(string OwnerId, IReadOnlyList<EdgeRecord> Edges);

public sealed record IncomingEdgePage(IReadOnlyList<EdgePageGroup> Groups, IncomingEdgeContinuation? Next);

public sealed record OutgoingEdgePage(IReadOnlyList<EdgePageGroup> Groups, OutgoingEdgeContinuation? Next);

internal sealed class SqliteBinaryComparer : IComparer<string>
{
    internal static readonly SqliteBinaryComparer Instance = new();

    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
            return 0;
        if (left is null)
            return -1;
        if (right is null)
            return 1;
        return Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));
    }
}
