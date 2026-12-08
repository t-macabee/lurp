using Microsoft.CodeAnalysis.Text;
using System.Text;

namespace Lurp.Workspace;

/// <summary>
///     Maps a char offset in one source text to its UTF-8 byte offset. The map holds the byte offset of
///     each line start, so a lookup counts bytes only inside one line. When the whole text is ASCII, the
///     byte offset equals the char offset. A lookup gives the same value as
///     <c>Encoding.UTF8.GetByteCount(text[..charOffset])</c>: a line break never splits a surrogate pair,
///     so the per-line byte counts add up to the count of the whole prefix.
/// </summary>
internal sealed class Utf8OffsetMap
{
    private readonly SourceText _text;
    private readonly int _totalBytes;

    // Both null when the whole text is ASCII.
    private readonly int[]? _lineByteStarts;
    private readonly bool[]? _lineIsAscii;

    private char[]? _lineBuffer;

    private Utf8OffsetMap(SourceText text, int totalBytes, int[]? lineByteStarts, bool[]? lineIsAscii)
    {
        _text = text;
        _totalBytes = totalBytes;
        _lineByteStarts = lineByteStarts;
        _lineIsAscii = lineIsAscii;
    }

    internal static Utf8OffsetMap Create(SourceText text)
    {
        var lines = text.Lines;
        var lineByteStarts = new int[lines.Count];
        var lineIsAscii = new bool[lines.Count];
        var buffer = Array.Empty<char>();
        var allAscii = true;
        var bytes = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var span = lines[i].SpanIncludingLineBreak;
            if (buffer.Length < span.Length)
                buffer = new char[Math.Max(span.Length, buffer.Length * 2)];
            text.CopyTo(span.Start, buffer, 0, span.Length);
            var chars = buffer.AsSpan(0, span.Length);

            lineByteStarts[i] = bytes;
            lineIsAscii[i] = Ascii.IsValid(chars);
            allAscii &= lineIsAscii[i];
            bytes += lineIsAscii[i] ? chars.Length : Encoding.UTF8.GetByteCount(chars);
        }

        return allAscii
            ? new Utf8OffsetMap(text, bytes, null, null)
            : new Utf8OffsetMap(text, bytes, lineByteStarts, lineIsAscii);
    }

    internal int ToByteOffset(int charOffset)
    {
        if (charOffset <= 0)
            return 0;
        if (charOffset >= _text.Length)
            return _totalBytes;
        if (_lineByteStarts == null)
            return charOffset;

        var line = _text.Lines.GetLineFromPosition(charOffset);
        var lineStart = _lineByteStarts[line.LineNumber];
        var charsInLine = charOffset - line.Start;
        if (_lineIsAscii![line.LineNumber])
            return lineStart + charsInLine;

        if (_lineBuffer == null || _lineBuffer.Length < charsInLine)
            _lineBuffer = new char[Math.Max(charsInLine, line.SpanIncludingLineBreak.Length)];
        _text.CopyTo(line.Start, _lineBuffer, 0, charsInLine);
        return lineStart + Encoding.UTF8.GetByteCount(_lineBuffer.AsSpan(0, charsInLine));
    }
}
