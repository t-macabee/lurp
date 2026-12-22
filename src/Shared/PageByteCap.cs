using System.Text;
using System.Text.Json;

namespace Lurp.Shared;

/// <summary>
///     The size cap of one delivered page of a paged read: impact pages and
///     dead-candidate pages, on the CLI (<c>--output=json</c> and
///     <c>--output=jsonl</c>) and over MCP (<c>content[0].text</c>). Each surface
///     measures the bytes that it emits, so a page holds the items that fit in that
///     surface's format. Item limits (<c>limit</c>) still apply: a
///     page ends at the first of the two bounds.
/// </summary>
internal static class PageByteCap
{
    /// <summary>
    ///     UTF-8 bytes of one delivered page. Over MCP the same JSON is also in
    ///     <c>structuredContent</c>, so the whole tool result stays near twice this value,
    ///     below the 100,000-character result cap of the MCP clients that Lurp targets.
    /// </summary>
    public const int MaxBytes = 40_000;

    public static bool Fits(int bytes) => bytes <= MaxBytes;

    /// <summary>The UTF-8 byte count of MCP tool text.</summary>
    public static int Utf8Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>
    ///     A value in <paramref name="low" />..<paramref name="high" /> for which
    ///     <paramref name="fits" /> holds, or null when none does. <paramref name="high" /> is
    ///     tested first, because a whole page usually fits. Below <paramref name="high" /> the
    ///     search is binary, so the result is the largest fitting value only when the byte count
    ///     does not shrink as the value grows. Not every caller is monotone: a keyset cursor
    ///     base64-encodes a symbol ID, so a page that adds a short ID after a long one can be
    ///     smaller than the page before it. The returned value always fits, which keeps the page
    ///     within the cap and lets the cursor advance past the items that it keeps; on a
    ///     non-monotone page a later larger fitting value may go unfound.
    /// </summary>
    public static int? LargestFitting(int low, int high, Func<int, bool> fits)
    {
        if (high < low)
            return null;
        if (fits(high))
            return high;

        int? best = null;
        var lo = low;
        var hi = high - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (fits(mid))
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    /// <summary>
    ///     The first <paramref name="length" /> characters of <paramref name="text" />, one
    ///     shorter when the cut would separate a surrogate pair.
    /// </summary>
    public static string Prefix(string text, int length)
    {
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]))
            length--;
        return text[..length];
    }

    public static int JsonStringBytes(string text) => JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length;

    public static string JsonStringPrefix(string text, int maxBytes)
    {
        var length = 0;
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += JsonStringBytes(rune.ToString());
            if (bytes > maxBytes)
                break;
            length += rune.Utf16SequenceLength;
        }
        return text[..length];
    }
}
