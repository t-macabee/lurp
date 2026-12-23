using Lurp.Shared;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal sealed class DeadCandidateStore
{
    private static readonly HashSet<string> StrongProvenance = new(DeadCandidateLiveness.StrongProvenance, StringComparer.Ordinal);

    private static readonly HashSet<string> CandidateKinds = new(DeadCandidateLiveness.CandidateKinds, StringComparer.Ordinal);

    private const string DeserializationConstructorSuffix =
        "#ctor(System.Runtime.Serialization.SerializationInfo,System.Runtime.Serialization.StreamingContext)";

    private readonly SqliteConnection _connection;

    public DeadCandidateStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <summary>
    ///     The declaration query of <see cref="FetchDeclarationInfo" />. One owner: the
    ///     plan tests pin this text, so a change here is what they see.
    /// </summary>
    internal static string DeclarationSql() => $"""
        SELECT d.symbol_id, d.document_version_id, d.full_start, d.full_end, COALESCE(d.is_generated,0)
        FROM declarations d
        CROSS {SnapshotDeclarationLink.Join("d", "sdecl")}
        WHERE d.symbol_id IN (SELECT value FROM json_each(@symbolIds));
        """;

    /// <summary>
    ///     The incoming-edge query of <see cref="FetchIncomingEdgesBatched" />, for one
    ///     edge-kind list and one JSON array of symbol ids. It selects only the columns that the
    ///     classification reads: endpoints, kind and provenance. The unary <c>+</c> keeps the kind
    ///     filter off the index choice: without planner statistics SQLite rates the literal
    ///     kind list as more selective than the JSON list and seeks
    ///     <c>idx_edges_snapshot_kind</c>, which reads every edge of those kinds.
    /// </summary>
    internal static string IncomingEdgesSql(IReadOnlyList<string> kinds)
    {
        var kindList = string.Join(",", kinds.Select(k => $"'{k}'"));
        return $"""
            SELECT edge_id, source_symbol_id, target_symbol_id, kind, provenance
            FROM edges
            WHERE snapshot_id = @snapshotId
              AND target_symbol_id IN (SELECT value FROM json_each(@symbolIds))
              AND {RegistrationFacts.NeighborSql()}
              AND +kind IN ({kindList});
            """;
    }

    /// <summary>
    ///     The convention assembly-scan edge query of <see cref="FetchAssemblyScanOwners" />.
    ///     Uses a binary range seek (<c>&gt;=</c> / <c>&lt;</c>) instead of <c>LIKE @prefix</c>
    ///     so SQLite probes <c>idx_edges_target_kind_source</c> on both columns (under default
    ///     case-insensitive LIKE rules, a bound LIKE parameter cannot use a BINARY index and
    ///     treats <c>_</c> as a wildcard).
    /// </summary>
    internal static string AssemblyScanOwnersSql() => """
        SELECT source_symbol_id, target_symbol_id
        FROM edges
        WHERE snapshot_id = @snapshotId
          AND target_symbol_id >= @prefixStart
          AND target_symbol_id < @prefixEnd;
        """;

    internal static (string Start, string End) AssemblyScanPrefixRange()
    {
        const string prefix = GraphNodeIds.AssemblyScanConventionPrefix;
        var lastChar = prefix[^1];
        if (lastChar >= '\x7F')
            throw new InvalidOperationException("AssemblyScanConventionPrefix must end with an ASCII character below 0x7F.");
        return (prefix, prefix[..^1] + (char)(lastChar + 1));
    }

    public DeadCandidatePage GetDeadCandidatesPage(
        string snapshotId,
        string? project,
        string? document,
        string? kind,
        bool includePublic,
        bool includeGenerated,
        bool includeTests,
        int limit,
        DeadCandidateCursor? cursor,
        string? status = null)
    {
        if (string.IsNullOrEmpty(snapshotId))
            throw new ArgumentException("snapshotId is required.", nameof(snapshotId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (!string.IsNullOrEmpty(status) && !DeadCandidateStatus.TryGetCanonical(status, out status))
            throw new ArgumentException($"status must be one of: {DeadCandidateStatus.AllText}.", nameof(status));

        var fingerprint = DeadCandidateCursor.ComputeFingerprint(project, document, kind, includePublic, includeGenerated, includeTests, status);
        if (cursor != null)
        {
            cursor.Validate(snapshotId, fingerprint);
        }

        // Fetch base candidate rows for snapshot
        var allCandidates = FetchCandidateRows(snapshotId);

        // Fetch auxiliary persisted facts once
        var conventions = FetchConventionFacts(snapshotId);
        var assemblyScanOwners = FetchAssemblyScanOwners(snapshotId);
        var bindingRecords = FetchBindingIncompleteness(snapshotId);
        var projectFacts = ProjectFacts.Load(_connection, snapshotId);
        if (!string.IsNullOrEmpty(project) && !projectFacts.HasAssembly(project))
            throw new ArgumentException(ProjectMessages.NotFound(project, snapshotId));
        var incompletenessByDocument = BuildUnobservableByDocument(bindingRecords);
        var incompletenessProjects = BuildUnobservableProjects(bindingRecords, projectFacts);
        // Pre-fetch declarations for all candidates in batches
        var candidateIds = allCandidates.Where(c => CandidateKinds.Contains(c.Kind)).Select(c => c.SymbolId).ToList();
        var declInfo = FetchDeclarationInfo(snapshotId, candidateIds, out var coDeclaredPeers);

        // Apply candidate-universe filters (kind, project, document, generated, tests) in-memory.
        // Metadata is parsed once per candidate row into CandidateFacts and reused by the filter
        // loop and the evaluation loop (R5.1: one parse per candidate). B34 keeps every parsed
        // fact by id, so an accessor can read its associated symbol's facts and a type can read
        // its members' facts even when those symbols are filtered out of this page.
        var factsById = new Dictionary<string, CandidateFacts>(StringComparer.Ordinal);
        var filteredCandidates = new List<CandidateFacts>();
        foreach (var c in allCandidates)
        {
            if (!CandidateKinds.Contains(c.Kind))
                continue;

            var facts = BuildFacts(c, projectFacts);
            factsById[facts.SymbolId] = facts;

            if (!string.IsNullOrEmpty(kind) && !string.Equals(c.Kind, kind, StringComparison.OrdinalIgnoreCase))
                continue;

            // Universe exclusions (design decision 4): no user can call these, or the compiler
            // calls them. They are skipped like is_extension_block and never counted.
            if (facts.IsExtensionBlock || facts.IsStaticConstructor || facts.IsImplicitlyDeclared)
                continue;

            var assemblyName = facts.AssemblyName;
            if (!includeTests && facts.IsTest)
                continue;

            // project filter: exact match on assembly name
            if (!string.IsNullOrEmpty(project) && !ProjectFacts.AssemblyNameComparer.Equals(assemblyName, project))
                continue;

            // document filter: requires at least one declaration in that document
            if (!string.IsNullOrEmpty(document))
            {
                if (!declInfo.TryGetValue(c.SymbolId, out var di) || !di.DocumentPaths.Contains(document, StringComparer.Ordinal))
                    continue;
            }

            // is_generated: derived from declInfo
            var isGenerated = declInfo.TryGetValue(c.SymbolId, out var d) && d.IsGenerated;
            if (!includeGenerated && isGenerated)
                continue;

            filteredCandidates.Add(facts);
        }

        // Candidate count is filtered universe before LIVE/suppression
        var candidateCount = filteredCandidates.Count;

        if (filteredCandidates.Count == 0)
            return new DeadCandidatePage([], null, candidateCount, 0, 0, 0, snapshotId, fingerprint);

        // Sort for deterministic keyset
        filteredCandidates.Sort((a, b) => string.Compare(a.SymbolId, b.SymbolId, StringComparison.Ordinal));

        var hasTypeCandidate = filteredCandidates.Any(static f => f.Kind == nameof(IndexedSymbolKind.Type));

        // B24: an accessor inherits its property's or event's edges by role, so the associated
        // symbol's live edges must be fetched alongside the candidate's own.
        var fetchIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in filteredCandidates)
        {
            AddIncomingTargets(f);
            if (coDeclaredPeers.TryGetValue(f.SymbolId, out var peers))
            {
                foreach (var peerId in peers)
                    AddIncomingTargets(factsById[peerId]);
            }
        }

        void AddIncomingTargets(CandidateFacts facts)
        {
            fetchIds.Add(facts.SymbolId);
            if (facts.AssociatedSymbolId != null)
                fetchIds.Add(facts.AssociatedSymbolId);
        }

        // D145: map associated symbol (property/event) -> its accessor ids once per call, so a
        // property/event ignores edges from its own accessors and an accessor ignores edges from
        // its associated symbol and sibling accessors.
        var accessorsByAssociatedSymbol = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var f in factsById.Values)
        {
            if (f.AssociatedSymbolId != null)
            {
                if (!accessorsByAssociatedSymbol.TryGetValue(f.AssociatedSymbolId, out var accessors))
                {
                    accessors = [];
                    accessorsByAssociatedSymbol[f.AssociatedSymbolId] = accessors;
                }
                accessors.Add(f.SymbolId);
            }
        }

        // B25: a type inherits from its descendants. Descendants are found through each member's
        // derived containing type and through the type-to-nested-type Contains edges.
        var membersByContainingType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var containsChildren = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (hasTypeCandidate)
        {
            foreach (var c in allCandidates)
            {
                var enclosing = SymbolId.DeriveContainingTypeSymbolId(c.SymbolId);
                if (enclosing != null)
                {
                    if (!membersByContainingType.TryGetValue(enclosing, out var members))
                    {
                        members = [];
                        membersByContainingType[enclosing] = members;
                    }
                    members.Add(c.SymbolId);
                }

                if (CandidateKinds.Contains(c.Kind))
                    fetchIds.Add(c.SymbolId);
            }
            FetchContainsChildren(snapshotId, containsChildren);
        }

        // Batched LIVE incoming edges for fetchIds
        var incomingByTarget = FetchIncomingEdgesBatched(snapshotId, fetchIds.ToList(), DeadCandidateLiveness.LiveEdgeKinds);
        var dispatchSourceAccessorKinds = FetchDispatchSourceAccessorKinds(snapshotId, factsById.Values, incomingByTarget);

        // B25: type-use edges are not LIVE kinds, so they are one extra batched query for the
        // Type candidates only.
        var typeUseByTarget = new Dictionary<string, List<EdgeRecord>>(StringComparer.Ordinal);
        var subtreeByType = new Dictionary<string, TypeSubtree>(StringComparer.Ordinal);
        if (hasTypeCandidate)
        {
            var typeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in filteredCandidates)
            {
                if (candidate.Kind != nameof(IndexedSymbolKind.Type))
                    continue;
                typeIds.Add(candidate.SymbolId);
                if (coDeclaredPeers.TryGetValue(candidate.SymbolId, out var peers))
                    typeIds.UnionWith(peers);
            }
            typeUseByTarget = FetchIncomingEdgesBatched(snapshotId, typeIds.ToList(), DeadCandidateLiveness.TypeUseEdgeKinds);
            foreach (var typeId in typeIds)
                subtreeByType[typeId] = CollectSubtree(typeId, membersByContainingType, containsChildren);
        }

        // Evaluate each candidate to status/reason
        var evaluated = new List<EvaluatedCandidate>();

        foreach (var cand in filteredCandidates)
        {
            var decl = declInfo.TryGetValue(cand.SymbolId, out var d) ? d : DeclInfo.Empty();

            var incoming = BuildEffectiveIncoming(cand, incomingByTarget, typeUseByTarget, subtreeByType, accessorsByAssociatedSymbol,
                dispatchSourceAccessorKinds);
            List<CandidateFacts> linkedCopies = [];
            if (coDeclaredPeers.TryGetValue(cand.SymbolId, out var peers))
            {
                linkedCopies = peers.Order(StringComparer.Ordinal).Select(peerId => factsById[peerId]).ToList();
                // Apply each compilation's own self-source and accessor-role filters before merging.
                foreach (var copy in linkedCopies)
                    incoming.AddRange(BuildEffectiveIncoming(copy, incomingByTarget, typeUseByTarget,
                        subtreeByType, accessorsByAssociatedSymbol, dispatchSourceAccessorKinds));
                incoming = incoming.Distinct().ToList();
            }
            var hasStrong = incoming.Any(e => StrongProvenance.Contains(e.Provenance));
            if (hasStrong)
                continue;

            // Prepare incoming summary
            var summary = BuildIncomingSummary(incoming);

            // Determine if overlaps binding incompleteness (unobservable)
            var bindingUncertainty = linkedCopies.Prepend(cand)
                .Select(copy => (Copy: copy, Paths: declInfo.TryGetValue(copy.SymbolId, out var copyDecl) ? copyDecl.DocumentPaths : []))
                .Where(scope => OverlapsBindingIncompleteness(scope.Paths, scope.Copy.AssemblyName, incompletenessByDocument, incompletenessProjects))
                .Select(scope => MakeBindingIncompletenessUncertainty(cand.SymbolId, bindingRecords, projectFacts, scope.Paths, scope.Copy.AssemblyName))
                .FirstOrDefault();

            var verdict = ClassifyCandidate(
                cand, decl, incoming, includePublic, includeGenerated, includeTests,
                bindingUncertainty, projectFacts,
                factsById, subtreeByType, conventions, assemblyScanOwners, linkedCopies);
            if (verdict is null)
                continue;

            if (!string.IsNullOrEmpty(status) && verdict.Status != status)
                continue;

            evaluated.Add(new EvaluatedCandidate(cand, decl, verdict, summary));
        }

        var deadCount = evaluated.Count(e => e.Verdict.Status == DeadCandidateStatus.ProvedDead);
        var uncertainCount = evaluated.Count(e => e.Verdict.Status == DeadCandidateStatus.UncertainDead || e.Verdict.Status == DeadCandidateStatus.Uncertain);
        var unresolvedCount = evaluated.Count(e => e.Verdict.Status == DeadCandidateStatus.Unresolved);

        // The cursor is keyset over dead symbol ids, not over the candidate universe.
        IEnumerable<EvaluatedCandidate> windowed = evaluated;
        if (cursor != null)
        {
            windowed = windowed.Where(e => string.Compare(e.Candidate.SymbolId, cursor.LastSymbolId, StringComparison.Ordinal) > 0);
        }
        var consumedBefore = cursor == null
            ? 0
            : evaluated.Count(e => string.Compare(e.Candidate.SymbolId, cursor.LastSymbolId, StringComparison.Ordinal) <= 0);
        var pageItems = windowed.Take(limit + 1).ToList();
        string? nextCursor = null;
        if (pageItems.Count > limit)
        {
            pageItems.RemoveAt(pageItems.Count - 1);
            var last = pageItems[^1];
            nextCursor = new DeadCandidateCursor(snapshotId, fingerprint, last.Candidate.SymbolId).Encode();
        }

        // Locations are built for the delivered page only: no classification step reads them.
        var locationsBySymbol = FetchLocations(pageItems);
        var entries = pageItems.Select(item => new DeadCandidateEntry(
                item.Candidate.SymbolId,
                item.Candidate.Row.Fqn,
                item.Candidate.Kind,
                item.Candidate.Accessibility,
                item.Candidate.EffectiveAccessibility,
                item.Declarations.DocumentPaths.Count > 0 ? item.Declarations.DocumentPaths[0] : null,
                locationsBySymbol[item.Candidate.SymbolId],
                item.Candidate.AssemblyName,
                item.Declarations.DeclarationCount,
                item.Declarations.IsGenerated,
                item.Verdict.Status,
                item.Verdict.Reason,
                item.Verdict.Uncertainties,
                item.Summary))
            .ToList();

        return new DeadCandidatePage(entries, nextCursor, candidateCount, deadCount, uncertainCount, unresolvedCount, snapshotId, fingerprint, consumedBefore);
    }

    private sealed record EvaluatedCandidate(
        CandidateFacts Candidate,
        DeclInfo Declarations,
        CandidateVerdict Verdict,
        DeadCandidateIncomingSummary Summary);

    private List<CandidateRow> FetchCandidateRows(string snapshotId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT ss.symbol_id, s.kind, ss.fqn, ss.metadata_json, s.doc_comment_id, s.assembly_identity
            FROM snapshot_symbols ss
            JOIN symbols s ON s.symbol_id = ss.symbol_id
            WHERE ss.snapshot_id = @snapshotId
            ORDER BY ss.symbol_id ASC;
            """;
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        var list = new List<CandidateRow>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new CandidateRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }
        return list;
    }

    internal sealed record CandidateVerdict(string Status, string Reason, List<DeadCandidateUncertainty> Uncertainties);

    internal static CandidateVerdict? ClassifyCandidate(
        CandidateFacts cand,
        DeclInfo decl,
        List<EdgeRecord> incoming,
        bool includePublic,
        bool includeGenerated,
        bool includeTests,
        DeadCandidateUncertainty? bindingUncertainty,
        ProjectFacts projectFacts,
        Dictionary<string, CandidateFacts> factsById,
        Dictionary<string, TypeSubtree> subtreeByType,
        ConventionFacts conventions,
        Dictionary<string, List<string>>? assemblyScanOwners = null,
        IReadOnlyList<CandidateFacts>? linkedCopies = null)
    {
        string status;
        string reason;
        List<DeadCandidateUncertainty> uncertainties;
        var copies = (linkedCopies ?? []).Prepend(cand).ToList();

        if (bindingUncertainty != null)
        {
            status = DeadCandidateStatus.Unresolved;
            reason = DeadCandidateReason.BindingIncompleteness;
            uncertainties = [bindingUncertainty];
        }
        else if (copies.Any(IsProcessEntryPoint))
        {
            // Checked ahead of the public/protected suppression below: the entry point's own
            // accessibility varies by coding style (private for top-level statements, often
            // public/internal for an explicit Main), and either way "nothing in-repo calls the
            // process entry point" is definitional, not evidence of dead code. Surface it
            // visibly as uncertain rather than either proved_dead or silently excluded.
            status = DeadCandidateStatus.UncertainDead;
            reason = DeadCandidateReason.EntryPointConvention;
            uncertainties = [MakeEntryPointConventionUncertainty(cand.SymbolId, cand.Kind == nameof(IndexedSymbolKind.Type))];
        }
        else if (copies.Any(static copy => copy.ImplementsExternalMember))
        {
            // Calls through a member declared outside the indexed snapshot can come from outside the index.
            status = DeadCandidateStatus.UncertainDead;
            reason = DeadCandidateReason.ExternalInterfaceImplementation;
            uncertainties = [MakeExternalInterfaceImplementationUncertainty(cand.SymbolId)];
        }
        else if (copies.Any(copy => PublicSurface.IsExposed(copy.Accessibility, copy.EffectiveAccessibility, copy.AssemblyName, projectFacts) == true))
        {
            if (!includePublic)
                return null;

            if (incoming.Count == 0 && GetConventionVerdict(copies, factsById, subtreeByType, conventions) is { } publicConvention)
                return publicConvention;

            status = DeadCandidateStatus.UncertainDead;
            reason = DeadCandidateReason.PublicSurface;
            uncertainties = [MakePublicSurfaceUncertainty(cand.SymbolId)];
        }
        else if (FindUnmodeledScan(copies, factsById, assemblyScanOwners) is { } scan)
        {
            status = DeadCandidateStatus.Unresolved;
            reason = DeadCandidateReason.BindingIncompleteness;
            uncertainties = [MakeAssemblyScanUncertainty(cand.SymbolId, scan.AssemblyName, scan.Owners)];
        }
        else if (decl.IsGenerated && includeGenerated)
        {
            status = DeadCandidateStatus.Uncertain;
            reason = DeadCandidateReason.GeneratedExcluded;
            uncertainties = [MakeGeneratedUncertainty(cand.SymbolId)];
        }
        else if (cand.IsTest && includeTests)
        {
            status = DeadCandidateStatus.Uncertain;
            reason = DeadCandidateReason.TestHarness;
            uncertainties = [MakeTestHarnessUncertainty(cand.SymbolId)];
        }
        else if (incoming.Count > 0)
        {
            var best = GetStrongestWeak(incoming);
            switch (best.Provenance)
            {
                case Provenance.Possible:
                    status = DeadCandidateStatus.UncertainDead;
                    reason = DeadCandidateReason.PossibleDispatch;
                    uncertainties = [MakePossibleDispatchUncertainty(best)];
                    break;
                case Provenance.Convention:
                    status = DeadCandidateStatus.UncertainDead;
                    reason = DeadCandidateReason.FrameworkConvention;
                    uncertainties = [MakeFrameworkConventionUncertainty(best)];
                    break;
                case Provenance.NameCandidate:
                    status = DeadCandidateStatus.UncertainDead;
                    reason = DeadCandidateReason.NameCandidate;
                    uncertainties = [MakeNameCandidateUncertainty(best)];
                    break;
                case Provenance.RuntimeUnknown:
                    status = DeadCandidateStatus.Unresolved;
                    reason = DeadCandidateReason.RuntimeUnknown;
                    uncertainties = [MakeRuntimeUnknownUncertainty(best)];
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown weak provenance '{best.Provenance}' on {best.Kind} edge from '{best.SourceSymbolId}' to '{best.TargetSymbolId}'.");
            }
        }
        else if (GetConventionVerdict(copies, factsById, subtreeByType, conventions) is { } convention)
            return convention;
        else
        {
            status = DeadCandidateStatus.ProvedDead;
            reason = DeadCandidateReason.NoIncomingLiveEdges;
            uncertainties = [];
        }

        return new CandidateVerdict(status, reason, uncertainties);
    }

    internal sealed class ConventionFacts
    {
        public HashSet<string> EfSources { get; } = [];
        public HashSet<string> EfDirectTargets { get; } = [];
        public HashSet<string> EfMemberTypes { get; } = [];
        public HashSet<string> SerializationTargets { get; } = [];
        public HashSet<string> SerializationReadTargets { get; } = [];
        public HashSet<string> SerializationWriteTargets { get; } = [];
        public HashSet<string> SerializationConstructorTargets { get; } = [];

        public bool HasSerializationTarget(string symbolId, string? accessorKind) =>
            SerializationTargets.Contains(symbolId) ||
            (accessorKind switch
            {
                "get" => SerializationWriteTargets.Contains(symbolId),
                "set" or "init" => SerializationReadTargets.Contains(symbolId),
                null => SerializationReadTargets.Contains(symbolId) || SerializationWriteTargets.Contains(symbolId),
                _ => false
            });

        public HashSet<string> OptionsTypes { get; } = [];
        public HashSet<string> UnmodeledMediatRTypes { get; } = [];
        public HashSet<string> FrameworkActivatedTypes { get; } = [];
        public HashSet<string> AttributeTypeofTargets { get; } = [];
    }

    // INDEXED BY: see ContainsChildrenSql. CROSS JOIN keeps the recursive queue outer: without
    // planner statistics SQLite otherwise reads every edge of the snapshot in each step.
    internal static string ConventionFactsSql => $"""
        WITH RECURSIVE
            convention_edges(kind, source_id, target_id) AS MATERIALIZED (
                SELECT kind, source_symbol_id, target_symbol_id
                FROM edges INDEXED BY idx_edges_snapshot_kind
                WHERE snapshot_id = @snapshotId AND kind IN (@mapsTo, @registers, @handles)
                  AND {RegistrationFacts.NeighborSql()}
            ),
            mappings(source_id, target_id) AS MATERIALIZED (
                SELECT source_id, target_id FROM convention_edges WHERE kind = @mapsTo
            ),
            member_types(symbol_id) AS (
                SELECT target_id FROM mappings
                UNION
                SELECT e.target_symbol_id
                FROM member_types m
                CROSS JOIN edges e ON e.source_symbol_id = m.symbol_id
                WHERE e.snapshot_id = @snapshotId AND e.kind = @inherits
            )
        SELECT 'ef_source', source_id FROM mappings
        UNION
        SELECT 'ef_target', target_id FROM mappings
        UNION ALL
        SELECT 'ef_member_type', symbol_id FROM member_types
        UNION ALL
        SELECT CASE
            WHEN kind = 'serialization_contract' AND value IN ('implicit_read', 'implicit_write', 'implicit_ctor') THEN value
            ELSE kind
        END, symbol_id FROM annotations
        WHERE snapshot_id = @snapshotId AND (
            (kind = 'serialization_contract' AND (value IN ('included', 'implicit', 'implicit_read', 'implicit_write', 'implicit_ctor') OR value LIKE 'name=%'))
            OR (kind = 'options_binding' AND value = 'configured')
            OR kind = 'unmodeled_mediatr_pattern'
            OR (kind = 'framework_activation' AND value = 'mvc_controller')
        )
        UNION ALL
        SELECT DISTINCT kind, target_id FROM convention_edges WHERE kind <> @mapsTo;
        """;

    internal static string AttributeTypeofTargetsSql => """
        SELECT DISTINCT e.target_symbol_id
        FROM edges e INDEXED BY idx_edges_snapshot_kind
        CROSS JOIN edge_sites es ON es.edge_id = e.edge_id
        WHERE e.snapshot_id = @snapshotId AND e.kind = @reflectionTypeRef AND es.in_attribute_argument = 1;
        """;

    private ConventionFacts FetchConventionFacts(string snapshotId)
    {
        var facts = new ConventionFacts();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = ConventionFactsSql;
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        cmd.Parameters.AddWithValue("@mapsTo", nameof(EdgeKind.MapsTo));
        cmd.Parameters.AddWithValue("@inherits", nameof(EdgeKind.Inherits));
        cmd.Parameters.AddWithValue("@registers", nameof(EdgeKind.Registers));
        cmd.Parameters.AddWithValue("@handles", nameof(EdgeKind.Handles));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var symbolId = reader.GetString(1);
            switch (reader.GetString(0))
            {
                case "ef_source": facts.EfSources.Add(symbolId); break;
                case "ef_target": facts.EfDirectTargets.Add(symbolId); break;
                case "ef_member_type": facts.EfMemberTypes.Add(symbolId); break;
                case "serialization_contract": facts.SerializationTargets.Add(symbolId); break;
                case "implicit_read": facts.SerializationReadTargets.Add(symbolId); break;
                case "implicit_write": facts.SerializationWriteTargets.Add(symbolId); break;
                case "implicit_ctor": facts.SerializationConstructorTargets.Add(symbolId); break;
                case "options_binding": facts.OptionsTypes.Add(symbolId); break;
                case "unmodeled_mediatr_pattern": facts.UnmodeledMediatRTypes.Add(symbolId); break;
                case "framework_activation":
                case nameof(EdgeKind.Registers) when symbolId.StartsWith("T:", StringComparison.Ordinal):
                    facts.FrameworkActivatedTypes.Add(symbolId);
                    break;
                case nameof(EdgeKind.Handles):
                    if (SymbolId.DeriveContainingTypeSymbolId(symbolId) is { } typeId)
                        facts.FrameworkActivatedTypes.Add(typeId);
                    break;
            }
        }

        using var attributeCmd = _connection.CreateCommand();
        attributeCmd.CommandText = AttributeTypeofTargetsSql;
        attributeCmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        attributeCmd.Parameters.AddWithValue("@reflectionTypeRef", nameof(EdgeKind.ReflectionTypeRef));
        using var attributeReader = attributeCmd.ExecuteReader();
        while (attributeReader.Read())
            facts.AttributeTypeofTargets.Add(attributeReader.GetString(0));
        return facts;
    }

    private Dictionary<string, List<string>> FetchAssemblyScanOwners(string snapshotId)
    {
        var (prefixStart, prefixEnd) = AssemblyScanPrefixRange();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = AssemblyScanOwnersSql();
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        cmd.Parameters.AddWithValue("@prefixStart", prefixStart);
        cmd.Parameters.AddWithValue("@prefixEnd", prefixEnd);
        var byAssembly = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var source = reader.GetString(0);
            var target = reader.GetString(1);
            if (!target.StartsWith(GraphNodeIds.AssemblyScanConventionPrefix, StringComparison.Ordinal))
                continue;
            var displayName = target[GraphNodeIds.AssemblyScanConventionPrefix.Length..];
            var comma = displayName.IndexOf(',', StringComparison.Ordinal);
            var assemblySimpleName = (comma >= 0 ? displayName[..comma] : displayName).Trim();
            if (assemblySimpleName.Length == 0)
                continue;
            if (!byAssembly.TryGetValue(assemblySimpleName, out var owners))
            {
                owners = new HashSet<string>(StringComparer.Ordinal);
                byAssembly[assemblySimpleName] = owners;
            }
            owners.Add(source);
        }

        return byAssembly.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.OrderBy(static id => id, StringComparer.Ordinal).ToList(),
            StringComparer.Ordinal);
    }

    private static (string AssemblyName, List<string> Owners)? FindUnmodeledScan(
        List<CandidateFacts> copies,
        Dictionary<string, CandidateFacts> factsById,
        Dictionary<string, List<string>>? assemblyScanOwners)
    {
        foreach (var copy in copies)
            if (IsInUnmodeledScanScope(copy, factsById, assemblyScanOwners, out var owners))
                return (copy.AssemblyName, owners);
        return null;
    }

    private static bool IsInUnmodeledScanScope(
        CandidateFacts cand,
        Dictionary<string, CandidateFacts> factsById,
        Dictionary<string, List<string>>? assemblyScanOwners,
        out List<string> owners)
    {
        owners = [];
        if (assemblyScanOwners is null ||
            !assemblyScanOwners.TryGetValue(cand.AssemblyName, out var found) ||
            found.Count == 0)
            return false;

        if (cand.Kind == nameof(IndexedSymbolKind.Type))
        {
            if (!IsAssemblyScanCandidateType(cand))
                return false;
            owners = found;
            return true;
        }

        if (PublicSurface.IsInstanceConstructor(cand.Kind, cand.Row.DocCommentId))
        {
            var enclosing = SymbolId.DeriveContainingTypeSymbolId(cand.SymbolId);
            if (enclosing != null &&
                factsById.TryGetValue(enclosing, out var enclosingFacts) &&
                IsAssemblyScanCandidateType(enclosingFacts))
            {
                owners = found;
                return true;
            }
        }

        return false;
    }

    private static bool IsAssemblyScanCandidateType(CandidateFacts typeFacts)
    {
        if (typeFacts.Kind != nameof(IndexedSymbolKind.Type))
            return false;
        var typeKind = SymbolMetadata.GetString(typeFacts.Metadata, SymbolMetadataKeys.TypeKind);
        if (typeKind is not ("Class" or "Delegate"))
            return false;
        return !SymbolMetadata.IsTrue(typeFacts.Metadata, SymbolMetadataKeys.IsAbstract) &&
               !SymbolMetadata.IsTrue(typeFacts.Metadata, SymbolMetadataKeys.IsStatic);
    }

    private static DeadCandidateUncertainty MakeAssemblyScanUncertainty(string candidateSymbolId, string assemblyName, List<string> scanOwners)
    {
        var symbolIds = new HashSet<string>(scanOwners, StringComparer.Ordinal) { candidateSymbolId }
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToList();
        return new DeadCandidateUncertainty(
            symbolIds,
            "binding_incompleteness",
            $"An unmodeled dependency injection assembly scan of {assemblyName} may register this type. The index cannot resolve its registrations.");
    }

    private List<BindingIncompletenessRecord> FetchBindingIncompleteness(string snapshotId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT project_name, document_path, reason, occurrence_count, extractor_version FROM binding_incompleteness WHERE snapshot_id = @snapshotId;";
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        var list = new List<BindingIncompletenessRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var doc = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (doc != null && doc.Length == 0) doc = null;
            // stored document_path may be empty string for project-level rows (binding store uses "" for null)
            // Normalize empty to null for consistency
            list.Add(new BindingIncompletenessRecord(reader.GetString(0), doc, reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
        }
        return list;
    }

    private static HashSet<string> BuildUnobservableByDocument(List<BindingIncompletenessRecord> records)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in records)
        {
            if (r.DocumentPath == null) continue;
            if (BindingIncompletenessReason.UnobservableReasons.Contains(r.Reason))
                set.Add(r.DocumentPath);
        }
        return set;
    }

    private static HashSet<string> BuildUnobservableProjects(List<BindingIncompletenessRecord> records, ProjectFacts projectFacts)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in records)
            if (r.DocumentPath == null && BindingIncompletenessReason.UnobservableReasons.Contains(r.Reason))
                set.Add(projectFacts.ToAssemblyName(r.ProjectName));
        return set;
    }

    private static bool OverlapsBindingIncompleteness(List<string> docPaths, string assemblyName, HashSet<string> byDoc, HashSet<string> byProject)
    {
        foreach (var dp in docPaths)
            if (byDoc.Contains(dp))
                return true;
        if (byProject.Contains(assemblyName))
            return true;
        return false;
    }

    // INDEXED BY: the statistics that ANALYZE writes with analysis_limit rate kind as not
    // selective, and without statistics SQLite prefers the covering ux_edges_relation. Both read
    // every edge of the snapshot. The seek by kind is about 90 times faster on Lurp.slnx (P06).
    internal const string ContainsChildrenSql = "SELECT source_symbol_id, target_symbol_id FROM edges INDEXED BY idx_edges_snapshot_kind WHERE snapshot_id = @snapshotId AND kind = @kind;";

    private void FetchContainsChildren(string snapshotId, Dictionary<string, List<string>> result)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = ContainsChildrenSql;
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        cmd.Parameters.AddWithValue("@kind", nameof(EdgeKind.Contains));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var source = reader.GetString(0);
            var target = reader.GetString(1);
            if (!result.TryGetValue(source, out var children))
            {
                children = [];
                result[source] = children;
            }
            children.Add(target);
        }
    }

    private Dictionary<string, List<EdgeRecord>> FetchIncomingEdgesBatched(string snapshotId, List<string> symbolIds, IReadOnlyList<string> edgeKinds)
    {
        var result = new Dictionary<string, List<EdgeRecord>>(StringComparer.Ordinal);
        if (symbolIds.Count == 0) return result;
        // edge_id is selected so each target's list can be ordered by it in C#.
        // Order still matters: GetStrongestWeak resolves equal-rank ties by first occurrence.
        var byTarget = new Dictionary<string, List<(long EdgeId, EdgeRecord Record)>>(StringComparer.Ordinal);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = IncomingEdgesSql(edgeKinds);
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(cmd, "@symbolIds", symbolIds);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var edgeId = reader.GetInt64(0);
            var rec = new EdgeRecord
            {
                SourceSymbolId = reader.GetString(1),
                TargetSymbolId = reader.GetString(2),
                Kind = reader.GetString(3),
                Provenance = reader.IsDBNull(4) ? string.Empty : reader.GetString(4)
            };
            if (!byTarget.TryGetValue(rec.TargetSymbolId, out var lst))
            {
                lst = [];
                byTarget[rec.TargetSymbolId] = lst;
            }
            lst.Add((edgeId, rec));
        }
        foreach (var (target, list) in byTarget)
        {
            list.Sort(static (a, b) => a.EdgeId.CompareTo(b.EdgeId));
            result[target] = [.. list.Select(static entry => entry.Record)];
        }
        return result;
    }

    private Dictionary<string, DeclInfo> FetchDeclarationInfo(string snapshotId, List<string> symbolIds,
        out Dictionary<string, HashSet<string>> coDeclaredPeers)
    {
        coDeclaredPeers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var result = new Dictionary<string, DeclInfo>(StringComparer.Ordinal);
        if (symbolIds.Count == 0) return result;
        // document_version_id -> relative_path, filled once per distinct document by the document
        // query below. Content and line_starts are not read here (see FetchLocations).
        var documentPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        // Declarations only, driven from the symbol ids. CROSS JOIN pins declarations as the
        // outer table so that with no sqlite_stat1 rows the planner cannot start from
        // snapshot_declarations and probe the IN list once per link row.
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = DeclarationSql();
        cmd.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(cmd, "@symbolIds", symbolIds);

        var perSymbol = new Dictionary<string, List<(string DocVersionId, int? FullStart, int? FullEnd, int IsGenerated)>>(StringComparer.Ordinal);
        var pendingDocIds = new List<string>();
        var pendingDocIdSet = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var sid = reader.GetString(0);
                var docVersionId = reader.GetString(1);
                var fs = reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2);
                var fe = reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3);
                var isGen = reader.GetInt32(4);
                if (pendingDocIdSet.Add(docVersionId))
                    pendingDocIds.Add(docVersionId);
                if (!perSymbol.TryGetValue(sid, out var lst))
                {
                    lst = [];
                    perSymbol[sid] = lst;
                }
                lst.Add((docVersionId, fs, fe, isGen));
            }
        }

        // Match physical spans and symbol identity within the document. Distinct symbols can
        // share a span, such as synthesized declarations or members of a field declaration.
        var declarationsBySpan = new Dictionary<(string DocumentVersionId, int Start, int End, string DocId),
            (string First, List<string>? Shared)>();
        foreach (var (symbolId, rows) in perSymbol)
        {
            var docId = SymbolId.DocCommentIdOf(symbolId);
            foreach (var row in rows)
            {
                if (row.FullStart is not { } start || row.FullEnd is not { } end)
                    continue;
                var key = (row.DocVersionId, start, end, docId);
                if (!declarationsBySpan.TryGetValue(key, out var group))
                    declarationsBySpan[key] = (symbolId, null);
                else if (group.First != symbolId)
                {
                    if (group.Shared == null)
                    {
                        group.Shared = [group.First];
                        declarationsBySpan[key] = group;
                    }
                    group.Shared.Add(symbolId);
                }
            }
        }

        foreach (var (_, shared) in declarationsBySpan.Values)
        {
            if (shared == null)
                continue;
            foreach (var symbolId in shared)
            {
                if (!coDeclaredPeers.TryGetValue(symbolId, out var peers))
                    coDeclaredPeers[symbolId] = peers = new HashSet<string>(StringComparer.Ordinal);
                peers.UnionWith(shared);
                peers.Remove(symbolId);
            }
        }

        // Paths load once per distinct document_version_id, not once per declaration row.
        if (pendingDocIds.Count > 0)
        {
            using var docCmd = _connection.CreateCommand();
            docCmd.CommandText = """
                SELECT dv.document_version_id, doc.relative_path
                FROM document_versions dv
                JOIN documents doc ON doc.document_id = dv.document_id
                WHERE dv.document_version_id IN (SELECT value FROM json_each(@documentVersionIds));
                """;
            SqlIdList.Bind(docCmd, "@documentVersionIds", pendingDocIds);
            using var docReader = docCmd.ExecuteReader();
            while (docReader.Read())
                documentPaths[docReader.GetString(0)] = docReader.GetString(1);
        }

        foreach (var kv in perSymbol)
        {
            var sid = kv.Key;
            var rows = kv.Value;
            // The old query only returned rows that joined document_versions/documents;
            // keep rows without document data out of locations while still counting them
            // (the old separate COUNT(*) query had no such join either).
            var locatedRows = new List<LocatedDeclaration>();
            foreach (var r in rows)
            {
                if (documentPaths.TryGetValue(r.DocVersionId, out var docPath))
                    locatedRows.Add(new LocatedDeclaration(docPath, r.DocVersionId, r.FullStart, r.FullEnd, r.IsGenerated == 1));
            }

            // Same order as the old ORDER BY d.symbol_id, doc.relative_path, d.full_start:
            // ordinal path (SQLite BINARY), NULL full_start first.
            locatedRows.Sort(static (a, b) =>
            {
                var byPath = string.CompareOrdinal(a.DocPath, b.DocPath);
                if (byPath != 0)
                    return byPath;
                var byStart = Comparer<int?>.Default.Compare(a.FullStart, b.FullStart);
                return byStart != 0 ? byStart : Comparer<int?>.Default.Compare(a.FullEnd, b.FullEnd);
            });

            var isGeneratedOverall = locatedRows.Count > 0 && locatedRows.All(static r => r.IsGenerated);
            var declCount = locatedRows.Count > 0 ? rows.Count : 0;
            var docPaths = new List<string>();
            foreach (var r in locatedRows)
            {
                if (!docPaths.Contains(r.DocPath, StringComparer.Ordinal)) docPaths.Add(r.DocPath);
            }
            result[sid] = new DeclInfo { IsGenerated = isGeneratedOverall, LocatedRows = locatedRows, DeclarationCount = declCount, DocumentPaths = docPaths };
        }

        // Ensure symbols with no declarations (should not happen for snapshot_symbols but could for synthetic) still have entry
        foreach (var sid in symbolIds)
        {
            if (!result.ContainsKey(sid))
                result[sid] = DeclInfo.Empty();
        }
        return result;
    }

    /// <summary>
    ///     Maps the located declarations of the page's candidates to line and column locations.
    ///     Content and line_starts load once per distinct document of the page, and only here.
    /// </summary>
    private Dictionary<string, List<DeclarationLocation>> FetchLocations(List<EvaluatedCandidate> pageItems)
    {
        var documentVersionIds = pageItems
            .SelectMany(static item => item.Declarations.LocatedRows)
            .Select(static row => row.DocVersionId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var documents = DocumentLineData.Load(_connection, documentVersionIds);

        var result = new Dictionary<string, List<DeclarationLocation>>(StringComparer.Ordinal);
        foreach (var item in pageItems)
        {
            var locations = new List<DeclarationLocation>();
            foreach (var row in item.Declarations.LocatedRows)
            {
                var document = documents[row.DocVersionId];
                var location = SourceLineMap.MapDeclaration(
                    row.DocPath, row.FullStart, row.FullEnd, document.LineStarts, document.Content, row.IsGenerated,
                    row.DocVersionId, item.Candidate.SymbolId);
                if (location != null)
                    locations.Add(location);
            }
            result[item.Candidate.SymbolId] = locations;
        }

        return result;
    }

    private static CandidateFacts BuildFacts(CandidateRow row, ProjectFacts projectFacts)
    {
        // One metadata parse per candidate row (R5.1). A row that does not parse still fails
        // loudly and names the offending symbol (SymbolMetadata.Parse).
        var metadata = SymbolMetadata.Parse(row.MetadataJson, row.SymbolId);
        var accessorKind = SymbolMetadata.GetString(metadata, SymbolMetadataKeys.AccessorKind);
        var associatedSymbol = SymbolMetadata.GetString(metadata, SymbolMetadataKeys.AssociatedSymbol);
        var assemblyName = MetadataReferenceIdentity.SimpleName(row.AssemblyIdentity);
        return new CandidateFacts(
            row,
            metadata,
            SymbolMetadata.GetString(metadata, SymbolMetadataKeys.Accessibility),
            SymbolMetadata.GetString(metadata, SymbolMetadataKeys.EffectiveAccessibility),
            assemblyName,
            projectFacts.IsTestProject(assemblyName),
            SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.IsExtensionBlock),
            SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.IsStaticConstructor),
            SymbolMetadata.IsImplicitlyDeclared(metadata),
            SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.ImplementsExternalMember),
            accessorKind,
            accessorKind != null && associatedSymbol != null
                ? SymbolId.Compose(associatedSymbol, row.AssemblyIdentity)
                : null,
            SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.ContainsEntryPoint),
            SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.IsEntryPoint));
    }

    /// <summary>
    ///     The symbols inside a Type candidate's subtree: the type itself, its members and the
    ///     members of its nested types (through the type-to-nested-type Contains edges). Members
    ///     are found by their derived containing type because a nested type's doc-comment id
    ///     alone cannot tell a namespace from nesting (B25).
    /// </summary>
    private static TypeSubtree CollectSubtree(
        string typeSymbolId,
        Dictionary<string, List<string>> membersByContainingType,
        Dictionary<string, List<string>> containsChildren)
    {
        var symbols = new HashSet<string>(StringComparer.Ordinal) { typeSymbolId };
        var descendants = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(typeSymbolId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (membersByContainingType.TryGetValue(current, out var members))
            {
                foreach (var member in members)
                    if (symbols.Add(member))
                        descendants.Add(member);
            }
            if (containsChildren.TryGetValue(current, out var nested))
            {
                foreach (var child in nested)
                {
                    if (symbols.Add(child))
                    {
                        descendants.Add(child);
                        queue.Enqueue(child);
                    }
                }
            }
        }
        descendants.Sort(StringComparer.Ordinal);
        return new TypeSubtree(symbols, descendants);
    }

    /// <summary>
    ///     D49 / D145: the set of edge sources that count as "self" for a candidate and therefore
    ///     never keep it alive (for own edges, accessor-inherited edges, descendant-inherited
    ///     edges and type-use edges alike).
    /// </summary>
    private static HashSet<string> BuildSelfSources(
        CandidateFacts cand,
        Dictionary<string, TypeSubtree> subtreeByType,
        Dictionary<string, List<string>> accessorsByAssociatedSymbol)
    {
        if (cand.Kind == nameof(IndexedSymbolKind.Type) &&
            subtreeByType.TryGetValue(cand.SymbolId, out var subtree))
            return subtree.Symbols;

        var self = new HashSet<string>(StringComparer.Ordinal) { cand.SymbolId };
        if (cand.Kind is nameof(IndexedSymbolKind.Property) or nameof(IndexedSymbolKind.Event) &&
            accessorsByAssociatedSymbol.TryGetValue(cand.SymbolId, out var ownAccessors))
        {
            foreach (var accessorId in ownAccessors)
                self.Add(accessorId);
        }

        if (cand.AssociatedSymbolId != null)
        {
            self.Add(cand.AssociatedSymbolId);
            if (accessorsByAssociatedSymbol.TryGetValue(cand.AssociatedSymbolId, out var siblingAccessors))
            {
                foreach (var siblingId in siblingAccessors)
                    self.Add(siblingId);
            }
        }

        return self;
    }

    private static bool InheritsDispatch(string accessorKind, EdgeRecord edge,
        Dictionary<string, HashSet<string>> dispatchSourceAccessorKinds)
    {
        return edge.Kind == nameof(EdgeKind.MayDispatchTo) &&
               dispatchSourceAccessorKinds.TryGetValue(edge.SourceSymbolId, out var sourceKinds) &&
               sourceKinds.Contains(accessorKind);
    }

    private Dictionary<string, HashSet<string>> FetchDispatchSourceAccessorKinds(
        string snapshotId,
        IEnumerable<CandidateFacts> facts,
        Dictionary<string, List<EdgeRecord>> incomingByTarget)
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            if (fact.AccessorKind == null || fact.AssociatedSymbolId == null ||
                !incomingByTarget.TryGetValue(fact.AssociatedSymbolId, out var edges))
                continue;
            foreach (var edge in edges)
                if (edge.Kind == nameof(EdgeKind.MayDispatchTo))
                    sources.Add(edge.SourceSymbolId);
        }

        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (sources.Count == 0)
            return result;

        var accessors = new DeclarationReadStore(_connection).GetAccessorsBySymbol(snapshotId, sources);
        foreach (var (sourceId, list) in accessors)
            result[sourceId] = list.Select(static accessor => accessor.AccessorKind).ToHashSet(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    ///     The effective incoming LIVE list for a candidate: its own live edges plus the edges
    ///     it inherits under design decision 1 (an accessor from its property or event by role;
    ///     a type from its descendants and from the type-use edges that enter it from outside its
    ///     subtree). Every edge whose source is in <see cref="BuildSelfSources" /> is dropped
    ///     for all three lists (D49, D145). The ladder and the summary run on this list (R5.7).
    /// </summary>
    private static List<EdgeRecord> BuildEffectiveIncoming(
        CandidateFacts cand,
        Dictionary<string, List<EdgeRecord>> incomingByTarget,
        Dictionary<string, List<EdgeRecord>> typeUseByTarget,
        Dictionary<string, TypeSubtree> subtreeByType,
        Dictionary<string, List<string>> accessorsByAssociatedSymbol,
        Dictionary<string, HashSet<string>> dispatchSourceAccessorKinds)
    {
        var selfSources = BuildSelfSources(cand, subtreeByType, accessorsByAssociatedSymbol);

        // D13 / D49 / D145: an edge from the candidate's self set is a fact in the store,
        // but it never makes the candidate live.
        var effective = new List<EdgeRecord>();
        if (incomingByTarget.TryGetValue(cand.SymbolId, out var own))
        {
            foreach (var edge in own)
                if (!selfSources.Contains(edge.SourceSymbolId))
                    effective.Add(edge);
        }

        // B24: an accessor inherits its property's or event's edges by role.
        if (cand.AccessorKind != null && cand.AssociatedSymbolId != null)
        {
            if (incomingByTarget.TryGetValue(cand.AssociatedSymbolId, out var associated))
            {
                foreach (var edge in associated)
                    if (!selfSources.Contains(edge.SourceSymbolId) &&
                        (AccessorEdges.Inherits(cand.AccessorKind, edge.Kind) ||
                         InheritsDispatch(cand.AccessorKind, edge, dispatchSourceAccessorKinds)))
                        effective.Add(edge);
            }
        }

        // B25: a type inherits its descendants' live edges and the type-use edges that enter it
        // from outside its own subtree. Self edges are never inherited.
        if (cand.Kind == nameof(IndexedSymbolKind.Type) && subtreeByType.TryGetValue(cand.SymbolId, out var subtree))
        {
            foreach (var descendant in subtree.Descendants)
            {
                if (!incomingByTarget.TryGetValue(descendant, out var descendantEdges)) continue;
                foreach (var edge in descendantEdges)
                    if (!selfSources.Contains(edge.SourceSymbolId))
                        effective.Add(edge);
            }

            if (typeUseByTarget.TryGetValue(cand.SymbolId, out var typeUse))
            {
                foreach (var edge in typeUse)
                    if (!selfSources.Contains(edge.SourceSymbolId))
                        effective.Add(edge);
            }
        }

        return effective;
    }

    /// <summary>
    ///     True when this candidate is the compilation's own process entry point: an entry-point
    ///     method (an explicit <c>static void Main</c> or the compiler-synthesized
    ///     top-level-statements form) tagged via <c>SymbolMetadataKeys.IsEntryPoint</c>, or the
    ///     type that contains it, tagged via <c>SymbolMetadataKeys.ContainsEntryPoint</c> (F13).
    ///     Nothing in-repo ever calls the entry point — the runtime launcher does — so it would
    ///     otherwise land in the terminal no-incoming-edges branch below and read as proved_dead.
    /// </summary>
    private static bool IsProcessEntryPoint(CandidateFacts cand)
    {
        if (cand.Kind == nameof(IndexedSymbolKind.Method))
            return cand.IsEntryPointMethod;
        if (cand.Kind == nameof(IndexedSymbolKind.Type))
            return cand.ContainsEntryPoint;
        return false;
    }

    private static bool IsEfConventionMember(CandidateFacts cand, ConventionFacts conventions)
    {
        if (conventions.EfSources.Contains(cand.SymbolId))
            return true;

        var isPropertyAccessor = cand.AccessorKind is "get" or "set" or "init";
        var isInstanceConstructor = PublicSurface.IsInstanceConstructor(cand.Kind, cand.Row.DocCommentId);
        if (cand.Kind is not (nameof(IndexedSymbolKind.Property) or nameof(IndexedSymbolKind.Field)) &&
            !isPropertyAccessor && !isInstanceConstructor)
            return false;

        var memberId = isPropertyAccessor ? cand.AssociatedSymbolId ?? cand.SymbolId : cand.SymbolId;
        return SymbolId.DeriveContainingTypeSymbolId(memberId) is { } enclosing &&
               (isInstanceConstructor
                   ? conventions.EfDirectTargets.Contains(enclosing) || conventions.EfSources.Contains(enclosing)
                   : conventions.EfMemberTypes.Contains(enclosing));
    }

    private static bool IsFrameworkConvention(CandidateFacts cand, ConventionFacts conventions)
    {
        if (conventions.FrameworkActivatedTypes.Contains(cand.SymbolId) ||
            conventions.UnmodeledMediatRTypes.Contains(cand.SymbolId))
            return true;

        var memberId = cand.AssociatedSymbolId ?? cand.SymbolId;
        if (SymbolId.DeriveContainingTypeSymbolId(memberId) is not { } enclosing)
            return false;

        var isConstructor = PublicSurface.IsInstanceConstructor(cand.Kind, cand.Row.DocCommentId);
        if (isConstructor &&
            (conventions.FrameworkActivatedTypes.Contains(enclosing) || conventions.UnmodeledMediatRTypes.Contains(enclosing)))
            return true;

        return conventions.OptionsTypes.Contains(enclosing) &&
               (isConstructor || cand.AccessorKind is "get" or "set" or "init" ||
                cand.Kind is nameof(IndexedSymbolKind.Property) or nameof(IndexedSymbolKind.Field));
    }

    /// <summary>
    ///     An instance field, an instance property (not an indexer) or its getter of a record. The
    ///     compiler reads them in the members that it synthesizes for the record (Equals, GetHashCode,
    ///     PrintMembers, Deconstruct, the copy constructor), and the index has no edge for these reads.
    ///     The verdict is not inherited by the record type: a record that nothing uses stays dead.
    /// </summary>
    private static bool IsRecordDataMember(CandidateFacts cand, Dictionary<string, CandidateFacts> factsById)
    {
        if (cand.AccessorKind != "get" &&
            cand.Kind is not (nameof(IndexedSymbolKind.Property) or nameof(IndexedSymbolKind.Field)))
            return false;

        return SymbolId.WithoutFileLocalSuffix(cand.Row.DocCommentId) is not [.., ')'] &&
               !SymbolMetadata.IsTrue(cand.Metadata, SymbolMetadataKeys.IsStatic) &&
               SymbolId.DeriveContainingTypeSymbolId(cand.SymbolId) is { } enclosing &&
               factsById.TryGetValue(enclosing, out var type) &&
               SymbolMetadata.IsTrue(type.Metadata, SymbolMetadataKeys.IsRecord);
    }

    /// <summary>
    ///     B34: the convention verdict for a candidate that inherits it from another symbol. An
    ///     accessor inherits its associated property's or event's verdict; a type inherits the
    ///     first convention verdict among its descendants in ordinal member order. Returns the
    ///     reason and the symbol id supporting the verdict.
    /// </summary>
    private static bool TryInheritedConvention(
        CandidateFacts cand,
        Dictionary<string, CandidateFacts> factsById,
        Dictionary<string, TypeSubtree> subtreeByType,
        ConventionFacts conventions,
        out string reason,
        out string symbolId)
    {
        if (cand.AssociatedSymbolId != null)
        {
            if (factsById.TryGetValue(cand.AssociatedSymbolId, out var associated) &&
                TryConvention(associated, conventions, out reason, cand.AccessorKind))
            {
                symbolId = cand.AssociatedSymbolId;
                return true;
            }
        }

        if (cand.Kind == nameof(IndexedSymbolKind.Type) &&
            subtreeByType.TryGetValue(cand.SymbolId, out var subtree))
        {
            foreach (var memberId in subtree.Descendants)
            {
                if (factsById.TryGetValue(memberId, out var member) &&
                    TryConvention(member, conventions, out reason))
                {
                    symbolId = memberId;
                    return true;
                }
            }
        }

        reason = string.Empty;
        symbolId = string.Empty;
        return false;
    }

    private static CandidateVerdict? GetConventionVerdict(
        List<CandidateFacts> copies,
        Dictionary<string, CandidateFacts> factsById,
        Dictionary<string, TypeSubtree> subtreeByType,
        ConventionFacts conventions) =>
        copies
            .Select(copy => GetOwnConventionVerdict(copy, factsById, subtreeByType, conventions))
            .FirstOrDefault(static verdict => verdict is not null);

    /// <summary>
    ///     Step (10): check the candidate's own convention first, then the inherited convention (B34),
    ///     then the record data member rule and the rules for members that the runtime calls. A type
    ///     does not inherit the verdicts of these last rules.
    /// </summary>
    private static CandidateVerdict? GetOwnConventionVerdict(
        CandidateFacts cand,
        Dictionary<string, CandidateFacts> factsById,
        Dictionary<string, TypeSubtree> subtreeByType,
        ConventionFacts conventions)
    {
        var symbolId = cand.SymbolId;
        if (TryConvention(cand, conventions, out var reason) ||
            TryInheritedConvention(cand, factsById, subtreeByType, conventions, out reason, out symbolId))
            return new CandidateVerdict(DeadCandidateStatus.UncertainDead, reason, [MakeConventionUncertainty(reason, symbolId)]);

        if (IsRecordDataMember(cand, factsById))
            return new CandidateVerdict(DeadCandidateStatus.UncertainDead, DeadCandidateReason.FrameworkConvention, [MakeRecordMemberUncertainty(cand.SymbolId)]);

        if (SymbolMetadata.IsTrue(cand.Metadata, SymbolMetadataKeys.IsDestructor))
            return new CandidateVerdict(DeadCandidateStatus.UncertainDead, DeadCandidateReason.RuntimeFinalizer, [MakeFinalizerUncertainty(cand.SymbolId)]);

        if (IsDeserializationConstructor(cand, factsById))
            return new CandidateVerdict(DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention, [MakeDeserializationConstructorUncertainty(cand.SymbolId)]);

        if (conventions.SerializationConstructorTargets.Contains(cand.SymbolId))
            return new CandidateVerdict(DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention, [MakeSerializationConventionUncertainty(cand.SymbolId)]);

        if (IsAttributeTypeofConstructor(cand, conventions))
            return new CandidateVerdict(DeadCandidateStatus.UncertainDead, DeadCandidateReason.FrameworkConvention, [MakeAttributeTypeofConstructorUncertainty(cand.SymbolId)]);

        return null;
    }

    private static bool IsDeserializationConstructor(CandidateFacts cand, Dictionary<string, CandidateFacts> factsById) =>
        PublicSurface.IsInstanceConstructor(cand.Kind, cand.Row.DocCommentId) &&
        SymbolId.WithoutFileLocalSuffix(cand.Row.DocCommentId).EndsWith(DeserializationConstructorSuffix, StringComparison.Ordinal) &&
        SymbolId.DeriveContainingTypeSymbolId(cand.SymbolId) is { } enclosing &&
        factsById.TryGetValue(enclosing, out var type) &&
        SymbolMetadata.IsTrue(type.Metadata, SymbolMetadataKeys.ImplementsISerializable);

    private static bool IsAttributeTypeofConstructor(CandidateFacts cand, ConventionFacts conventions) =>
        PublicSurface.IsInstanceConstructor(cand.Kind, cand.Row.DocCommentId) &&
        SymbolId.WithoutFileLocalSuffix(cand.Row.DocCommentId).EndsWith(".#ctor", StringComparison.Ordinal) &&
        SymbolId.DeriveContainingTypeSymbolId(cand.SymbolId) is { } enclosing &&
        conventions.AttributeTypeofTargets.Contains(enclosing);

    private static bool TryConvention(
        CandidateFacts cand,
        ConventionFacts conventions,
        out string reason,
        string? accessorKind = null)
    {
        if (IsEfConventionMember(cand, conventions))
        {
            reason = DeadCandidateReason.EfConvention;
            return true;
        }

        if (cand.Kind is nameof(IndexedSymbolKind.Property) or nameof(IndexedSymbolKind.Field) or nameof(IndexedSymbolKind.Method) &&
            conventions.HasSerializationTarget(cand.SymbolId, accessorKind))
        {
            reason = DeadCandidateReason.SerializationConvention;
            return true;
        }

        if (IsFrameworkConvention(cand, conventions))
        {
            reason = DeadCandidateReason.FrameworkConvention;
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private static DeadCandidateIncomingSummary BuildIncomingSummary(List<EdgeRecord> incoming)
    {
        var prov = new Dictionary<string,int>(StringComparer.Ordinal);
        var kind = new Dictionary<string,int>(StringComparer.Ordinal);
        int strong = 0, weak = 0;
        foreach (var e in incoming)
        {
            var p = string.IsNullOrEmpty(e.Provenance) ? "unknown" : e.Provenance;
            prov[p] = prov.GetValueOrDefault(p) + 1;
            kind[e.Kind] = kind.GetValueOrDefault(e.Kind) + 1;
            if (StrongProvenance.Contains(e.Provenance ?? string.Empty)) strong++; else weak++;
        }
        return new DeadCandidateIncomingSummary(strong, weak, prov, kind);
    }

    private static EdgeRecord GetStrongestWeak(List<EdgeRecord> incoming)
    {
        EdgeRecord? best = null;
        var bestRank = -2;
        foreach (var e in incoming)
        {
            // Only consider weak provenance among LIVE kinds (already filtered)
            if (StrongProvenance.Contains(e.Provenance ?? string.Empty)) continue;
            var r = EdgeMerge.ProvenanceRank(e.Provenance ?? string.Empty);
            if (r > bestRank)
            {
                bestRank = r;
                best = e;
            }
        }
        // The caller enters the weak-only branch only for a candidate with at least
        // one incoming edge and no strong one, so a weak edge always sets best.
        return best!;
    }

    private static DeadCandidateUncertainty MakeBindingIncompletenessUncertainty(string symbolId, List<BindingIncompletenessRecord> all, ProjectFacts projectFacts, List<string> docPaths, string assemblyName)
    {
        // Find relevant binding records that overlap this candidate's docs. Restricted
        // to BindingIncompletenessReason.UnobservableReasons so the description names the reason that actually
        // triggered OverlapsBindingIncompleteness — otherwise a co-located but
        // non-triggering record (e.g. filtered_external, which never makes a
        // candidate unresolved) could win the reason pick and describe the wrong cause.
        // A binding record carries the Roslyn project name, the candidate carries the
        // assembly name, so the project-level comparison maps one to the other (B18).
        var relevant = all.Where(r => BindingIncompletenessReason.UnobservableReasons.Contains(r.Reason)
                                   && (r.DocumentPath != null && docPaths.Contains(r.DocumentPath, StringComparer.Ordinal)
                                   || r.DocumentPath == null && string.Equals(projectFacts.ToAssemblyName(r.ProjectName), assemblyName, StringComparison.Ordinal))).ToList();
        var byReason = relevant.GroupBy(r => r.Reason, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault();
        if (byReason != null)
        {
            var reason = byReason.Key;
            var count = byReason.Sum(r => r.Count);
            var projects = byReason.Select(r => r.ProjectName).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var scope = string.Join(", ", projects);
            var desc = BindingIncompletenessReason.Describe(reason, count, scope);
            return new DeadCandidateUncertainty([symbolId], "binding_incompleteness", desc);
        }
        return new DeadCandidateUncertainty([symbolId], "binding_incompleteness", "Binding incompleteness overlaps this symbol's document; relations may be missing.");
    }

    private static DeadCandidateUncertainty MakePublicSurfaceUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "public_surface", "Public/protected member with no internal incoming LIVE edge — verify no external caller or reflection consumer before removing.");
    }

    private static DeadCandidateUncertainty MakeGeneratedUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "generated_excluded", UncertaintyDescriptions.GeneratedDeadCandidate(symbolId));
    }

    private static DeadCandidateUncertainty MakeTestHarnessUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "test_harness", "Test-project symbol: a test framework may discover or call it by reflection, and no strong LIVE edge reaches it. Verify no production code depends on this member before removing.");
    }

    private static DeadCandidateUncertainty MakePossibleDispatchUncertainty(EdgeRecord edge)
    {
        return new DeadCandidateUncertainty([edge.SourceSymbolId, edge.TargetSymbolId], edge.Kind, UncertaintyDescriptions.DispatchCandidate(edge.TargetSymbolId, edge.Provenance));
    }

    private static DeadCandidateUncertainty MakeFrameworkConventionUncertainty(EdgeRecord edge)
    {
        return new DeadCandidateUncertainty([edge.SourceSymbolId, edge.TargetSymbolId], edge.Kind, UncertaintyDescriptions.FrameworkConvention(edge.Kind));
    }

    private static DeadCandidateUncertainty MakeNameCandidateUncertainty(EdgeRecord edge)
    {
        return new DeadCandidateUncertainty([edge.SourceSymbolId, edge.TargetSymbolId], edge.Kind, UncertaintyDescriptions.NameCandidate(edge.TargetSymbolId));
    }

    private static DeadCandidateUncertainty MakeRuntimeUnknownUncertainty(EdgeRecord edge)
    {
        var desc = $"Unmodeled construct: a '{edge.Kind}' edge carries 'runtime_unknown' provenance because the construct is listed in DeclaredBoundaries.Known as deliberately not fully modeled. The concrete type was resolved but the runtime activation/registration semantics are not captured. See DeclaredBoundaries.Known for the full, closed list of declared boundaries.";
        return new DeadCandidateUncertainty([edge.SourceSymbolId, edge.TargetSymbolId], edge.Kind, desc);
    }

    private static DeadCandidateUncertainty MakeEntryPointConventionUncertainty(string symbolId, bool isType)
    {
        var description = isType
            ? "Process entry point: this is the type that contains the compilation's Main method (explicit or the compiler-synthesized top-level-statements form), invoked by the runtime launcher rather than from within the indexed call graph. It has no incoming edge by definition; that is not evidence of dead code."
            : "Process entry point: this is the compilation's Main method (explicit or the compiler-synthesized top-level-statements form), invoked by the runtime launcher rather than from within the indexed call graph. It has no incoming edge by definition; that is not evidence of dead code.";
        return new DeadCandidateUncertainty([symbolId], "entry_point_convention", description);
    }

    private static DeadCandidateUncertainty MakeExternalInterfaceImplementationUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "external_interface_implementation", "Implements an interface member or overrides a member declared outside the indexed snapshot. Calls through that member can come from outside the index.");
    }

    private static DeadCandidateUncertainty MakeEfConventionUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "ef_convention", "EF Core can discover mapping sources, fields, properties and accessors by convention. It can also invoke instance constructors of mapped entities and EF mapping source types. The index does not track all of these uses. See DeclaredBoundaries.ef_convention.", "ef_convention");
    }

    private static DeadCandidateUncertainty MakeSerializationConventionUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "serialization_convention", "A serializer may use this member by reflection: a serializer call or an ASP.NET Core request or response in the solution binds its type, or an explicit serialization contract, constructor attribute, or callback attribute names it.");
    }

    private static DeadCandidateUncertainty MakeConventionUncertainty(string reason, string symbolId)
    {
        return reason switch
        {
            DeadCandidateReason.EfConvention => MakeEfConventionUncertainty(symbolId),
            DeadCandidateReason.SerializationConvention => MakeSerializationConventionUncertainty(symbolId),
            _ => new DeadCandidateUncertainty([symbolId], "framework_convention",
                "A framework may use this symbol through runtime activation or options binding.")
        };
    }

    private static DeadCandidateUncertainty MakeRecordMemberUncertainty(string symbolId)
    {
        return new DeadCandidateUncertainty([symbolId], "framework_convention", "The compiler reads this member in the members that it synthesizes for a record (Equals, GetHashCode, ToString, Deconstruct, copy constructor). The index has no edge for these reads.");
    }

    private static DeadCandidateUncertainty MakeFinalizerUncertainty(string symbolId) =>
        new([symbolId], "runtime_finalizer", "The garbage collector calls this finalizer when an instance is collected. No code calls it.");

    private static DeadCandidateUncertainty MakeDeserializationConstructorUncertainty(string symbolId) =>
        new([symbolId], "serialization_convention", "A formatter such as BinaryFormatter calls this constructor by reflection to deserialize an ISerializable type.");

    private static DeadCandidateUncertainty MakeAttributeTypeofConstructorUncertainty(string symbolId) =>
        new([symbolId], "framework_convention", "A framework reads this type from an attribute argument (typeof) and may create it through its parameterless constructor.");

    internal sealed record CandidateRow(string SymbolId, string Kind, string? Fqn, string? MetadataJson, string DocCommentId, string AssemblyIdentity);

    /// <summary>
    ///     One metadata parse per candidate row (R5.1). Every filter and ladder decision reads
    ///     these parsed fields instead of re-parsing <see cref="CandidateRow.MetadataJson" />.
    /// </summary>
    internal sealed record CandidateFacts(
        CandidateRow Row,
        JsonElement? Metadata,
        string? Accessibility,
        string? EffectiveAccessibility,
        string AssemblyName,
        bool IsTest,
        bool IsExtensionBlock,
        bool IsStaticConstructor,
        bool IsImplicitlyDeclared,
        bool ImplementsExternalMember,
        string? AccessorKind,
        string? AssociatedSymbolId,
        bool ContainsEntryPoint,
        bool IsEntryPointMethod)
    {
        public string SymbolId => Row.SymbolId;
        public string Kind => Row.Kind;
    }

    internal sealed record TypeSubtree(HashSet<string> Symbols, List<string> Descendants);

    /// <summary>
    ///     A declaration row whose document joins <c>documents</c>, in location order (ordinal
    ///     path, then full span with NULL first). It holds no content and no line_starts.
    /// </summary>
    internal sealed record LocatedDeclaration(string DocPath, string DocVersionId, int? FullStart, int? FullEnd, bool IsGenerated);

    /// <summary>
    ///     The declaration facts that classification reads. Locations are not among them: they are
    ///     built from <see cref="LocatedRows" /> for the delivered page only.
    /// </summary>
    internal sealed class DeclInfo
    {
        public bool IsGenerated { get; set; }
        public List<LocatedDeclaration> LocatedRows { get; set; } = [];
        public int DeclarationCount { get; set; }
        public List<string> DocumentPaths { get; set; } = [];

        public static DeclInfo Empty() => new() { IsGenerated = false, LocatedRows = [], DeclarationCount = 0, DocumentPaths = [] };
    }
}
