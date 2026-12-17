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

    internal sealed record AccessSiteEvidence(
        bool ConstraintsSupplied,
        IReadOnlyList<IReadOnlyList<string>> Constraints,
        bool TypeArgumentsSupplied,
        IReadOnlyList<IReadOnlyList<string>> TypeArguments);

    internal sealed record AccessEvidence(
        string SourceId,
        string TargetId,
        bool HasCalls,
        bool HasReads,
        bool HasWrites,
        bool HasMethodGroupRef,
        bool HasMarker,
        IReadOnlyList<AccessSiteEvidence> CallSites,
        IReadOnlyList<AccessSiteEvidence> ReadSites,
        IReadOnlyList<AccessSiteEvidence> WriteSites);

    internal readonly record struct DispatchDecision(
        bool Accepted,
        string? WitnessTypeId,
        string? DeclaringTypeId,
        bool ReceiverFiltered);

    private readonly TraversalGraph _graph;
    private readonly CancellationToken _token;
    private readonly ProjectFacts? _projects;
    private readonly string? _anchorAssemblyIdentity;
    private readonly Dictionary<(string SourceId, string TargetId), AccessEvidence> _evidence = [];
    private readonly Dictionary<(string SourceId, string TargetId, string Kind), List<EdgeRecord>> _siteRows = [];
    private readonly HashSet<(string SourceId, string TargetId, string Kind)> _loadedSiteTriples = [];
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

    internal void PrepareAccessEvidence(IEnumerable<EdgeRecord> edges)
    {
        var pending = new List<EdgeRecord>();
        var pendingKeys = new HashSet<(string SourceId, string TargetId, string Kind)>();
        foreach (var edge in edges)
        {
            _token.ThrowIfCancellationRequested();
            if (edge.Kind is not (nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes)))
                continue;
            if (edge.TypeArgumentsJson == null && edge.ReceiverTypeConstraintsJson == null)
                continue;
            var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
            if (_loadedSiteTriples.Contains(key) || !pendingKeys.Add(key))
                continue;
            pending.Add(new EdgeRecord
            {
                SourceSymbolId = edge.SourceSymbolId,
                TargetSymbolId = edge.TargetSymbolId,
                Kind = edge.Kind
            });
        }

        if (pending.Count == 0)
            return;

        var rows = _graph.EdgeStore.GetEdgesAtSites(_graph.SnapshotId, pending, _graph.IncludeGenerated);
        foreach (var key in pendingKeys)
        {
            _loadedSiteTriples.Add(key);
            _siteRows[key] = rows.TryGetValue(key, out var list) ? list : [];
        }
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
        var callSites = new List<AccessSiteEvidence>();
        var readSites = new List<AccessSiteEvidence>();
        var writeSites = new List<AccessSiteEvidence>();

        var outgoing = _graph.ReadOutgoing(sourceId, AccessEvidenceKinds, _token)
            .Where(edge => edge.TargetSymbolId == targetId)
            .ToList();
        PrepareAccessEvidence(outgoing);
        foreach (var edge in outgoing)
        {
            switch (edge.Kind)
            {
                case nameof(EdgeKind.Calls):
                    hasCalls = true;
                    AddSites(edge, callSites);
                    break;
                case nameof(EdgeKind.Reads):
                    hasReads = true;
                    AddSites(edge, readSites);
                    break;
                case nameof(EdgeKind.Writes):
                    hasWrites = true;
                    AddSites(edge, writeSites);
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
            hasMethodGroupRef, hasMarker, callSites, readSites, writeSites);
        _evidence[key] = evidence;
        return evidence;
    }

    private void AddSites(EdgeRecord edge, List<AccessSiteEvidence> sites)
    {
        var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
        if (_siteRows.TryGetValue(key, out var rows) && rows.Count > 0)
        {
            foreach (var row in rows)
                sites.Add(ToSiteEvidence(row.ReceiverTypeConstraintsJson, row.TypeArgumentsJson));
            return;
        }

        sites.Add(ToSiteEvidence(edge.ReceiverTypeConstraintsJson, edge.TypeArgumentsJson));
    }

    private static AccessSiteEvidence ToSiteEvidence(string? constraintsJson, string? typeArgumentsJson)
    {
        var constraintsSupplied = !string.IsNullOrWhiteSpace(constraintsJson);
        var constraints = constraintsSupplied ? ReceiverTypeConstraints.Deserialize(constraintsJson) : [];
        var typeArgumentsSupplied = !string.IsNullOrWhiteSpace(typeArgumentsJson);
        var typeArguments = typeArgumentsSupplied ? EdgeMerge.DeserializeTypeArguments(typeArgumentsJson) : [];
        return new AccessSiteEvidence(constraintsSupplied, constraints, typeArgumentsSupplied, typeArguments);
    }

    internal static bool HasUsableAccess(AccessEvidence evidence, string edgeKind)
    {
        var sites = SitesFor(evidence, edgeKind);
        if (edgeKind == nameof(EdgeKind.Calls))
            return evidence.HasCalls && sites.Any(static site => site.ConstraintsSupplied && site.Constraints.Count > 0);
        if (edgeKind == nameof(EdgeKind.Reads))
            return evidence.HasReads && sites.Any(static site => !site.ConstraintsSupplied || site.Constraints.Count > 0);
        if (edgeKind == nameof(EdgeKind.Writes))
            return evidence.HasWrites && sites.Any(static site => !site.ConstraintsSupplied || site.Constraints.Count > 0);
        return false;
    }

    private static IReadOnlyList<AccessSiteEvidence> SitesFor(AccessEvidence evidence, string edgeKind) => edgeKind switch
    {
        nameof(EdgeKind.Calls) => evidence.CallSites,
        nameof(EdgeKind.Reads) => evidence.ReadSites,
        nameof(EdgeKind.Writes) => evidence.WriteSites,
        _ => []
    };

    internal DispatchDecision EvaluateAccessKind(
        AccessEvidence evidence, string edgeKind, MemberAccess role, string implementationId,
        bool allowSubtypeWitness, string? mappingSourceId, string? mappingTypeArgumentsJson)
    {
        if (edgeKind == nameof(EdgeKind.MethodGroupRef))
            return new DispatchDecision(evidence.HasMethodGroupRef, null, null, false);
        if (edgeKind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes) &&
            !evidence.HasMarker)
            return default;
        if (edgeKind == nameof(EdgeKind.Calls))
        {
            if (!evidence.HasCalls)
                return default;
        }
        else if (edgeKind == nameof(EdgeKind.Reads))
        {
            if (!evidence.HasReads || (role & MemberAccess.Read) == 0 ||
                !RoleMatches(evidence.TargetId, MemberAccess.Read, implementationId))
                return default;
        }
        else if (edgeKind == nameof(EdgeKind.Writes))
        {
            if (!evidence.HasWrites || (role & MemberAccess.Write) == 0 ||
                !RoleMatches(evidence.TargetId, MemberAccess.Write, implementationId))
                return default;
        }
        else
        {
            return default;
        }

        var sites = SitesFor(evidence, edgeKind);
        if (sites.Count == 0)
            return default;
        var anyKnownCallConstraints = edgeKind != nameof(EdgeKind.Calls) ||
            sites.Any(static site => site.ConstraintsSupplied && site.Constraints.Count > 0);
        var guardApplies = mappingSourceId != null &&
            SameOriginalInterfaceMember(mappingSourceId, evidence.TargetId);
        var mappingTuples = guardApplies
            ? EdgeMerge.DeserializeTypeArguments(mappingTypeArgumentsJson)
            : [];

        foreach (var site in sites)
        {
            _token.ThrowIfCancellationRequested();
            bool receiverFiltered;
            bool receiverAccepted;
            string? witnessTypeId;
            string? declaringTypeId;
            if (site.ConstraintsSupplied && site.Constraints.Count == 0)
                continue;
            if (site.ConstraintsSupplied)
            {
                receiverFiltered = true;
                var receiver = EvaluateReceiverCompatibility(
                    _graph.GetDeclaringTypeIds(implementationId, _token), site.Constraints, allowSubtypeWitness);
                receiverAccepted = receiver.Accepted;
                witnessTypeId = receiver.WitnessTypeId;
                declaringTypeId = receiver.DeclaringTypeId;
            }
            else if (edgeKind == nameof(EdgeKind.Calls) && !anyKnownCallConstraints)
            {
                continue;
            }
            else
            {
                receiverFiltered = false;
                receiverAccepted = true;
                witnessTypeId = null;
                declaringTypeId = null;
            }

            if (!receiverAccepted)
                continue;
            if (guardApplies && !TupleGuardAllows(site.TypeArguments, mappingTuples))
                continue;
            return new DispatchDecision(true, witnessTypeId, declaringTypeId, receiverFiltered);
        }

        return default;
    }

    private bool SameOriginalInterfaceMember(string mappingSourceId, string accessTargetId)
    {
        if (string.Equals(mappingSourceId, accessTargetId, StringComparison.Ordinal))
            return true;
        if (SymbolId.DocCommentIdOf(accessTargetId) is [('P' or 'E'), ':', ..] &&
            _graph.GetAccessors(accessTargetId, _token).Any(accessor => accessor.SymbolId == mappingSourceId))
            return true;
        var mappingAccessor = _graph.GetAccessorInfo(mappingSourceId, _token);
        if (mappingAccessor is { } accessor && accessor.AssociatedId == accessTargetId)
            return true;
        return false;
    }

    private static bool TupleGuardAllows(
        IReadOnlyList<IReadOnlyList<string>> accessTuples,
        List<List<string>> mappingTuples)
    {
        if (accessTuples.Count == 0 || mappingTuples.Count == 0)
            return true;

        foreach (var accessTuple in accessTuples)
        foreach (var mappingTuple in mappingTuples)
        {
            var status = CompareTuplePair(accessTuple, mappingTuple);
            if (status != 1)
                return true;
        }

        return false;
    }

    private static int CompareTuplePair(IReadOnlyList<string> left, List<string> right)
    {
        if (left.Count != right.Count)
            return left.All(IsComparableTypeArgument) && right.All(IsComparableTypeArgument) ? 1 : 2;

        for (var index = 0; index < left.Count; index++)
        {
            if (!IsComparableTypeArgument(left[index]) || !IsComparableTypeArgument(right[index]))
                return 2;
            if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
                return 1;
        }

        return 0;
    }

    private static readonly HashSet<string> BuiltInTypeKeywords = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong",
        "float", "double", "decimal", "char", "string", "object", "void", "nint", "nuint"
    };

    private static bool IsComparableTypeArgument(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        text = text.Trim();
        if (text.Contains('?', StringComparison.Ordinal) || text.Contains('(', StringComparison.Ordinal) ||
            text.Contains(')', StringComparison.Ordinal))
            return false;

        while (text.EndsWith("[]", StringComparison.Ordinal))
        {
            text = text[..^2];
            if (text.Length == 0)
                return false;
        }
        if (text.EndsWith('*'))
        {
            text = text[..^1];
            if (text.Length == 0)
                return false;
        }

        if (BuiltInTypeKeywords.Contains(text))
            return true;
        var genericStart = text.IndexOf('<', StringComparison.Ordinal);
        if (genericStart >= 0)
        {
            if (!text.EndsWith('>') || !IsQualifiedTypeName(text[..genericStart]))
                return false;
            var arguments = SplitGenericArguments(text[(genericStart + 1)..^1]);
            return arguments.Count > 0 && arguments.All(IsComparableTypeArgument);
        }

        return IsQualifiedTypeName(text);
    }

    private static bool IsQualifiedTypeName(string text)
    {
        if (text.Length == 0 || BuiltInTypeKeywords.Contains(text))
            return text.Length > 0;
        if (!text.Contains('.', StringComparison.Ordinal) && !text.Contains("::", StringComparison.Ordinal) &&
            !text.Contains('+', StringComparison.Ordinal))
            return false;
        foreach (var character in text)
            if (!(char.IsLetterOrDigit(character) || character is '_' or '.' or ':' or '+' or '@'))
                return false;
        return true;
    }

    private static List<string> SplitGenericArguments(string text)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '<')
                depth++;
            else if (character == '>')
            {
                if (depth == 0)
                    return [];
                depth--;
            }
            else if (character == ',' && depth == 0)
            {
                result.Add(text[start..index].Trim());
                start = index + 1;
            }
        }

        if (depth != 0)
            return [];
        result.Add(text[start..].Trim());
        return result.All(static item => item.Length > 0) ? result : [];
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
