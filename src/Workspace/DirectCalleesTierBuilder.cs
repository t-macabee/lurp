using EdgeKind = Lurp.Storage.EdgeKind;

namespace Lurp.Workspace;

internal sealed class DirectCalleesTierBuilder(ContextTierContext context) : IContextTierBuilder
{
    string IContextTierBuilder.Name => "direct_callees";

    string IContextTierBuilder.InclusionReason => "Direct compiler-resolved calls, constructions, or accesses that can execute accessor code.";

    TierBindingScope IContextTierBuilder.BindingScope => TierBindingScope.AnchorDocuments;

    List<CapsuleItem> IContextTierBuilder.Build()
    {
        var results = new List<CapsuleItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var family = AnchorMemberFamily();
        var dispatchSites = new List<(EdgeRecord Access, string DispatchSource, bool IsMemberAccess)>();
        var directEdges = new List<(EdgeRecord Edge, bool IsMemberAccess, List<string> DispatchSources)>();

        foreach (var symbolId in context.EffectiveSymbolIds)
        {
            context.ThrowIfCancellationRequested();
            var outgoing = context.GetOutgoingEdges(symbolId);
            var dispatchTargets = outgoing.Where(edge => edge.Kind == nameof(EdgeKind.StaticallyCalls))
                .Select(edge => edge.TargetSymbolId).ToHashSet(StringComparer.Ordinal);
            foreach (var edge in outgoing)
            {
                if (edge.TargetSymbolId == edge.SourceSymbolId || family.Contains(edge.TargetSymbolId))
                    continue;

                var memberAccess = edge.Kind is nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes) &&
                    SymbolId.DocCommentIdOf(edge.TargetSymbolId) is [('P' or 'E'), ':', ..];
                if (memberAccess)
                {
                    var accessors = context.GetAccessors(edge.TargetSymbolId)
                        .Where(accessor => AccessorEdges.Inherits(accessor.AccessorKind, edge.Kind))
                        .Select(accessor => accessor.SymbolId)
                        .Order(StringComparer.Ordinal)
                        .ToList();
                    var dispatchSources = dispatchTargets.Contains(edge.TargetSymbolId)
                        ? accessors.Where(id => context.GetMayDispatchEdges(id).Count != 0).ToList()
                        : [];
                    if (dispatchTargets.Contains(edge.TargetSymbolId) && accessors.Count == 0 &&
                        context.GetMayDispatchEdges(edge.TargetSymbolId).Count != 0)
                        dispatchSources.Add(edge.TargetSymbolId);
                    if (dispatchSources.Count == 0 && !(dispatchTargets.Contains(edge.TargetSymbolId) && accessors.Count > 0) &&
                        !accessors.Any(id => context.GetOutgoingEdges(id).Any(IsAccessorBodyEdge)))
                        continue;

                    directEdges.Add((edge, true, dispatchSources));
                }
                else if (edge.Kind is not (nameof(EdgeKind.Calls) or nameof(EdgeKind.Constructs) or nameof(EdgeKind.MethodGroupRef)))
                    continue;
                else
                    directEdges.Add((edge, false, []));
            }
        }

        directEdges.Sort(static (left, right) => ContextTierContext.CompareEdgesBySite(left.Edge, right.Edge));
        foreach (var (edge, isMemberAccess, dispatchSources) in directEdges)
        {
            context.ThrowIfCancellationRequested();
            if (isMemberAccess)
            {
                foreach (var source in dispatchSources)
                    dispatchSites.Add((edge, source, true));
            }
            else if (edge.Kind == nameof(EdgeKind.Calls))
                dispatchSites.Add((edge, edge.TargetSymbolId, false));

            AddItem(edge.TargetSymbolId, edge.Kind, edge.Provenance,
                isMemberAccess ? "Direct access to a member with executable accessor code."
                    : "Direct call or construction target of the anchor.",
                CapsuleRelationship.DirectCallee, true);
        }

        // Give direct callees priority when a dispatch projection reaches the same target.
        foreach (var (access, source, isMemberAccess) in dispatchSites)
            AddMayDispatchTargets(access, source, isMemberAccess);

        return results;

        void AddItem(string symbolId, string edgeKind, string provenance, string inclusionReason,
            string? relationship = null, bool? direct = null)
        {
            if (family.Contains(symbolId) || !seen.Add(symbolId))
                return;

            var item = context.BuildCapsuleItem(symbolId, edgeKind, provenance, inclusionReason,
                relationship, direct);
            if (item != null) results.Add(item);
        }

        string DisplayType(string typeId) => context.GetSymbolInfo(typeId)?.FullyQualifiedName ?? typeId;

        void AddMayDispatchTargets(EdgeRecord callEdge, string dispatchSource, bool isMemberAccess)
        {
            context.ThrowIfCancellationRequested();
            var receiverAlternatives = ReceiverTypeConstraints.Deserialize(callEdge.ReceiverTypeConstraintsJson)
                .Select(static alternative => alternative.AsReadOnly())
                .ToList();
            if (receiverAlternatives.Count == 0 && !isMemberAccess)
                return;

            string DispatchTargetId(EdgeRecord candidate)
            {
                if (!isMemberAccess)
                    return candidate.TargetSymbolId;
                var associated = SymbolMetadata.GetString(context.GetSymbolMetadata(candidate.TargetSymbolId), SymbolMetadataKeys.AssociatedSymbol);
                return associated is null
                    ? candidate.TargetSymbolId
                    : SymbolId.Compose(associated, SymbolId.Parse(candidate.TargetSymbolId).AssemblyIdentity);
            }

            var candidates = context.GetMayDispatchEdges(dispatchSource).ToList();
            candidates.Sort((left, right) =>
            {
                var comparison = StringComparer.Ordinal.Compare(DispatchTargetId(left), DispatchTargetId(right));
                if (comparison != 0) return comparison;
                comparison = StringComparer.Ordinal.Compare(left.Kind, right.Kind);
                if (comparison != 0) return comparison;
                comparison = StringComparer.Ordinal.Compare(left.Provenance, right.Provenance);
                if (comparison != 0) return comparison;
                comparison = ContextTierContext.CompareSites(left, right);
                if (comparison != 0) return comparison;
                comparison = StringComparer.Ordinal.Compare(left.TargetSymbolId, right.TargetSymbolId);
                if (comparison != 0) return comparison;
                return StringComparer.Ordinal.Compare(left.SourceSymbolId, right.SourceSymbolId);
            });

            foreach (var edge in candidates)
            {
                context.ThrowIfCancellationRequested();
                var target = SymbolId.Parse(edge.TargetSymbolId);
                if (context.ProjectFacts is { } projects &&
                    !projects.IsTestProject(MetadataReferenceIdentity.SimpleName(context.SymbolId.AssemblyIdentity)) &&
                    projects.IsTestProject(MetadataReferenceIdentity.SimpleName(target.AssemblyIdentity)))
                    continue;
                string? witnessTypeId = null;
                string? declaringTypeId = null;
                if (receiverAlternatives.Count > 0)
                {
                    var compatibility = context.EvaluateReceiverCompatibility(
                        context.GetDeclaringTypeIds(edge.TargetSymbolId), receiverAlternatives,
                        edge.Provenance == Provenance.Possible);
                    if (!compatibility.Accepted)
                        continue;
                    witnessTypeId = compatibility.WitnessTypeId;
                    declaringTypeId = compatibility.DeclaringTypeId;
                }

                var receiverEvidence = receiverAlternatives.Count > 0
                    ? witnessTypeId == null
                        ? " The containing type satisfies the call site's persisted static receiver-type constraints."
                        : $" A subtype {DisplayType(witnessTypeId)} of the declaring type {DisplayType(declaringTypeId!)} satisfies the call site's persisted static receiver-type constraints, while the declaring type itself does not. This is conservative evidence that the implementation can be reached from the call, not proof that the runtime call selects it."
                    : "";
                var provenance = receiverAlternatives.Count > 0
                    ? CapsuleProvenance.ReceiverFilteredDispatchCandidate
                    : edge.Provenance == Provenance.CompilerProved
                        ? CapsuleProvenance.GlobalImplementationRelation
                        : Provenance.Possible;
                var targetId = DispatchTargetId(edge);
                AddItem(targetId, edge.Kind, provenance,
                    $"The anchor reaches the interface or virtual member via {callEdge.Kind} ({callEdge.Provenance}). " +
                    $"A MayDispatchTo edge ({edge.Provenance}) identifies this candidate implementation." + receiverEvidence,
                    CapsuleRelationship.IndirectDispatchCandidate, false);
            }
        }
    }

    private HashSet<string> AnchorMemberFamily()
    {
        var anchor = context.SymbolId;
        var family = new HashSet<string>(StringComparer.Ordinal) { anchor.Value };
        if (anchor.DocCommentId is [('P' or 'E'), ':', ..])
            family.UnionWith(context.GetAccessors(anchor.Value).Select(accessor => accessor.SymbolId));
        else if (anchor.DocCommentId is ['M', ':', ..] &&
                 SymbolMetadata.GetString(context.GetSymbolMetadata(anchor.Value), SymbolMetadataKeys.AssociatedSymbol) is { } member)
        {
            var memberId = SymbolId.Compose(member, anchor.AssemblyIdentity);
            family.Add(memberId);
            family.UnionWith(context.GetAccessors(memberId).Select(accessor => accessor.SymbolId));
        }

        return family;
    }

    private static bool IsAccessorBodyEdge(EdgeRecord edge) =>
        edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Constructs) or nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes) or
            nameof(EdgeKind.MethodGroupRef) or nameof(EdgeKind.Throws) or nameof(EdgeKind.StaticallyCalls);
}
