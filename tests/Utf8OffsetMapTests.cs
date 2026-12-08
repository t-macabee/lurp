using Lurp.Workspace;
using Microsoft.CodeAnalysis.Text;

namespace Lurp.Tests;

public sealed class Utf8OffsetMapTests
{
    // Chars: a(0) é(1) \r(2) \n(3) €(4) x(5) \n(6) 😀(7-8, a surrogate pair) b(9); length 10.
    // UTF-8 bytes: a 1, é 2, \r 1, \n 1, € 3, x 1, \n 1, 😀 4, b 1; total 15.
    private const string MixedText = "aé\r\n€x\n\U0001F600b";

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 3)] // after the 2-byte é
    [InlineData(3, 4)] // between \r and \n of a CRLF
    [InlineData(4, 5)] // start of the second line
    [InlineData(5, 8)] // after the 3-byte €
    [InlineData(6, 9)]
    [InlineData(7, 10)] // start of the third line
    [InlineData(9, 14)] // after the 4-byte 😀
    [InlineData(10, 15)] // end of file
    [InlineData(100, 15)]
    public void ToByteOffset_MultibyteText_CountsUtf8Bytes(int charOffset, int expectedByteOffset)
    {
        var map = Utf8OffsetMap.Create(SourceText.From(MixedText));

        Assert.Equal(expectedByteOffset, map.ToByteOffset(charOffset));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(6, 6)] // end of file
    [InlineData(50, 6)]
    public void ToByteOffset_AsciiText_EqualsCharOffset(int charOffset, int expectedByteOffset)
    {
        var map = Utf8OffsetMap.Create(SourceText.From("ab\r\ncd"));

        Assert.Equal(expectedByteOffset, map.ToByteOffset(charOffset));
    }

    [Fact]
    public void ToByteOffset_AsciiLineAfterMultibyteLine_AddsTheEarlierLineBytes()
    {
        // é(0) \n(1) a(2) b(3); bytes: é 2, \n 1, a 1, b 1.
        var map = Utf8OffsetMap.Create(SourceText.From("é\nab"));

        Assert.Equal(0, map.ToByteOffset(0));
        Assert.Equal(2, map.ToByteOffset(1));
        Assert.Equal(3, map.ToByteOffset(2));
        Assert.Equal(4, map.ToByteOffset(3));
        Assert.Equal(5, map.ToByteOffset(4));
    }

    [Fact]
    public void ToByteOffset_EmptyText_IsZero()
    {
        var map = Utf8OffsetMap.Create(SourceText.From(""));

        Assert.Equal(0, map.ToByteOffset(0));
        Assert.Equal(0, map.ToByteOffset(5));
    }

    [Fact]
    public void RequireUtf8_OtherEncoding_ThrowsAndNamesTheDocument()
    {
        DeclarationSpanComputer.RequireUtf8("utf-8", "src/A.cs");

        var ex = Assert.Throws<InvalidOperationException>(() => DeclarationSpanComputer.RequireUtf8("utf-16-le", "src/B.cs"));
        Assert.Contains("'src/B.cs'", ex.Message);
        Assert.Contains("'utf-16-le'", ex.Message);
    }
}
