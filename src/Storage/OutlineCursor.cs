namespace Lurp.Storage;

/// <summary>
///     Opaque keyset-pagination cursor for the declaration outline. Snapshots are immutable, so a
///     cursor into one stays valid indefinitely. The sequence comes from a SQL ORDER BY on
///     (full_start, symbol_id, full_end) whose sort key can be pushed back into the next query, so a
///     keyset cursor is appropriate (see six-gaps-in-lurp.md Gap 3 decision). Offset would
///     also be sound over an immutable snapshot, but keyset avoids phantom/duplicate hazards
///     if the store ever reorders under duplicate full_start values and matches the
///     SearchCursor idiom.
/// </summary>
public sealed record OutlineCursor(string SnapshotId, string Fingerprint, int LastFullStart, string LastSymbolId, int LastFullEnd)
{
    public int? Consumed { get; init; }

    public static string ComputeFingerprint(string document, bool includeGenerated)
    {
        return CursorUtils.JoinFingerprint("span", document, includeGenerated);
    }

    public string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    public static OutlineCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<OutlineCursor>(encoded);
    }

    public void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor does not match the current document/includeGenerated; request a fresh page instead of resuming with a different query.");
    }
}

public sealed class DeclarationOutlinePage(List<DeclarationOutlineEntry> items, string? nextCursor, int totalCount, int consumedBefore = 0)
{
    public List<DeclarationOutlineEntry> Items { get; } = items;
    public string? NextCursor { get; } = nextCursor;
    public int TotalCount { get; } = totalCount;
    public int ConsumedBefore { get; } = consumedBefore;

    public string? CursorAfter(int kept, string snapshotId, string document, bool includeGenerated)
    {
        if (kept >= Items.Count)
            return NextCursor;

        var fingerprint = OutlineCursor.ComputeFingerprint(document, includeGenerated);
        var cursor = kept == 0
            ? new OutlineCursor(snapshotId, fingerprint, -1, string.Empty, -1)
            : new OutlineCursor(snapshotId, fingerprint, Items[kept - 1].FullStart, Items[kept - 1].SymbolId, Items[kept - 1].FullEnd);
        return (cursor with { Consumed = ConsumedBefore + kept }).Encode();
    }
}

public sealed record DeclarationOutlineEntry(
    string SymbolId,
    string Kind,
    string? FullyQualifiedName,
    int StartLine,
    int EndLine,
    int? SignatureStartLine,
    int? NameStartLine,
    bool IsPartial,
    bool IsGenerated,
    int FullStart,
    int FullEnd);
