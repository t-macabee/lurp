namespace Lurp.Storage;

internal sealed record BoundaryNodeInfo(string NodeId, string DocCommentId, IReadOnlyList<string> AssemblyIdentities)
{
    internal const string AssemblyToken = "external";
    internal const string Kind = "ExternalType";
    internal const string NodeIdSuffix = "|" + AssemblyToken;

    internal static bool IsNodeId(string symbolId) =>
        symbolId.StartsWith("T:", StringComparison.Ordinal) && symbolId.EndsWith(NodeIdSuffix, StringComparison.Ordinal);

    internal static string FullyQualifiedNameOf(string nodeId) => "global::" + SymbolId.DocCommentIdOf(nodeId)[2..];
}
