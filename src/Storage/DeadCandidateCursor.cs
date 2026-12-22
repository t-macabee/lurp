namespace Lurp.Storage;

/// <summary>
/// Opaque keyset-pagination cursor for dead candidates. Mirrors DiagnosticsCursor / OutlineCursor idiom.
/// Snapshot immutability makes cursor indefinitely valid. Fingerprint binds to exact filter set.
/// </summary>
public sealed record DeadCandidateCursor(string SnapshotId, string Fingerprint, string LastSymbolId)
{
    public static string ComputeFingerprint(string? project, string? document, string? kind, bool includePublic, bool includeGenerated, bool includeTests, string? status = null)
    {
        return string.IsNullOrEmpty(status)
            ? CursorUtils.JoinFingerprint(project, document, kind, includePublic, includeGenerated, includeTests)
            : CursorUtils.JoinFingerprint(project, document, kind, includePublic, includeGenerated, includeTests, status);
    }

    public string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    public static DeadCandidateCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<DeadCandidateCursor>(encoded);
    }

    public void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor does not match the current project/document/kind/status/include_* filters; request a fresh page instead of resuming with a different query.");
    }
}

public sealed class DeadCandidatePage
{
    private readonly string _snapshotId;
    private readonly string _fingerprint;

    public DeadCandidatePage(List<DeadCandidateEntry> candidates, string? nextCursor, int candidateCount, int deadCount, int uncertainCount, int unresolvedCount,
        string snapshotId, string fingerprint, int consumedBefore = 0)
        : this(candidates, nextCursor, nextCursor is null ? null : PageEnds.Limit, null, candidateCount, deadCount, uncertainCount, unresolvedCount,
            snapshotId, fingerprint, consumedBefore)
    {
    }

    private DeadCandidatePage(List<DeadCandidateEntry> candidates, string? nextCursor, string? pageEnd, int? locationCap,
        int candidateCount, int deadCount, int uncertainCount, int unresolvedCount, string snapshotId, string fingerprint, int consumedBefore = 0)
    {
        Candidates = candidates;
        NextCursor = nextCursor;
        PageEnd = pageEnd;
        LocationCap = locationCap;
        CandidateCount = candidateCount;
        DeadCount = deadCount;
        UncertainCount = uncertainCount;
        UnresolvedCount = unresolvedCount;
        _snapshotId = snapshotId;
        _fingerprint = fingerprint;
        ConsumedBefore = consumedBefore;
    }

    public List<DeadCandidateEntry> Candidates { get; }
    public string? NextCursor { get; }

    /// <summary><c>limit</c> or <c>size</c> when another page follows; null on the last page.</summary>
    public string? PageEnd { get; }

    /// <summary>
    ///     The most <c>locations[]</c> entries that each candidate of the page delivers, or
    ///     null for all of them. Set only on a one-candidate page that does not fit otherwise.
    /// </summary>
    public int? LocationCap { get; }

    public int CandidateCount { get; }
    public int DeadCount { get; }
    public int UncertainCount { get; }
    public int UnresolvedCount { get; }
    public int ConsumedBefore { get; }

    /// <summary>
    ///     The first <paramref name="count" /> candidates, with the cursor after the last of
    ///     them. The totals stay those of the whole filtered universe.
    /// </summary>
    public DeadCandidatePage Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (count >= Candidates.Count)
            return this;

        var kept = Candidates.Take(count).ToList();
        var cursor = new DeadCandidateCursor(_snapshotId, _fingerprint, kept[^1].SymbolId).Encode();
        return new DeadCandidatePage(kept, cursor, PageEnds.Size, LocationCap, CandidateCount, DeadCount, UncertainCount, UnresolvedCount,
            _snapshotId, _fingerprint, ConsumedBefore);
    }

    /// <summary>The same page with at most <paramref name="cap" /> locations for each candidate.</summary>
    public DeadCandidatePage WithLocationCap(int cap) =>
        new(Candidates, NextCursor, PageEnd, cap, CandidateCount, DeadCount, UncertainCount, UnresolvedCount, _snapshotId, _fingerprint, ConsumedBefore);
}
