namespace Lurp.Storage;

/// <summary>
///     Opaque keyset-pagination cursor for annotations. User annotations can change between pages. The fingerprint binds the cursor
///     to the exact request that produced it — symbol/document/kind/snapshot must
///     match, otherwise resuming would silently reorder or reinterpret.
///     Follows the SearchCursor / OutlineCursor keyset idiom (see six-gaps-in-lurp.md
///     Gap 2 &amp; implementation-order decision: annotations ordered by annotation_id).
/// </summary>
public sealed record AnnotationCursor(string SnapshotId, string Fingerprint, long LastAnnotationId)
{
    public int? Consumed { get; init; }

    public static string ComputeFingerprint(string? symbolId, string? documentPath, string? kind)
    {
        return CursorUtils.JoinFingerprint("workspace-annotations-v57", symbolId, documentPath, kind);
    }

    public string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    public static AnnotationCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<AnnotationCursor>(encoded);
    }

    public void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor does not match the current snapshot/symbol/document/kind; request a fresh page instead of resuming with a different query.");
    }
}

public sealed class AnnotationPage(List<AnnotationRecord> items, string? nextCursor, int totalCount, int consumedBefore = 0)
{
    public List<AnnotationRecord> Items { get; } = items;
    public string? NextCursor { get; } = nextCursor;
    public int TotalCount { get; } = totalCount;
    public int ConsumedBefore { get; } = consumedBefore;
}
