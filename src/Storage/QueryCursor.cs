using System.Text.Json.Serialization;

namespace Lurp.Storage;

internal sealed record QueryCursor(
    [property: JsonPropertyName("s")] string SnapshotId,
    [property: JsonPropertyName("f")] string Fingerprint,
    [property: JsonPropertyName("p")] int Position,
    [property: JsonPropertyName("r")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RowPosition,
    [property: JsonPropertyName("k")] string KeyHash,
    [property: JsonPropertyName("a")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ResumePartIndex,
    [property: JsonPropertyName("b")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ResumeLine)
{
    private const string MismatchMessage =
        "Cursor does not match the current query filters or order; request a fresh page instead of resuming with a different query.";

    internal string Encode()
    {
        return CursorUtils.EncodeBase64(this with { Fingerprint = CursorUtils.FingerprintHash(Fingerprint) });
    }

    internal static QueryCursor? TryDecode(string encoded)
    {
        var cursor = CursorUtils.TryDecodeBase64<QueryCursor>(encoded);
        return cursor is { KeyHash: not null, Position: >= 0, RowPosition: null or >= 0 } ? cursor : null;
    }

    internal void Validate(string snapshotId, string fingerprint)
    {
        CursorUtils.RequireBinding(SnapshotId, Fingerprint, snapshotId, fingerprint, MismatchMessage);
    }

    internal static QueryCursorMismatchException Mismatch() => new(MismatchMessage);
}

internal sealed class QueryCursorMismatchException(string message) : ArgumentException(message);
