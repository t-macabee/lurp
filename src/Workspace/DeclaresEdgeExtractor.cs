using Microsoft.CodeAnalysis;
using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

internal sealed class DeclaresEdgeExtractor(MemberEdgeExtractionContext context) : IMemberEdgeExtractor
{
    List<EdgeRecord> IMemberEdgeExtractor.Extract()
    {
        var edges = new List<EdgeRecord>();

        foreach (var typeSymbol in context.GetAllNamedTypes())
        {
            var typeId = context.MakeSymbolId(typeSymbol);

            if (typeId == null)
                continue;

            foreach (var member in typeSymbol.GetMembers())
            {
                if (member is INamedTypeSymbol)
                    continue;

                if (!ExtractionUtils.HasStructuralFacts(member))
                    continue;

                var memberId = context.MakeSymbolId(member);
                if (memberId == null)
                    continue;

                foreach (var part in ExtractionUtils.PartsOf(member))
                    EmitMemberPart(typeId, part, memberId, edges);
            }
        }

        return edges;
    }

    private void EmitMemberPart(string typeId, ISymbol memberPart, string memberId, List<EdgeRecord> edges)
    {
        // One edge per part: the other part does not put this one in scope or locate it.
        if (!context.IsPartInScope(memberPart))
            return;

        var loc = context.GetPartSourceLocation(memberPart);

        // An edge without a resolvable document path (a declaration in a
        // tree with no path) is useless for incremental scoping and forces
        // ReverseEdgeClosure's expensive fallback.
        if (loc == null)
            return;

        edges.Add(context.MakeEdge(typeId, memberId, nameof(EdgeKind.Declares), ExtractorConstants.DeclaresExtractor, loc));
    }
}