namespace Lurp.Storage;

internal static class AccessorEdges
{
    internal static bool Inherits(string accessorKind, string edgeKind)
    {
        var reflection = edgeKind is nameof(EdgeKind.ReflectionMemberRef) or nameof(EdgeKind.ReflectionNameCandidate);
        return accessorKind switch
        {
            "get" or "raise" => edgeKind == nameof(EdgeKind.Reads) || reflection,
            "set" or "init" or "add" or "remove" => edgeKind == nameof(EdgeKind.Writes) || reflection,
            _ => false
        };
    }
}
