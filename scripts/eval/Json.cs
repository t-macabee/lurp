using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lurp.Eval;

internal static class EvalJson
{
    internal static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    internal static readonly JsonSerializerOptions Indented = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true
    };

    internal static readonly JsonDocumentOptions Document = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    internal static JsonSerializerOptions SnakeCase() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    internal static long Utf8Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    internal static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
