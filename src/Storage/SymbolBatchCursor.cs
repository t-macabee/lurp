namespace Lurp.Storage;

public sealed record SymbolBatchCursor(string SnapshotId, string Fingerprint, string LastKey)
{
    public static string ComputeFingerprint(string listHash, string view, int contextLines, bool includeGenerated)
    {
        return CursorUtils.JoinFingerprint("symbol-batch-v1", listHash, view, contextLines, includeGenerated);
    }

    public string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    public static SymbolBatchCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<SymbolBatchCursor>(encoded);
    }

    public void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor was issued for a different request; request a fresh page.");
    }
}
