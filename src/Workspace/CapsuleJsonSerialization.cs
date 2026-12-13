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
// writes exactly this, in its delivery format. Note which field describes it:
// estimated_tokens is a content estimate and is smaller than this
// serialization, because per-item identity/provenance framing is uncounted
// navigation metadata. estimated_artifact_tokens is the estimate of this
// serialization itself, in the delivery format of the surface.
internal static class ContextCapsuleJson
{
    internal static string Serialize(ContextCapsule capsule, CapsuleDeliveryFormat format) =>
        JsonSerializer.Serialize(capsule, Options(format));

    internal static JsonElement SerializeToElement(ContextCapsule capsule, CapsuleDeliveryFormat format) =>
        JsonSerializer.SerializeToElement(capsule, Options(format));

    private static JsonSerializerOptions Options(CapsuleDeliveryFormat format) =>
        format == CapsuleDeliveryFormat.Compact
            ? LurpJsonOptions.CompactIgnoreNull
            : LurpJsonOptions.IndentedIgnoreNull;
}