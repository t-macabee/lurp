namespace Lurp.Storage;

public static class GraphNodeIds
{
    public const string RoutePrefix = "route://";
    public const string AssemblyPrefix = "assembly://";
    public const string AssemblyScanConventionPrefix = "convention:assembly_scan:";

    public static bool IsAssembly(string nodeId) => nodeId.StartsWith(AssemblyPrefix, StringComparison.Ordinal);

    public static string? SourceNodeKind(string nodeId) =>
        nodeId.StartsWith(RoutePrefix, StringComparison.Ordinal) ? "Route"
        : IsAssembly(nodeId) ? "Assembly"
        : null;
}