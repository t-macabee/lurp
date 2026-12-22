// Purpose: serialize a ContextCapsule to its persisted JSON shape.
// Owns: the capsule JSON contract only.
// Must not contain: data model definitions or assembly/budget logic.

using System.Text.Json;

namespace Lurp.Workspace;

/// <summary>
///     The format in which a surface delivers the capsule. The CLI writes an
///     indented file, because file-read tools cut long lines. MCP sends compact
///     text, because the model pays for every whitespace character.
/// </summary>
internal enum CapsuleDeliveryFormat
{
    Indented,
    Compact
}

// Canonical serializer for the emitted capsule representation; each surface
// writes exactly this, in its delivery format.
internal static class ContextCapsuleJson
{
    internal static readonly AsyncLocal<Action?> MeasureObserver = new();

    internal static string Serialize(ContextCapsule capsule, CapsuleDeliveryFormat format) =>
        JsonSerializer.Serialize(capsule, Options(format));

    internal static JsonElement SerializeToElement(ContextCapsule capsule, CapsuleDeliveryFormat format) =>
        JsonSerializer.SerializeToElement(capsule, Options(format));

    internal static int Measure(ContextCapsule capsule)
    {
        MeasureObserver.Value?.Invoke();
        return PageByteCap.Utf8Bytes(Serialize(capsule, CapsuleDeliveryFormat.Compact));
    }

    private static JsonSerializerOptions Options(CapsuleDeliveryFormat format) =>
        format == CapsuleDeliveryFormat.Compact
            ? LurpJsonOptions.CompactIgnoreNull
            : LurpJsonOptions.IndentedIgnoreNull;
}