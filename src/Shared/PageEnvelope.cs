using Lurp.Storage;

namespace Lurp.Shared;

internal sealed record PageEnvelope(
    int returned,
    int? total,
    int? remaining,
    string? next_cursor,
    string? page_end)
{
    internal static PageEnvelope Offset(int returned, int total, int offset, string? cursor, string? pageEnd) =>
        new(returned, total, Math.Max(0, total - (offset + returned)), cursor, pageEnd);

    internal static PageEnvelope Keyset(int returned, int? total, string? cursor, string? pageEnd, int consumedBefore = 0) =>
        new(returned, total, total is null ? null : Math.Max(0, total.Value - (consumedBefore + returned)), cursor, pageEnd);
}
