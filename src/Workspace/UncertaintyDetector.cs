namespace Lurp.Workspace;

internal sealed class UncertaintyDetector
{
    private readonly IReadOnlyList<BindingIncompletenessRecord> _bindingIncompleteness;
    private readonly CancellationToken _cancellationToken;
    private readonly TraversalGraph _graph;
    private readonly bool _includeGenerated;
    private IReadOnlyDictionary<string, List<EdgeRecord>> _incomingEdges = new Dictionary<string, List<EdgeRecord>>();
    private IReadOnlyDictionary<string, List<EdgeRecord>> _outgoingEdges = new Dictionary<string, List<EdgeRecord>>();
    private IReadOnlyDictionary<string, List<EdgeRecord>> _callTargetDispatch = new Dictionary<string, List<EdgeRecord>>();
    private readonly string _snapshotId;
    private readonly SnapshotRow? _snapshotMetadata;
    private readonly SymbolId _symbolId;

    public UncertaintyDetector(
        TraversalGraph graph,
        IDeclarationStore? declarationStore,
        string snapshotId,
        SymbolId symbolId,
        bool includeGenerated,
        SnapshotRow? snapshotMetadata = null,
        IReadOnlyList<BindingIncompletenessRecord>? bindingIncompleteness = null,
        CancellationToken cancellationToken = default)
    {
        _ = declarationStore;
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _snapshotId = snapshotId;
        _symbolId = symbolId;
        _includeGenerated = includeGenerated;
        _snapshotMetadata = snapshotMetadata;
        _bindingIncompleteness = bindingIncompleteness ?? [];
        _cancellationToken = cancellationToken;
    }

    internal CancellationToken CancellationToken => _cancellationToken;

    internal void PopulateUncertainties(ContextCapsule capsule, IEnumerable<AnnotationRecord> mediatRPatterns)
    {
        var neighborhood = BuildNeighborhood(capsule);
        var incomingKinds = new[]
        {
            nameof(EdgeKind.ReflectionNameCandidate), nameof(EdgeKind.ReflectionTargetUnknown),
            nameof(EdgeKind.RoutesTo), nameof(EdgeKind.Handles), nameof(EdgeKind.Registers)
        };
        var outgoingKinds = new[]
        {
            nameof(EdgeKind.ReflectionNameCandidate), nameof(EdgeKind.ReflectionTargetUnknown),
            nameof(EdgeKind.MayDispatchTo), nameof(EdgeKind.Calls),
            nameof(EdgeKind.RoutesTo), nameof(EdgeKind.Handles), nameof(EdgeKind.Registers)
        };
        _incomingEdges = _graph.ReadRawIncoming(neighborhood, incomingKinds, _cancellationToken);
        _outgoingEdges = _graph.ReadRawOutgoing(neighborhood, outgoingKinds, _cancellationToken);
        var callTargets = _outgoingEdges.Values
            .SelectMany(static edges => edges)
            .Where(edge => edge.Kind == nameof(EdgeKind.Calls))
            .Select(static edge => edge.TargetSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        _callTargetDispatch = callTargets.Count == 0
            ? new Dictionary<string, List<EdgeRecord>>()
            : _graph.ReadRawOutgoing(callTargets, [nameof(EdgeKind.MayDispatchTo)], _cancellationToken);

        var relations = new HashSet<(string Kind, string Source, string Target)>();
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectReflectionUncertainties(capsule, neighborhood, relations));
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectDispatchUncertainties(capsule, neighborhood, relations));
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectMissingReceiverConstraintUncertainties(capsule, neighborhood));
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectFrameworkConventionUncertainties(capsule, neighborhood, relations));
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectRuntimeUnknownUncertainties(capsule, neighborhood, relations));
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectBindingIncompletenessUncertainties(capsule));
        SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
            () => CollectUnmodeledMediatRPatternUncertainties(capsule, mediatRPatterns));

        if (!_includeGenerated)
            SortUncertaintiesFrom(capsule, capsule.Uncertainties.Count,
                () => CollectGeneratedExclusionUncertainties(capsule, neighborhood));
    }

    internal List<UncertaintyEntry> ComputeUncertainties(ContextCapsule capsule,
        IEnumerable<AnnotationRecord> mediatRPatterns)
    {
        var view = ScopeView(capsule);
        PopulateUncertainties(view, mediatRPatterns);
        return view.Uncertainties;
    }

    internal List<VerificationSuggestion> ComputeSuggestedVerification(ContextCapsule capsule)
    {
        var view = ScopeView(capsule);
        PopulateSuggestedVerification(view);
        return view.SuggestedVerification;
    }

    private static ContextCapsule ScopeView(ContextCapsule capsule)
    {
        var view = new ContextCapsule(capsule.Anchor)
        {
            IncomingPaths = capsule.IncomingPaths,
            OutgoingPaths = capsule.OutgoingPaths
        };
        foreach (var name in ContextAssembler.TierNames)
            if (ContextAssembler.GetTierItems(capsule, name) is { } items)
                ContextAssembler.AddTierToCapsule(view, name, items);
        return view;
    }

    private void SortUncertaintiesFrom(ContextCapsule capsule, int start, Action collect)
    {
        collect();
        _cancellationToken.ThrowIfCancellationRequested();
        if (capsule.Uncertainties.Count - start < 2)
            return;

        var slice = capsule.Uncertainties.GetRange(start, capsule.Uncertainties.Count - start);
        slice.Sort(CompareUncertaintyEntries);
        capsule.Uncertainties.RemoveRange(start, slice.Count);
        capsule.Uncertainties.InsertRange(start, slice);
    }

    private static int CompareUncertaintyEntries(UncertaintyEntry left, UncertaintyEntry right)
    {
        var comparison = StringComparer.Ordinal.Compare(left.RelationshipKind, right.RelationshipKind);
        if (comparison != 0) return comparison;
        var shared = Math.Min(left.SymbolIds.Count, right.SymbolIds.Count);
        for (var index = 0; index < shared; index++)
        {
            comparison = StringComparer.Ordinal.Compare(left.SymbolIds[index], right.SymbolIds[index]);
            if (comparison != 0) return comparison;
        }
        comparison = left.SymbolIds.Count.CompareTo(right.SymbolIds.Count);
        return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left.Description, right.Description);
    }

    private static int CompareUncertaintyEdges(EdgeRecord left, EdgeRecord right)
    {
        var comparison = StringComparer.Ordinal.Compare(left.Kind, right.Kind);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.SourceSymbolId, right.SourceSymbolId);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.TargetSymbolId, right.TargetSymbolId);
        if (comparison != 0) return comparison;
        comparison = StringComparer.Ordinal.Compare(left.Provenance, right.Provenance);
        if (comparison != 0) return comparison;
        return ContextTierContext.CompareSites(left, right);
    }

    private static List<EdgeRecord> SortedEdges(IEnumerable<EdgeRecord> edges)
    {
        var list = edges.ToList();
        list.Sort(CompareUncertaintyEdges);
        return list;
    }

    private HashSet<string> BuildNeighborhood(ContextCapsule capsule)
    {
        var neighborhood = new HashSet<string> { _symbolId.Value };

        foreach (var item in ContextAssembler.EnumerateTierItems(capsule))
            neighborhood.Add(item.SymbolId);

        var anchorEdges = _graph.ReadRawIncoming(_symbolId.Value, null, _cancellationToken)
            .Concat(_graph.ReadRawOutgoing(_symbolId.Value, null, _cancellationToken))
            .ToList();

        foreach (var edge in anchorEdges)
        {
            neighborhood.Add(edge.SourceSymbolId);
            neighborhood.Add(edge.TargetSymbolId);
        }

        return neighborhood;
    }

    private static void AddRelationUncertainty(
        ContextCapsule capsule, HashSet<(string Kind, string Source, string Target)> relations,
        EdgeRecord edge, string description)
    {
        if (relations.Add((edge.Kind, edge.SourceSymbolId, edge.TargetSymbolId)))
            capsule.Uncertainties.Add(new UncertaintyEntry([edge.SourceSymbolId, edge.TargetSymbolId], edge.Kind, description));
    }

    private List<EdgeRecord> StoredIncomingEdges(string symbolId) =>
        _incomingEdges.GetValueOrDefault(symbolId, []);

    private List<EdgeRecord> StoredOutgoingEdges(string symbolId) =>
        _outgoingEdges.GetValueOrDefault(symbolId, []);

    private IEnumerable<EdgeRecord> IncomingEdges(string symbolId) =>
        StoredIncomingEdges(symbolId).Where(IncludeEdge);

    private IEnumerable<EdgeRecord> OutgoingEdges(string symbolId) =>
        StoredOutgoingEdges(symbolId).Where(IncludeEdge);

    private bool IncludeEdge(EdgeRecord edge) => _includeGenerated || !edge.IsCrossGenerated;

    private void CollectReflectionUncertainties(ContextCapsule capsule, HashSet<string> neighborhood, HashSet<(string Kind, string Source, string Target)> relations)
    {
        foreach (var symbolId in neighborhood.Order(StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var edges = SortedEdges(IncomingEdges(symbolId).Concat(OutgoingEdges(symbolId)));

            foreach (var edge in edges)
                if (edge.Kind == nameof(EdgeKind.ReflectionNameCandidate))
                    AddRelationUncertainty(capsule, relations, edge, UncertaintyDescriptions.NameCandidate(edge.TargetSymbolId));
                else if (edge.Kind == nameof(EdgeKind.ReflectionTargetUnknown))
                    AddRelationUncertainty(capsule, relations, edge, UncertaintyDescriptions.UnknownReflectionTarget);
        }
    }

    private void CollectDispatchUncertainties(ContextCapsule capsule, HashSet<string> neighborhood, HashSet<(string Kind, string Source, string Target)> relations)
    {
        foreach (var symbolId in neighborhood.Order(StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var outgoing = SortedEdges(OutgoingEdges(symbolId));
            foreach (var edge in outgoing)
            {
                if (edge.Kind != nameof(EdgeKind.MayDispatchTo))
                    continue;
                if (edge.Provenance == Provenance.CompilerProved)
                    continue;

                AddRelationUncertainty(capsule, relations, edge, UncertaintyDescriptions.DispatchCandidate(edge.TargetSymbolId, edge.Provenance));
            }
        }
    }

    private void CollectMissingReceiverConstraintUncertainties(ContextCapsule capsule, HashSet<string> neighborhood)
    {
        var seen = new HashSet<(string Source, string Target)>();
        foreach (var symbolId in neighborhood.Order(StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            foreach (var call in SortedEdges(OutgoingEdges(symbolId)))
            {
                if (call.Kind != nameof(EdgeKind.Calls) ||
                    ReceiverTypeConstraints.Deserialize(call.ReceiverTypeConstraintsJson).Count > 0 ||
                    !seen.Add((call.SourceSymbolId, call.TargetSymbolId)))
                    continue;

                _cancellationToken.ThrowIfCancellationRequested();
                var hasDispatchRelation = _callTargetDispatch.GetValueOrDefault(call.TargetSymbolId, [])
                    .Where(IncludeEdge)
                    .Any(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo));
                if (!hasDispatchRelation)
                    continue;

                capsule.Uncertainties.Add(new UncertaintyEntry(
                    [call.SourceSymbolId, call.TargetSymbolId],
                    "receiver_constraints_unavailable",
                    "No call-site dispatch candidates were emitted because this Calls relation has no persisted " +
                    "static receiver-type constraints. This is expected for legacy snapshots, dynamic/base/static " +
                    "dispatch, or generic constraints the persisted type graph cannot prove; query the called " +
                    "member's global implementations separately if needed."));
            }
        }
    }

    private void CollectFrameworkConventionUncertainties(ContextCapsule capsule, HashSet<string> neighborhood, HashSet<(string Kind, string Source, string Target)> relations)
    {
        var frameworkKinds = new HashSet<string>
        {
            nameof(EdgeKind.RoutesTo),
            nameof(EdgeKind.Handles),
            nameof(EdgeKind.Registers)
        };

        foreach (var symbolId in neighborhood.Order(StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var edges = SortedEdges(IncomingEdges(symbolId).Concat(OutgoingEdges(symbolId)));

            foreach (var edge in edges)
            {
                if (!frameworkKinds.Contains(edge.Kind))
                    continue;
                if (edge.Provenance != Provenance.Convention)
                    continue;

                AddRelationUncertainty(capsule, relations, edge, UncertaintyDescriptions.FrameworkConvention(edge.Kind));
            }
        }
    }

    private void CollectRuntimeUnknownUncertainties(ContextCapsule capsule, HashSet<string> neighborhood, HashSet<(string Kind, string Source, string Target)> relations)
    {
        foreach (var symbolId in neighborhood.Order(StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var edges = SortedEdges(IncomingEdges(symbolId).Concat(OutgoingEdges(symbolId)));

            foreach (var edge in edges)
            {
                if (edge.Kind != nameof(EdgeKind.Registers))
                    continue;
                if (edge.Provenance != Provenance.RuntimeUnknown)
                    continue;

                AddRelationUncertainty(capsule, relations, edge, DeclaredBoundaries.UncertaintyDescription(edge.Kind));
            }
        }
    }

    private void CollectBindingIncompletenessUncertainties(ContextCapsule capsule)
    {
        if (_bindingIncompleteness.Count == 0)
            return;

        _cancellationToken.ThrowIfCancellationRequested();
        var documentScope = BuildIncompletenessDocumentScope(capsule);
        if (documentScope.Count == 0)
            return;

        var byDocument = _bindingIncompleteness
            .Where(record => !string.IsNullOrEmpty(record.DocumentPath) && documentScope.Contains(record.DocumentPath))
            .ToList();

        var relevantProjects = new HashSet<string>(
            byDocument.Select(static record => record.ProjectName), StringComparer.Ordinal);
        if (_snapshotMetadata != null)
        {
            foreach (var project in _snapshotMetadata.Projects)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(project.Name) || project.DocumentPaths == null)
                    continue;
                if (project.DocumentPaths.Any(document =>
                        !string.IsNullOrEmpty(document) && documentScope.Contains(PathNormalizer.ToForwardSlash(document))))
                    relevantProjects.Add(project.Name);
            }
        }

        if (relevantProjects.Count == 0)
            return;

        var projectLevel = _bindingIncompleteness
            .Where(record => string.IsNullOrEmpty(record.DocumentPath) && relevantProjects.Contains(record.ProjectName))
            .ToList();

        foreach (var group in byDocument.Concat(projectLevel)
                     .GroupBy(static record => record.Reason, StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var count = group.Sum(static record => record.Count);
            var projects = group.Select(static record => record.ProjectName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToList();
            var scope = string.Join(", ", projects);
            capsule.Uncertainties.Add(new UncertaintyEntry(
                [_symbolId.Value],
                "binding_incompleteness",
                BindingIncompletenessReason.Describe(group.Key, count, scope)));
        }
    }

    private HashSet<string> BuildIncompletenessDocumentScope(ContextCapsule capsule)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var location in _graph.RequestCache.GetLocations(_symbolId.Value, _cancellationToken))
            paths.Add(location.DocumentPath);
        foreach (var item in ContextAssembler.EnumerateTierItems(capsule))
            if (item.DocumentPath != null)
                paths.Add(item.DocumentPath);
        foreach (var hop in capsule.IncomingPaths.Concat(capsule.OutgoingPaths).SelectMany(static path => path.Hops))
            if (hop.SourceDocument != null)
                paths.Add(hop.SourceDocument);
        return paths;
    }

    private void CollectGeneratedExclusionUncertainties(ContextCapsule capsule, HashSet<string> neighborhood)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var generatedOnly = _graph.GetGeneratedOnlySymbols(neighborhood, _cancellationToken);
        foreach (var symbolId in neighborhood.Order(StringComparer.Ordinal))
            if (generatedOnly.Contains(symbolId))
                capsule.Uncertainties.Add(new UncertaintyEntry([symbolId], "generated_excluded", UncertaintyDescriptions.GeneratedExcludedFromCapsule(symbolId)));
    }

    private static void CollectUnmodeledMediatRPatternUncertainties(ContextCapsule capsule, IEnumerable<AnnotationRecord> patterns)
    {
        foreach (var group in patterns.GroupBy(annotation => annotation.Value, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var ifaceName = group.Key;
            var symbolIds = group.Select(annotation => annotation.SymbolId)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var boundaryId = ifaceName switch
            {
                "IStreamRequestHandler" or "IAsyncStreamHandler" => "mediatr_stream_handler",
                "IPipelineBehavior" => "mediatr_pipeline_behavior",
                "IRequestExceptionHandler" => "mediatr_exception_handler",
                "IRequestPreProcessor" or "IRequestPostProcessor" => "mediatr_pre_post_processor",
                _ => null
            };
            var reason = boundaryId is not null
                ? DeclaredBoundaries.FindById(boundaryId)?.UncertaintyReason
                  ?? $"MediatR pattern '{ifaceName}' is not modeled: the implementing type was detected but no edge was emitted."
                : $"MediatR pattern '{ifaceName}' is not modeled: the implementing type was detected but no edge was emitted.";
            capsule.Uncertainties.Add(new UncertaintyEntry(symbolIds, "unmodeled_mediatr_pattern", reason));
        }
    }

    internal void PopulateSuggestedVerification(ContextCapsule capsule)
    {
        // TestedBy direction is production -> test. Query outgoing edges from the
        // anchor production symbol and collect targets as suggested tests.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tests = new List<(string TestId, string? ClassId)>();
        var productionIds = TestSymbolDiscovery.ExpandProductionSymbolIds(_symbolId.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var testedByByProduction = _graph.ReadOutgoing(productionIds, [nameof(EdgeKind.TestedBy)], _cancellationToken);
        foreach (var productionId in productionIds)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_graph.IsGeneratedOnly(productionId, _cancellationToken))
                continue;
            var outgoingEdges = testedByByProduction.GetValueOrDefault(productionId, [])
                .Where(static edge => edge.Kind == nameof(EdgeKind.TestedBy))
                .ToList();
            outgoingEdges.Sort(static (left, right) => ContextTierContext.CompareEdgesByNeighbor(left, right, neighborIsSource: false));
            foreach (var edge in outgoingEdges)
            {
                if (!seen.Add(edge.TargetSymbolId))
                    continue;

                tests.Add((edge.TargetSymbolId, SymbolId.DeriveContainingTypeSymbolId(edge.TargetSymbolId)));
            }
        }

        var pathByAssembly = new Dictionary<string, string?>(StringComparer.Ordinal);

        string? ProjectPathFor(string id)
        {
            if (!SymbolId.TryParse(id, out var parsed))
                return ResolveProjectPath(id);

            var assemblyName = MetadataReferenceIdentity.SimpleName(parsed.AssemblyIdentity);
            if (!pathByAssembly.TryGetValue(assemblyName, out var path))
                pathByAssembly[assemblyName] = path = ResolveProjectPath(id);
            return path;
        }

        string VerificationGroupPath(string id) => ResolveProjectPath(id) ?? ResolveSnapshotSolutionPath() ?? string.Empty;

        var projectGroups = new Dictionary<string, List<(string TestId, string? ClassId)>>(StringComparer.Ordinal);
        var fallbackTests = new List<(string TestId, string? ClassId)>();
        foreach (var test in tests)
        {
            var projectPath = ProjectPathFor(test.TestId);
            if (projectPath == null)
            {
                fallbackTests.Add(test);
                continue;
            }

            if (!projectGroups.TryGetValue(projectPath, out var groupTests))
                projectGroups[projectPath] = groupTests = [];
            groupTests.Add(test);
        }

        var groups = new List<(string SortPath, string Id, string Kind, string Key, int Count)>();
        foreach (var (projectPath, groupTests) in projectGroups)
        {
            var distinctClasses = groupTests
                .Select(static test => test.ClassId ?? test.TestId)
                .Distinct(StringComparer.Ordinal)
                .Count();
            if (groupTests.Count == 1)
            {
                groups.Add((projectPath, groupTests[0].TestId, "test", groupTests[0].TestId, 1));
            }
            else if (distinctClasses == 1 && groupTests[0].ClassId is { } classId)
            {
                groups.Add((projectPath, classId, "class", classId, groupTests.Count));
            }
            else
            {
                groups.Add((projectPath, $"project/{projectPath}", "project", projectPath, groupTests.Count));
            }
        }

        var fallbackPerClass = fallbackTests
            .Where(static test => test.ClassId != null)
            .GroupBy(static test => test.ClassId!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        var emittedClasses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (testId, classId) in fallbackTests)
        {
            if (classId == null || fallbackPerClass[classId] == 1)
            {
                groups.Add((VerificationGroupPath(testId), testId, "test", testId, 1));
                continue;
            }

            if (emittedClasses.Add(classId))
                groups.Add((VerificationGroupPath(classId), classId, "class", classId, fallbackPerClass[classId]));
        }

        groups.Sort(static (left, right) =>
        {
            var comparison = StringComparer.Ordinal.Compare(left.SortPath, right.SortPath);
            return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left.Id, right.Id);
        });

        var matchedProjects = ContextAssembler.EnumerateTierItems(capsule)
            .Select(MatchProjectKey)
            .Where(static key => key != null)
            .Distinct(ProjectFacts.AssemblyNameComparer)
            .ToList();
        if (matchedProjects.Count >= 3)
        {
            var solution = ResolveSnapshotSolutionPath();
            var command = solution == null ? "dotnet test" : $"dotnet test \"{solution}\"";
            capsule.SuggestedVerification.Add(new VerificationSuggestion(
                "full-suite",
                "Full suite",
                "Run the full suite because the change crosses three or more project boundaries.",
                command,
                "multi_project_blast_radius"));
        }

        var metadataIds = groups
            .Where(static group => group.Kind is "test" or "class")
            .Select(static group => group.Key)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (metadataIds.Count > 0)
            _graph.RequestCache.PrepareSymbols(metadataIds, _cancellationToken);
        foreach (var (_, _, kind, key, count) in groups)
        {
            if (kind == "project")
                AddProjectSuggestion(capsule, key, count);
            else if (kind == "class")
                AddClassSuggestion(capsule, key, count);
            else
                AddTestSuggestion(capsule, key, count);
        }
    }

    private void AddTestSuggestion(ContextCapsule capsule, string testId, int count)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var testInfo = _graph.RequestCache.GetSymbolInfo(testId, _cancellationToken);
        var testName = testInfo?.FullyQualifiedName ?? testId;
        var targetPath = ResolveProjectPath(testId) ?? ResolveSnapshotSolutionPath();
        var normalizedTestName = FqnNormalizer.NormalizeForCommand(testName);
        var command = targetPath == null
            ? $"dotnet test --filter \"FullyQualifiedName={normalizedTestName}\""
            : $"dotnet test \"{targetPath}\" --filter \"FullyQualifiedName={normalizedTestName}\"";

        capsule.SuggestedVerification.Add(new VerificationSuggestion(
            testId,
            testName,
            $"Run '{testName}' ({count} {(count == 1 ? "test" : "tests")}) to verify correctness after modifications.",
            command));
    }

    private void AddClassSuggestion(ContextCapsule capsule, string classId, int count)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var className = _graph.RequestCache.GetSymbolInfo(classId, _cancellationToken)?.FullyQualifiedName;
        if (string.IsNullOrEmpty(className))
            className = DeriveTypeName(classId);
        var targetPath = ResolveProjectPath(classId) ?? ResolveSnapshotSolutionPath();
        var normalizedClassName = FqnNormalizer.NormalizeForCommand(className);
        var command = targetPath == null
            ? $"dotnet test --filter \"FullyQualifiedName~{normalizedClassName}\""
            : $"dotnet test \"{targetPath}\" --filter \"FullyQualifiedName~{normalizedClassName}\"";

        capsule.SuggestedVerification.Add(new VerificationSuggestion(
            classId,
            className,
            $"Run '{className}' ({count} {(count == 1 ? "test" : "tests")}) to verify correctness after modifications.",
            command));
    }

    private void AddProjectSuggestion(ContextCapsule capsule, string projectPath, int count)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        capsule.SuggestedVerification.Add(new VerificationSuggestion(
            $"project/{projectPath}",
            projectPath,
            $"Run all {count} {(count == 1 ? "test" : "tests")} in '{projectPath}' to verify correctness after modifications.",
            $"dotnet test \"{projectPath}\""));
    }

    private static string DeriveTypeName(string classId)
    {
        return SymbolId.TryParse(classId, out var parsed)
               && parsed.DocCommentId.StartsWith("T:", StringComparison.Ordinal)
            ? SymbolId.WithoutFileLocalSuffix(parsed.DocCommentId.AsSpan("T:".Length)).ToString()
            : classId;
    }

    private string? MatchProjectKey(CapsuleItem item)
    {
        if (_snapshotMetadata == null || !SymbolId.TryParse(item.SymbolId, out var parsed))
            return null;

        var assemblyName = MetadataReferenceIdentity.SimpleName(parsed.AssemblyIdentity);
        foreach (var project in _snapshotMetadata.Projects)
        {
            var projectAssembly = ProjectFacts.GetAssemblyName(project);
            if (ProjectFacts.AssemblyNameComparer.Equals(projectAssembly, assemblyName))
                return projectAssembly;
        }

        return null;
    }

    private string? ResolveProjectPath(string symbolId)
    {
        if (_snapshotMetadata == null || !SymbolId.TryParse(symbolId, out var parsed))
            return null;

        var assemblyName = MetadataReferenceIdentity.SimpleName(parsed.AssemblyIdentity);
        string? matchedPath = null;
        foreach (var project in _snapshotMetadata.Projects)
        {
            if (!ProjectFacts.AssemblyNameComparer.Equals(ProjectFacts.GetAssemblyName(project), assemblyName))
                continue;
            if (string.IsNullOrEmpty(project.ProjectPath))
                return null;

            var normalized = PathNormalizer.ToForwardSlash(project.ProjectPath);
            if (matchedPath == null)
                matchedPath = normalized;
            else if (!PathNormalizer.PathComparer.Equals(matchedPath, normalized))
                return null;
        }

        return matchedPath;
    }

    private string? ResolveSnapshotSolutionPath()
    {
        if (_snapshotMetadata == null || string.IsNullOrWhiteSpace(_snapshotMetadata.SolutionPath))
            return null;

        var solution = PathNormalizer.ToForwardSlash(_snapshotMetadata.SolutionPath);
        if (string.IsNullOrWhiteSpace(_snapshotMetadata.GitRoot))
            return solution;

        var root = PathNormalizer.ToForwardSlash(_snapshotMetadata.GitRoot).TrimEnd('/');
        if (solution.StartsWith(root + "/", PathNormalizer.PathComparison))
            return solution[(root.Length + 1)..];

        return Path.IsPathRooted(_snapshotMetadata.SolutionPath)
            ? PathNormalizer.ToGitRelative(_snapshotMetadata.SolutionPath, _snapshotMetadata.GitRoot)
            : solution;
    }
}
