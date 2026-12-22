namespace Lurp.Storage;

/// <summary>
///     Opaque keyset-pagination cursor for literal text search. Snapshots are immutable, so a
///     cursor into one stays valid indefinitely. The fingerprint binds the cursor to the exact
///     request that produced it: query, includeGenerated, and case-sensitivity must match,
///     otherwise resuming would silently reorder or reinterpret the result set.
///     Ordering is deterministic: document_path ascending, then byte offset ascending.
/// </summary>
public sealed record TextSearchCursor(string SnapshotId, string Fingerprint, string LastDocumentPath, int LastOffset)
{
    public int? Consumed { get; init; }

    public static string ComputeFingerprint(string query, bool includeGenerated, bool ignoreCase)
    {
        return CursorUtils.JoinFingerprint(query, includeGenerated, ignoreCase);
    }

    public string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    public static TextSearchCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<TextSearchCursor>(encoded);
    }

    public void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor does not match the current snapshot/query/includeGenerated/ignoreCase; request a fresh page instead of resuming with a different query.");
    }
}

public sealed class TextSearchPage(List<TextSearchResult> items, string? nextCursor, int totalCount, int consumedBefore = 0)
{
    public List<TextSearchResult> Items { get; } = items;
    public string? NextCursor { get; } = nextCursor;
    public int TotalCount { get; } = totalCount;
    public int ConsumedBefore { get; } = consumedBefore;
}
