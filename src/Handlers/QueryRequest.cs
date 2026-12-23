using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal sealed record QueryBinding(
    string ResolvedSymbolId,
    IReadOnlySet<string>? ProjectAssemblies,
    string Fingerprint,
    QueryCursor? Cursor);

internal sealed record QueryRequest(
    string? Symbol,
    string? File,
    int? Line,
    string? Direction,
    IReadOnlyList<string> Relations,
    bool IncludeDirect,
    bool IncludePolymorphic,
    string? Projects,
    bool ExcludeTests,
    string? NameContains,
    string? Scope,
    IReadOnlyList<string> GroupBy,
    string Evidence,
    string? EvidenceNameContains,
    int Limit,
    string? Cursor,
    bool IncludeGenerated)
{
    internal const int DefaultLimit = 50;
    internal const string CursorKind = "query";
    private const string FingerprintMarker = "query-v1";

    internal static readonly FlagSpec DirectionFlag = FlagCatalog.Direction with
    {
        Description = "Selection direction: `incoming`, `outgoing` or `both`. Omit it for the anchor-only response; any other selection flag requires it.",
        AllowedValues = [QueryDirections.Incoming, QueryDirections.Outgoing, QueryDirections.Both]
    };

    private static readonly IReadOnlyList<string> DispatchNames = ["direct", "polymorphic"];

    internal static readonly IReadOnlyList<string> DefaultRelationKinds = ImpactReachability.DefaultTraversalKinds
        .Where(static name => name != nameof(EdgeKind.StaticallyCalls))
        .Order(StringComparer.Ordinal)
        .ToList();

    internal static (QueryRequest? Request, RequestError? Error) Parse(
        string? symbol,
        string? file,
        string? line,
        string? direction,
        string? relations,
        string? dispatch,
        string? projects,
        bool excludeTests,
        string? nameContains,
        string? scope,
        string? groupBy,
        string? evidence,
        string? evidenceNameContains,
        string? limit,
        string? cursor,
        bool includeGenerated)
    {
        var normalizedFile = HandlerBootstrap.NormalizeDocumentPath(file);
        var hasSymbol = !string.IsNullOrEmpty(symbol);
        var hasFileArg = !string.IsNullOrEmpty(normalizedFile);
        var hasLineArg = !string.IsNullOrEmpty(line);
        var normalizedScope = GraphQueryEngine.NormalizeScope(scope);

        if (hasFileArg != hasLineArg)
            return (null, new RequestError(
                RequestErrorKind.HalfPair,
                FlagCatalog.File,
                SecondaryParameter: FlagCatalog.Line));

        if (!hasSymbol && !hasFileArg)
            return (null, new RequestError(
                RequestErrorKind.NoAnchor,
                FlagCatalog.Symbol,
                SecondaryParameter: FlagCatalog.File,
                TertiaryParameter: FlagCatalog.Line));

        if (hasSymbol && hasFileArg)
            return (null, new RequestError(
                RequestErrorKind.BothAnchors,
                FlagCatalog.Symbol,
                SecondaryParameter: FlagCatalog.File,
                TertiaryParameter: FlagCatalog.Line));

        string? canonicalDirection = null;
        if (direction != null)
        {
            var lowered = direction.ToLowerInvariant();
            if (lowered is not (QueryDirections.Incoming or QueryDirections.Outgoing or QueryDirections.Both))
                return (null, new RequestError(
                    RequestErrorKind.NotOneOf,
                    DirectionFlag,
                    Value: direction,
                    Allowed: DirectionFlag.AllowedValues));
            canonicalDirection = lowered;
        }

        if (canonicalDirection == null)
        {
            if (relations != null)
                return (null, RequiresDirection(FlagCatalog.Relations));
            if (dispatch != null)
                return (null, RequiresDirection(FlagCatalog.Dispatch));
            if (projects != null)
                return (null, RequiresDirection(FlagCatalog.Projects));
            if (excludeTests)
                return (null, RequiresDirection(FlagCatalog.ExcludeTests));
            if (nameContains != null)
                return (null, RequiresDirection(FlagCatalog.NameContains));
            if (scope != null)
                return (null, RequiresDirection(FlagCatalog.Scope));
            if (groupBy != null)
                return (null, RequiresDirection(FlagCatalog.GroupBy));
            if (evidence != null)
                return (null, RequiresDirection(FlagCatalog.Evidence));
            if (evidenceNameContains != null)
                return (null, RequiresDirection(FlagCatalog.EvidenceNameContains));
            if (limit != null)
                return (null, RequiresDirection(FlagCatalog.Limit));
            if (cursor != null)
                return (null, RequiresDirection(FlagCatalog.Cursor));
        }

        IReadOnlyList<string> canonicalRelations;
        if (relations is null)
        {
            canonicalRelations = DefaultRelationKinds;
        }
        else
        {
            var outcome = ImpactHandler.TryParseNameFilter([relations], ImpactRequest.EdgeKindNames,
                out var parsedRelations, out var unknownKind);
            if (outcome == ImpactHandler.NameFilterParseOutcome.EmptyItem)
                return (null, new RequestError(RequestErrorKind.EmptyItem, FlagCatalog.Relations));
            if (outcome == ImpactHandler.NameFilterParseOutcome.UnknownName)
                return (null, new RequestError(
                    RequestErrorKind.UnknownName,
                    FlagCatalog.Relations,
                    Value: unknownKind,
                    Allowed: ImpactRequest.EdgeKindNames,
                    ItemLabel: "edge kind"));
            if (parsedRelations is null)
                return (null, new RequestError(
                    RequestErrorKind.NoNames,
                    FlagCatalog.Relations,
                    Allowed: ImpactRequest.EdgeKindNames,
                    ItemLabel: "edge kind"));
            canonicalRelations = parsedRelations.Order(StringComparer.Ordinal).ToList();
        }

        var includeDirect = true;
        var includePolymorphic = true;
        if (dispatch is not null)
        {
            var outcome = ImpactHandler.TryParseNameFilter([dispatch], DispatchNames, out var parsedDispatch,
                out var unknownDispatch);
            if (outcome == ImpactHandler.NameFilterParseOutcome.EmptyItem)
                return (null, new RequestError(RequestErrorKind.EmptyItem, FlagCatalog.Dispatch));
            if (outcome == ImpactHandler.NameFilterParseOutcome.UnknownName)
                return (null, new RequestError(
                    RequestErrorKind.UnknownName,
                    FlagCatalog.Dispatch,
                    Value: unknownDispatch,
                    Allowed: DispatchNames,
                    ItemLabel: "dispatch mode"));
            if (parsedDispatch is null)
                return (null, new RequestError(
                    RequestErrorKind.NoNames,
                    FlagCatalog.Dispatch,
                    Allowed: DispatchNames,
                    ItemLabel: "dispatch mode"));
            includeDirect = parsedDispatch.Contains("direct", StringComparer.Ordinal);
            includePolymorphic = parsedDispatch.Contains("polymorphic", StringComparer.Ordinal);
        }

        if (nameContains != null && nameContains.Length == 0)
            return (null, new RequestError(RequestErrorKind.EmptyItem, FlagCatalog.NameContains));

        if (scope != null && string.IsNullOrEmpty(normalizedScope))
            return (null, new RequestError(RequestErrorKind.EmptyPath, FlagCatalog.Scope));

        IReadOnlyList<string> canonicalGroupBy;
        if (groupBy is null)
        {
            canonicalGroupBy = [];
        }
        else
        {
            var outcome = ImpactHandler.TryParseNameFilter([groupBy], QueryGroupKeys.Values, out var parsedGroupBy,
                out var unknownGroupBy);
            if (outcome == ImpactHandler.NameFilterParseOutcome.EmptyItem)
                return (null, new RequestError(RequestErrorKind.EmptyItem, FlagCatalog.GroupBy));
            if (outcome == ImpactHandler.NameFilterParseOutcome.UnknownName)
                return (null, new RequestError(
                    RequestErrorKind.UnknownName,
                    FlagCatalog.GroupBy,
                    Value: unknownGroupBy,
                    Allowed: QueryGroupKeys.Values,
                    ItemLabel: "group key"));
            if (parsedGroupBy is null)
                return (null, new RequestError(
                    RequestErrorKind.NoNames,
                    FlagCatalog.GroupBy,
                    Allowed: QueryGroupKeys.Values,
                    ItemLabel: "group key"));
            canonicalGroupBy = parsedGroupBy;
        }

        var canonicalEvidence = QueryEvidenceLevels.None;
        if (evidence != null)
        {
            var lowered = evidence.ToLowerInvariant();
            if (!QueryEvidenceLevels.Values.Contains(lowered, StringComparer.Ordinal))
                return (null, new RequestError(
                    RequestErrorKind.NotOneOf,
                    FlagCatalog.Evidence,
                    Value: evidence,
                    Allowed: QueryEvidenceLevels.Values));
            canonicalEvidence = lowered;
        }

        if (evidenceNameContains != null && evidenceNameContains.Length == 0)
            return (null, new RequestError(RequestErrorKind.EmptyItem, FlagCatalog.EvidenceNameContains));

        if (evidenceNameContains != null && canonicalEvidence == QueryEvidenceLevels.None)
            return (null, new RequestError(
                RequestErrorKind.Requires,
                FlagCatalog.EvidenceNameContains,
                SecondaryParameter: FlagCatalog.Evidence));

        int? parsedLine = null;
        if (hasFileArg)
        {
            if (!RequestError.TryParsePositiveInt(line, 1, FlagCatalog.Line, out var parsed, out var lineError))
                return (null, lineError);
            parsedLine = parsed;
        }

        if (!RequestError.TryParsePositiveInt(limit, DefaultLimit, FlagCatalog.Limit, out var parsedLimit, out var limitError))
            return (null, limitError);

        return (new QueryRequest(
            symbol,
            normalizedFile,
            parsedLine,
            canonicalDirection,
            canonicalRelations,
            includeDirect,
            includePolymorphic,
            projects,
            excludeTests,
            nameContains,
            normalizedScope,
            canonicalGroupBy,
            canonicalEvidence,
            evidenceNameContains,
            parsedLimit,
            cursor,
            includeGenerated), null);
    }

    private static RequestError RequiresDirection(FlagSpec parameter) =>
        new(RequestErrorKind.Requires, parameter, SecondaryParameter: DirectionFlag);

    internal (QueryBinding? Binding, RequestError? Error) Bind(SqliteIndexStore store, string snapshotId) =>
        Bind(store, snapshotId, null);

    internal (QueryBinding? Binding, RequestError? Error) Bind(SqliteIndexStore store, string snapshotId, SnapshotRow? snapshot)
    {
        string resolved;
        if (!string.IsNullOrEmpty(Symbol))
        {
            if (HandlerBootstrap.TryResolveSymbolInfo(store, Symbol, snapshotId, IncludeGenerated) is { } info)
                resolved = info.SymbolId.Value;
            else if (HandlerBootstrap.ResolveBoundaryNode(store, Symbol, snapshotId) is { } boundary)
            {
                if (Direction is QueryDirections.Outgoing or QueryDirections.Both)
                    return (null, new RequestError(RequestErrorKind.ExternalTypeAnchor, DirectionFlag));
                resolved = boundary.NodeId;
            }
            else
            {
                HandlerBootstrap.FailSymbolNotFound(Symbol, snapshotId);
                return default;
            }
        }
        else
        {
            if (!store.DocumentExists(File!, snapshotId))
                return (null, new RequestError(
                    RequestErrorKind.DocumentNotFound,
                    FlagCatalog.File,
                    Message: DocumentMessages.NotFound(File!, snapshotId)));

            resolved = store.NavigateToLocation(File!, Line!.Value, snapshotId, IncludeGenerated)?.SymbolId ?? string.Empty;
            if (string.IsNullOrEmpty(resolved))
                return (null, new RequestError(
                    RequestErrorKind.NoSymbolAtLocation,
                    FlagCatalog.File,
                    File: File,
                    Line: Line));
        }

        IReadOnlySet<string>? projectAssemblies = null;
        if (Projects != null)
        {
            snapshot ??= store.LoadSnapshotMetadata(snapshotId);
            var projects = snapshot?.Projects ?? [];
            var projectNames = projects.Select(static project => project.Name)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var project in projects)
            {
                var assembly = ProjectFacts.GetAssemblyName(project);
                byName[project.Name] = assembly;
                byName[assembly] = assembly;
            }

            var known = byName.Keys.Order(StringComparer.Ordinal).ToList();
            var outcome = ImpactHandler.TryParseNameFilter([Projects], known, out var parsedProjects, out var unknown);
            if (outcome == ImpactHandler.NameFilterParseOutcome.EmptyItem)
                return (null, new RequestError(RequestErrorKind.EmptyItem, FlagCatalog.Projects));
            if (outcome == ImpactHandler.NameFilterParseOutcome.UnknownName)
                return (null, new RequestError(
                    RequestErrorKind.UnknownName,
                    FlagCatalog.Projects,
                    Value: unknown,
                    Allowed: projectNames,
                    ItemLabel: "project"));
            if (parsedProjects is null)
                return (null, new RequestError(
                    RequestErrorKind.NoNames,
                    FlagCatalog.Projects,
                    Allowed: projectNames,
                    ItemLabel: "project"));

            var assemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in parsedProjects)
                assemblies.Add(byName[name]);
            projectAssemblies = assemblies;
        }

        var normalizedProjects = projectAssemblies?
            .Order(StringComparer.Ordinal)
            .ToList();
        var fingerprint = ComputeFingerprint(
            resolved,
            Direction,
            Relations,
            IncludeDirect,
            IncludePolymorphic,
            normalizedProjects,
            ExcludeTests,
            NameContains,
            EvidenceNameContains,
            GroupBy,
            IncludeGenerated,
            Scope);

        QueryCursor? queryCursor = null;
        if (!string.IsNullOrEmpty(Cursor))
        {
            queryCursor = QueryCursor.TryDecode(Cursor);
            if (queryCursor == null)
                return (null, new RequestError(RequestErrorKind.InvalidCursor, FlagCatalog.Cursor));

            try
            {
                queryCursor.Validate(snapshotId, fingerprint);
            }
            catch (ArgumentException ex)
            {
                return (null, CursorError(ex));
            }
        }

        return (new QueryBinding(resolved, projectAssemblies, fingerprint, queryCursor), null);
    }

    internal static RequestError CursorError(ArgumentException exception) =>
        new(RequestErrorKind.InvalidCursor, FlagCatalog.Cursor, Message: exception.Message);

    internal static string ComputeFingerprint(
        string resolvedSymbolId,
        string? direction,
        IReadOnlyList<string> canonicalRelations,
        bool includeDirect,
        bool includePolymorphic,
        IReadOnlyList<string>? normalizedProjects,
        bool excludeTests,
        string? nameContains,
        string? evidenceNameContains,
        IReadOnlyList<string>? groupBy,
        bool includeGenerated,
        string? scope = null)
    {
        var dispatch = string.Join(",", new[] { includeDirect ? "direct" : null, includePolymorphic ? "polymorphic" : null }
            .Where(static value => value != null)
            .Order(StringComparer.Ordinal));
        var projects = normalizedProjects == null ? null : string.Join(",", normalizedProjects);
        var groups = groupBy == null ? null : string.Join(",", groupBy);
        return CursorUtils.JoinFingerprint(
            FingerprintMarker,
            resolvedSymbolId,
            direction,
            string.Join(",", canonicalRelations),
            dispatch,
            projects,
            excludeTests,
            nameContains,
            evidenceNameContains,
            groups,
            includeGenerated,
            scope);
    }
}
