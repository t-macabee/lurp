using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurp.Tests;

internal static class CursorText
{
    internal static string DecodeText(string cursor) =>
        Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));

    internal static JsonObject Decode(string cursor) =>
        JsonNode.Parse(DecodeText(cursor))!.AsObject();

    internal static string Encode(JsonNode node) =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(node));
}
