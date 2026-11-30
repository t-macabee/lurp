using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

internal sealed class MemberEdgeExtractionContext(ProjectExtractionInputs inputs) : ExtractionContextBase(inputs)
{
    internal (string? path, int? startLine, int? startColumn, int? endLine, int? endColumn)?
        GetMemberSourceLocation(ISymbol member) => NullWhenUnlocated(LocationResolver.Resolve(member));

    /// <summary>The location of this one part, not of its other part.</summary>
    internal (string? path, int? startLine, int? startColumn, int? endLine, int? endColumn)?
        GetPartSourceLocation(ISymbol part) => NullWhenUnlocated(LocationResolver.ResolvePart(part));

    private static (string? path, int? sl, int? sc, int? el, int? ec)? NullWhenUnlocated(
        (string? path, int? sl, int? sc, int? el, int? ec) location) =>
        location.path == null && location.sl == null ? null : location;
}

internal interface IMemberEdgeExtractor
{
    List<EdgeRecord> Extract();
}