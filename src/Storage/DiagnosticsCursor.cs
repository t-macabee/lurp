namespace Lurp.Storage;

/// <summary>
///     Opaque keyset-pagination cursor for diagnostics. Snapshots are immutable, so
///     a cursor into one stays valid indefinitely. The fingerprint binds the cursor
///     to the exact request that produced it — project/document/severity/id/includeGenerated/snapshot
///     must match, otherwise resuming would silently reorder or reinterpret.
///     Follows the SearchCursor / OutlineCursor / AnnotationCursor keyset idiom
///     (see six-gaps-in-lurp.md: diagnostics ordered by diagnostic_id).
/// </summary>
public sealed record DiagnosticsCursor(string SnapshotId, string Fingerprint, long LastDiagnosticId)
{
    public int? Consumed { get; init; }

    public static string ComputeFingerprint(string? projectName, string? documentPath, string? severity, bool excludeHidden, bool includeGenerated, string? id)
    {
        return CursorUtils.JoinFingerprint(projectName, documentPath, severity, excludeHidden, includeGenerated, id);
    }

    public string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    public static DiagnosticsCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<DiagnosticsCursor>(encoded);
    }

    public void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor does not match the current project/document/severity/id/includeGenerated filters; request a fresh page instead of resuming with a different query.");
    }
}

public sealed class DiagnosticsPage(List<DiagnosticEntry> items, string? nextCursor, int totalCount, int consumedBefore = 0)
{
    public List<DiagnosticEntry> Items { get; } = items;
    public string? NextCursor { get; } = nextCursor;
    public int TotalCount { get; } = totalCount;
    public int ConsumedBefore { get; } = consumedBefore;
}
