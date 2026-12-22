using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lurp.Storage;

internal static class CursorUtils
{
    public static string EncodeBase64<T>(T value)
    {
        return Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
    }

    public static T? TryDecodeBase64<T>(string encoded) where T : class
    {
        try
        {
            var json = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(encoded));
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or DecoderFallbackException)
        {
            return null;
        }
    }

    public static string JoinFingerprint(params object?[] parts)
    {
        return string.Join("\u0001", parts.Select(static part => Convert.ToString(part, CultureInfo.InvariantCulture)));
    }

    public static string FingerprintHash(string fingerprint)
    {
        return Hash(fingerprint, 16);
    }

    public static string KeyHash(params string[] key)
    {
        return Hash(string.Join("\u0001", key), 8);
    }

    private static string Hash(string text, int byteCount)
    {
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, byteCount));
    }

    public static void RequireBinding(string issuedSnapshotId, string issuedFingerprint, string snapshotId, string fingerprint, string mismatchMessage)
    {
        if (!string.Equals(issuedSnapshotId, snapshotId, StringComparison.Ordinal))
            throw new ArgumentException($"Cursor was issued for snapshot '{issuedSnapshotId}', not '{snapshotId}'. Omit cursor to start again on this snapshot.");
        if (!string.Equals(issuedFingerprint, FingerprintHash(fingerprint), StringComparison.Ordinal))
            throw new ArgumentException(mismatchMessage);
    }
}