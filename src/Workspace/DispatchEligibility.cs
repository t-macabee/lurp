namespace Lurp.Workspace;

internal sealed class DispatchEligibility
{
    internal static readonly string[] AccessEvidenceKinds =
    [
        nameof(EdgeKind.Calls),
        nameof(EdgeKind.Reads),
        nameof(EdgeKind.Writes),
        nameof(EdgeKind.MethodGroupRef),
        nameof(EdgeKind.StaticallyCalls)
    ];

    internal sealed record AccessEvidence(
        string SourceId,
        string TargetId,
        bool HasCalls,
        bool HasReads,
        bool HasWrites,
        bool HasMethodGroupRef,
        bool HasMarker,
        IReadOnlyList<IReadOnlyList<string>> CallAlternatives,
        IReadOnlyList<IReadOnlyList<string>> ReadAlternatives,
        IReadOnlyList<IReadOnlyList<string>> WriteAlternatives,
        bool CallSupplied,
        bool ReadSupplied,
        bool WriteSupplied);

    private readonly TraversalGraph _graph;
    private readonly CancellationToken _token;
    private readonly ProjectFacts? _projects;
    private readonly string? _anchorAssemblyIdentity;
    private readonly Dictionary<(string SourceId, string TargetId), AccessEvidence> _evidence = [];
    private readonly Dictionary<(string CandidateTypeId, string ReceiverTypeId), bool> _assignabilityCache = [];
    private readonly Dictionary<string, (bool Accepted, string? WitnessTypeId, string? DeclaringTypeId)> _receiverCompatibilityCache =
        new(StringComparer.Ordinal);

    internal DispatchEligibility(TraversalGraph graph, CancellationToken token,
        ProjectFacts? projects = null, string? anchorAssemblyIdentity = null)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _token = token;
        _projects = projects;
        _anchorAssemblyIdentity = anchorAssemblyIdentity;
    }

    internal AccessEvidence GetAccessEvidence(string sourceId, string targetId)
    {
        var key = (sourceId, targetId);
        if (_evidence.TryGetValue(key, out var cached))
            return cached;

        var hasCalls = false;
        var hasReads = false;
        var hasWrites = false;
        var hasMethodGroupRef = false;
        var hasMarker = false;
        var callSupplied = false;
        var readSupplied = false;
        var writeSupplied = false;
        var callAlternatives = new List<IReadOnlyList<string>>();
        var readAlternatives = new List<IReadOnlyList<string>>();
        var writeAlternatives = new List<IReadOnlyList<string>>();

        foreach (var edge in _graph.ReadOutgoing(sourceId, AccessEvidenceKinds, _token))
        {
            if (edge.TargetSymbolId != targetId)
                continue;

            switch (edge.Kind)
            {
                case nameof(EdgeKind.Calls):
                    hasCalls = true;
                    callSupplied |= !string.IsNullOrWhiteSpace(edge.ReceiverTypeConstraintsJson);
                    callAlternatives.AddRange(ReceiverTypeConstraints.Deserialize(edge.ReceiverTypeConstraintsJson));
                    break;
                case nameof(EdgeKind.Reads):
                    hasReads = true;
                    readSupplied |= !string.IsNullOrWhiteSpace(edge.ReceiverTypeConstraintsJson);
                    readAlternatives.AddRange(ReceiverTypeConstraints.Deserialize(edge.ReceiverTypeConstraintsJson));
                    break;
                case nameof(EdgeKind.Writes):
                    hasWrites = true;
                    writeSupplied |= !string.IsNullOrWhiteSpace(edge.ReceiverTypeConstraintsJson);
                    writeAlternatives.AddRange(ReceiverTypeConstraints.Deserialize(edge.ReceiverTypeConstraintsJson));
                    break;
                case nameof(EdgeKind.MethodGroupRef):
                    hasMethodGroupRef = true;
                    break;
                case nameof(EdgeKind.StaticallyCalls):
                    hasMarker = true;
                    break;
            }
        }

        var evidence = new AccessEvidence(sourceId, targetId, hasCalls, hasReads, hasWrites,
            hasMethodGroupRef, hasMarker, callAlternatives, readAlternatives, writeAlternatives,
            callSupplied, readSupplied, writeSupplied);
        _evidence[key] = evidence;
        return evidence;
    }

    internal static IReadOnlyList<IReadOnlyList<string>>? UsableAlternatives(AccessEvidence evidence, string edgeKind)
    {
        if (!evidence.HasMarker)
            return null;
        if (edgeKind == nameof(EdgeKind.Calls))
        {
            if (!evidence.HasCalls || evidence.CallAlternatives.Count == 0)
                return null;
            return evidence.CallAlternatives;
        }
        if (edgeKind == nameof(EdgeKind.Reads))
        {
            if (!evidence.HasReads)
                return null;
            if (evidence.ReadSupplied && evidence.ReadAlternatives.Count == 0)
                return null;
            return evidence.ReadAlternatives;
        }
        if (edgeKind == nameof(EdgeKind.Writes))
        {
            if (!evidence.HasWrites)
                return null;
            if (evidence.WriteSupplied && evidence.WriteAlternatives.Count == 0)
                return null;
            return evidence.WriteAlternatives;
        }
        return null;
    }

    internal bool IsCallEligible(AccessEvidence evidence, string implementationId, bool allowSubtypeWitness)
    {
        var alternatives = UsableAlternatives(evidence, nameof(EdgeKind.Calls));
        if (alternatives == null)
            return false;

        return EvaluateReceiverCompatibility(
            _graph.GetDeclaringTypeIds(implementationId, _token), alternatives, allowSubtypeWitness).Accepted;
    }

    internal bool IsAccessEligible(AccessEvidence evidence, MemberAccess role, string implementationId, bool allowSubtypeWitness)
    {
        var edgeKind = role switch
        {
            MemberAccess.Read => nameof(EdgeKind.Reads),
            MemberAccess.Write => nameof(EdgeKind.Writes),
            _ => string.Empty
        };
        var alternatives = UsableAlternatives(evidence, edgeKind);
        if (alternatives == null)
            return false;
        if (!RoleMatches(evidence.TargetId, role, implementationId))
            return false;
        if (alternatives.Count == 0)
            return true;

        return EvaluateReceiverCompatibility(
            _graph.GetDeclaringTypeIds(implementationId, _token), alternatives, allowSubtypeWitness).Accepted;
    }

    internal (bool Accepted, string? WitnessTypeId, string? DeclaringTypeId) EvaluateReceiverCompatibility(
        IReadOnlyList<string> declaringTypeIds, IReadOnlyList<IReadOnlyList<string>> receiverAlternatives, bool allowSubtypeWitness)
    {
        var cacheKey = BuildReceiverCompatibilityKey(declaringTypeIds, receiverAlternatives, allowSubtypeWitness);
        if (_receiverCompatibilityCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var result = EvaluateReceiverCompatibilityUncached(declaringTypeIds, receiverAlternatives, allowSubtypeWitness);
        _receiverCompatibilityCache[cacheKey] = result;
        return result;
    }

    private (bool Accepted, string? WitnessTypeId, string? DeclaringTypeId) EvaluateReceiverCompatibilityUncached(
        IReadOnlyList<string> declaringTypeIds, IReadOnlyList<IReadOnlyList<string>> receiverAlternatives, bool allowSubtypeWitness)
    {
        var orderedDeclaringTypeIds = declaringTypeIds
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        foreach (var declaringTypeId in orderedDeclaringTypeIds)
        {
            if (IsReceiverCompatible(declaringTypeId, receiverAlternatives))
                return (true, null, declaringTypeId);
        }

        if (!allowSubtypeWitness)
            return (false, null, null);

        var visited = new HashSet<string>(orderedDeclaringTypeIds, StringComparer.Ordinal);
        var currentLevel = orderedDeclaringTypeIds
            .Select(static typeId => (TypeId: typeId, DeclaringTypeId: typeId))
            .ToList();

        while (currentLevel.Count > 0)
        {
            _token.ThrowIfCancellationRequested();
            var incomingByType = _graph.ReadIncoming(
                currentLevel.Select(static item => item.TypeId).Distinct(StringComparer.Ordinal),
                [nameof(EdgeKind.Inherits)], _token);
            var nextLevel = new List<(string TypeId, string DeclaringTypeId)>();
            foreach (var (currentTypeId, declaringTypeId) in currentLevel)
            {
                _token.ThrowIfCancellationRequested();
                var incoming = incomingByType.GetValueOrDefault(currentTypeId, [])
                    .Where(edge => edge.Kind == nameof(EdgeKind.Inherits))
                    .OrderBy(edge => edge.SourceSymbolId, StringComparer.Ordinal);
                foreach (var edge in incoming)
                {
                    var subtypeId = edge.SourceSymbolId;
                    if (!visited.Add(subtypeId))
                        continue;
                    nextLevel.Add((subtypeId, declaringTypeId));
                    if (IsExcludedTestWitness(subtypeId))
                        continue;
                    if (IsReceiverCompatible(subtypeId, receiverAlternatives))
                        return (true, subtypeId, declaringTypeId);
                }
            }
            currentLevel = nextLevel;
        }

        return (false, null, null);
    }

    private bool RoleMatches(string staticTargetId, MemberAccess role, string implementationId)
    {
        var kind = role == MemberAccess.Read ? nameof(EdgeKind.Reads) : nameof(EdgeKind.Writes);
        if (SymbolId.DocCommentIdOf(staticTargetId) is not [('P' or 'E'), ':', ..])
            return true;

        var staticAccessors = _graph.GetAccessors(staticTargetId, _token);
        if (!staticAccessors.Any(accessor => AccessorEdges.Inherits(accessor.AccessorKind, kind)))
            return true;

        if (SymbolId.DocCommentIdOf(implementationId) is [('P' or 'E'), ':', ..])
        {
            var implementationAccessors = _graph.GetAccessors(implementationId, _token);
            return implementationAccessors.Count == 0 ||
                   implementationAccessors.Any(accessor => AccessorEdges.Inherits(accessor.AccessorKind, kind));
        }

        var accessorInfo = _graph.GetAccessorInfo(implementationId, _token);
        return accessorInfo == null || AccessorEdges.Inherits(accessorInfo.Value.Role, kind);
    }

    private bool IsExcludedTestWitness(string witnessTypeId)
    {
        return _projects is { } projects && _anchorAssemblyIdentity != null &&
            SymbolId.TryParse(witnessTypeId, out var witness) &&
            !projects.IsTestProject(MetadataReferenceIdentity.SimpleName(_anchorAssemblyIdentity)) &&
            projects.IsTestProject(MetadataReferenceIdentity.SimpleName(witness.AssemblyIdentity));
    }

    private bool IsReceiverCompatible(string candidateTypeId, IReadOnlyList<IReadOnlyList<string>> receiverAlternatives)
    {
        return receiverAlternatives.Any(requiredTypes =>
            requiredTypes.Count > 0 && requiredTypes.All(receiverTypeId => IsAssignableTo(candidateTypeId, receiverTypeId)));
    }

    private bool IsAssignableTo(string candidateTypeId, string receiverTypeId)
    {
        var cacheKey = (candidateTypeId, receiverTypeId);
        if (_assignabilityCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var visited = new HashSet<string>(StringComparer.Ordinal) { candidateTypeId };
        var currentLevel = new List<string> { candidateTypeId };

        while (currentLevel.Count > 0)
        {
            _token.ThrowIfCancellationRequested();
            foreach (var current in currentLevel)
                if (string.Equals(current, receiverTypeId, StringComparison.Ordinal))
                {
                    _assignabilityCache[cacheKey] = true;
                    return true;
                }

            var outgoingByType = _graph.ReadOutgoing(currentLevel,
                [nameof(EdgeKind.Implements), nameof(EdgeKind.Inherits)], _token);
            var nextLevel = new List<string>();
            foreach (var current in currentLevel)
            {
                _token.ThrowIfCancellationRequested();
                foreach (var edge in outgoingByType.GetValueOrDefault(current, []))
                {
                    if (edge.Kind is not (nameof(EdgeKind.Implements) or nameof(EdgeKind.Inherits)))
                        continue;
                    if (visited.Add(edge.TargetSymbolId))
                        nextLevel.Add(edge.TargetSymbolId);
                }
            }
            currentLevel = nextLevel;
        }

        _assignabilityCache[cacheKey] = false;
        return false;
    }

    private static string BuildReceiverCompatibilityKey(
        IReadOnlyList<string> declaringTypeIds, IReadOnlyList<IReadOnlyList<string>> receiverAlternatives, bool allowSubtypeWitness)
    {
        var candidates = string.Join("\u001f",
            declaringTypeIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal));
        var alternatives = string.Join("\u001e", receiverAlternatives
            .Select(static alternative => string.Join("\u001f",
                alternative.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal)))
            .OrderBy(static alternative => alternative, StringComparer.Ordinal));
        return $"{(allowSubtypeWitness ? "subtype" : "direct")}\u001e{candidates}\u001e{alternatives}";
    }
}
