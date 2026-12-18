namespace Lurp.Storage;

internal sealed record QueryCursor(
    string SnapshotId,
    string Fingerprint,
    string[] LastKey,
    int? ResumePartIndex,
    int? ResumeLine)
{
    internal string Encode()
    {
        return CursorUtils.EncodeBase64(this);
    }

    internal static QueryCursor? TryDecode(string encoded)
    {
        return CursorUtils.TryDecodeBase64<QueryCursor>(encoded);
    }

    internal void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint,
            "Cursor does not match the current query filters or order; request a fresh page instead of resuming with a different query.");
    }
}
