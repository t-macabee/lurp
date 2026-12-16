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
        var eligibility = new DispatchEligibility(context.TraversalGraph, context.CancellationToken,
            context.ProjectFacts, context.SymbolId.AssemblyIdentity);
        var dispatchSites = new List<(EdgeRecord Access, string DispatchSource, bool IsMemberAccess)>();
        var directEdges = new List<(EdgeRecord Edge, bool IsMemberAccess, List<string> DispatchSources)>();
        var effective = context.EffectiveSymbolIds;
        var mainKinds = new[]
        {
            nameof(EdgeKind.Calls), nameof(EdgeKind.Constructs), nameof(EdgeKind.MethodGroupRef),
            nameof(EdgeKind.Reads), nameof(EdgeKind.Writes), nameof(EdgeKind.StaticallyCalls)
        };
        var outgoingBySymbol = context.TraversalGraph.ReadOutgoing(effective, mainKinds, context.CancellationToken);
        var candidates = new List<(EdgeRecord Edge, bool IsMemberAccess)>();
        foreach (var symbolId in effective)
        {
            context.ThrowIfCancellationRequested();
            foreach (var edge in outgoingBySymbol.GetValueOrDefault(symbolId, []))
            {
                if (edge.TargetSymbolId == edge.SourceSymbolId || family.Contains(edge.TargetSymbolId))
                    continue;

                var memberAccess = edge.Kind is nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes) &&
                    SymbolId.DocCommentIdOf(edge.TargetSymbolId) is [('P' or 'E'), ':', ..];
                if (memberAccess)
                    candidates.Add((edge, true));
                else if (edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Constructs) or nameof(EdgeKind.MethodGroupRef))
                    candidates.Add((edge, false));
            }
        }

        var memberTargets = candidates
            .Where(static candidate => candidate.IsMemberAccess)
            .Select(static candidate => candidate.Edge.TargetSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var accessorsByTarget = memberTargets.ToDictionary(
            static target => target,
            target => context.GetAccessors(target),
            StringComparer.Ordinal);
        var relatedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (candidate.IsMemberAccess)
            {
                relatedIds.Add(candidate.Edge.TargetSymbolId);
                foreach (var accessor in accessorsByTarget[candidate.Edge.TargetSymbolId])
                    relatedIds.Add(accessor.SymbolId);
            }
            else if (candidate.Edge.Kind == nameof(EdgeKind.Calls))
            {
                relatedIds.Add(candidate.Edge.TargetSymbolId);
            }
        }
        if (relatedIds.Count > 0)
        {
            var supportKinds = new[]
            {
                nameof(EdgeKind.MayDispatchTo), nameof(EdgeKind.Calls), nameof(EdgeKind.Constructs),
                nameof(EdgeKind.Reads), nameof(EdgeKind.Writes), nameof(EdgeKind.MethodGroupRef),
                nameof(EdgeKind.Throws), nameof(EdgeKind.StaticallyCalls)
            };
            context.TraversalGraph.ReadOutgoing(relatedIds, supportKinds, context.CancellationToken);
        }

        foreach (var (edge, memberAccess) in candidates)
        {
            context.ThrowIfCancellationRequested();
            if (memberAccess)
            {
                var accessors = accessorsByTarget[edge.TargetSymbolId]
                    .Where(accessor => !context.TraversalGraph.IsGeneratedOnly(accessor.SymbolId, context.CancellationToken) &&
                                       AccessorEdges.Inherits(accessor.AccessorKind, edge.Kind))
                    .Select(accessor => accessor.SymbolId)
                    .Order(StringComparer.Ordinal)
                    .ToList();
                var hasMarker = eligibility.GetAccessEvidence(edge.SourceSymbolId, edge.TargetSymbolId).HasMarker;
                var dispatchSources = hasMarker
                    ? accessors.Where(id => context.TraversalGraph.GetMayDispatchEdges(id, context.CancellationToken).Count != 0).ToList()
                    : [];
                if (hasMarker && accessors.Count == 0 &&
                    context.TraversalGraph.GetMayDispatchEdges(edge.TargetSymbolId, context.CancellationToken).Count != 0)
                    dispatchSources.Add(edge.TargetSymbolId);
                if (dispatchSources.Count == 0 && !(hasMarker && accessors.Count > 0) &&
                    !accessors.Any(id => context.TraversalGraph.ReadOutgoing(id, mainKinds, context.CancellationToken).Any(IsAccessorBodyEdge)))
                    continue;

                directEdges.Add((edge, true, dispatchSources));
            }
            else
            {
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

        var candidateTargets = dispatchSites
            .SelectMany(site => context.TraversalGraph.GetMayDispatchEdges(site.DispatchSource, context.CancellationToken))
            .Select(static edge => edge.TargetSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (candidateTargets.Count > 0)
        {
            var declaringEdges = context.TraversalGraph.ReadIncoming(candidateTargets, [nameof(EdgeKind.Declares)], context.CancellationToken);
            var declaringTypes = declaringEdges.Values
                .SelectMany(static edges => edges)
                .Where(edge => edge.Kind == nameof(EdgeKind.Declares))
                .Select(static edge => edge.SourceSymbolId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (declaringTypes.Count > 0)
                context.TraversalGraph.PrepareIncomingInherits(declaringTypes, context.CancellationToken);
        }

        var dispatchJobs = new List<(EdgeRecord Access, string DispatchSource, bool IsMemberAccess,
            IReadOnlyList<IReadOnlyList<string>> ReceiverAlternatives, EdgeRecord Candidate, string MappedId)>();
        foreach (var (access, source, isMemberAccess) in dispatchSites)
        {
            context.ThrowIfCancellationRequested();
            var evidence = eligibility.GetAccessEvidence(access.SourceSymbolId, access.TargetSymbolId);
            IReadOnlyList<IReadOnlyList<string>> receiverAlternatives;
            if (isMemberAccess)
            {
                var edgeKind = access.Kind == nameof(EdgeKind.Reads)
                    ? nameof(EdgeKind.Reads)
                    : nameof(EdgeKind.Writes);
                var alternatives = DispatchEligibility.UsableAlternatives(evidence, edgeKind);
                if (alternatives == null)
                    continue;
                receiverAlternatives = alternatives;
            }
            else
            {
                var alternatives = DispatchEligibility.UsableAlternatives(evidence, nameof(EdgeKind.Calls));
                if (alternatives == null)
                    continue;
                receiverAlternatives = alternatives;
            }
            foreach (var candidate in context.TraversalGraph.GetMayDispatchEdges(source, context.CancellationToken))
                dispatchJobs.Add((access, source, isMemberAccess, receiverAlternatives, candidate,
                    MappedCandidateId(candidate, isMemberAccess)));
        }

        dispatchJobs.Sort(static (left, right) =>
        {
            var comparison = ContextTierContext.CompareSites(left.Access, right.Access);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.DispatchSource, right.DispatchSource);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.MappedId, right.MappedId);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Candidate.Kind, right.Candidate.Kind);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Candidate.Provenance, right.Candidate.Provenance);
            if (comparison != 0) return comparison;
            comparison = ContextTierContext.CompareSites(left.Candidate, right.Candidate);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Candidate.TargetSymbolId, right.Candidate.TargetSymbolId);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Candidate.SourceSymbolId, right.Candidate.SourceSymbolId);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Access.TargetSymbolId, right.Access.TargetSymbolId);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Access.Kind, right.Access.Kind);
            if (comparison != 0) return comparison;
            comparison = StringComparer.Ordinal.Compare(left.Access.Provenance, right.Access.Provenance);
            if (comparison != 0) return comparison;
            return StringComparer.Ordinal.Compare(left.Access.SourceSymbolId, right.Access.SourceSymbolId);
        });

        foreach (var job in dispatchJobs)
            AddMayDispatchTarget(job.Access, job.Candidate, job.ReceiverAlternatives, job.MappedId);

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

        string MappedCandidateId(EdgeRecord candidate, bool isMemberAccess)
        {
            if (!isMemberAccess)
                return candidate.TargetSymbolId;
            var associated = SymbolMetadata.GetString(context.GetSymbolMetadata(candidate.TargetSymbolId), SymbolMetadataKeys.AssociatedSymbol);
            return associated is null
                ? candidate.TargetSymbolId
                : SymbolId.Compose(associated, SymbolId.Parse(candidate.TargetSymbolId).AssemblyIdentity);
        }

        void AddMayDispatchTarget(EdgeRecord callEdge, EdgeRecord edge,
            IReadOnlyList<IReadOnlyList<string>> receiverAlternatives, string targetId)
        {
            context.ThrowIfCancellationRequested();
            var target = SymbolId.Parse(edge.TargetSymbolId);
            if (context.ProjectFacts is { } projects &&
                !projects.IsTestProject(MetadataReferenceIdentity.SimpleName(context.SymbolId.AssemblyIdentity)) &&
                projects.IsTestProject(MetadataReferenceIdentity.SimpleName(target.AssemblyIdentity)))
                return;
            string? witnessTypeId = null;
            string? declaringTypeId = null;
            if (receiverAlternatives.Count > 0)
            {
                var compatibility = eligibility.EvaluateReceiverCompatibility(
                    context.TraversalGraph.GetDeclaringTypeIds(edge.TargetSymbolId, context.CancellationToken), receiverAlternatives,
                    edge.Provenance == Provenance.Possible);
                if (!compatibility.Accepted)
                    return;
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
            AddItem(targetId, edge.Kind, provenance,
                $"The anchor reaches the interface or virtual member via {callEdge.Kind} ({callEdge.Provenance}). " +
                $"A MayDispatchTo edge ({edge.Provenance}) identifies this candidate implementation." + receiverEvidence,
                CapsuleRelationship.IndirectDispatchCandidate, false);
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
