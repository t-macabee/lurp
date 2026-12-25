using System.Globalization;
using Lurp.Handlers;
using Lurp.Storage;

namespace Lurp.Workspace;

internal sealed record ContextLookup(
    string SnapshotId,
    string? SymbolArg,
    string? FileArg,
    int? LineNumber
);

internal sealed record ContextAssemblyOptions(
    ContextIntent Intent,
    int? Budget,
    int MaxHops,
    bool IncludeGenerated = false,
    string? Scope = null,
    IReadOnlyList<string>? AffectedProjects = null,
    bool IncludeCompletenessDetail = false,
    CapsuleDeliveryFormat DeliveryFormat = CapsuleDeliveryFormat.Indented,
    ContextAssemblyMode SectionMode = ContextAssemblyMode.Full,
    ContextSectionSet Sections = default,
    Func<ContextCapsule, int>? MeasureBytes = null
);

internal sealed class ContextAssembler
{
    internal static readonly string[] MappedSectionNames =
    [
        "contracts",
        "direct_callees",
        "direct_callers",
        "registered_implementations",
        "surrounding_source"
    ];

    internal static readonly string[] SectionNames =
    [
        "contracts",
        "direct_callees",
        "direct_callers",
        "registered_implementations",
        "relevant_tests",
        "surrounding_source"
    ];

    private static readonly Dictionary<string, string> InclusionReasons = new(StringComparer.Ordinal)
    {
        ["contracts"] = "Compiler-resolved contracts implemented or overridden by the anchor.",
        ["direct_callees"] = "Direct compiler-resolved calls, constructions, or accesses that can execute accessor code.",
        ["direct_callers"] = "Direct callers and framework entry points that can reach the anchor.",
        ["registered_implementations"] = "Persisted dispatch, registration, or handler targets relevant at runtime.",
        ["relevant_tests"] = "Persisted TestedBy evidence connected to the anchor or its upstream callers.",
        ["surrounding_source"] = "Declarations sharing the anchor's containing declaration."
    };

    private static readonly string[] PublicSurfaceFeederTiers =
    [
        "contracts",
        "direct_callers",
        "registered_implementations"
    ];

    private enum ExposureState
    {
        NotIndexed,
        Unknown,
        Hidden,
        Exposed
    }

    internal const string SourceTruncationMarkerLine = "// … source truncated by byte budget …";
    private const string SourceTruncationMarker = "\n" + SourceTruncationMarkerLine;

    private readonly HashSet<string> _changeSiteKeys = new(StringComparer.Ordinal);

    public IEdgeStore EdgeStore { get; init; } = null!;
    public IDeclarationStore DeclarationStore { get; init; } = null!;

    /// <summary>
    ///     Optional explicit completeness reader. When it is absent, snapshot
    ///     completeness is unavailable and no relation omission may be reported
    ///     as a proved "empty": every empty tier is marked "unresolved" instead,
    ///     because without the reader no absence can be observed.
    /// </summary>
    public IBindingIncompletenessStore? BindingIncompletenessStore { get; init; }

    /// <summary>
    ///     Optional reader for the persisted snapshot completeness (active
    ///     TFMs, skipped adapters, extractor version). Absent only in tests
    ///     that construct a capsule without a backing snapshot store.
    /// </summary>
    public SqliteIndexStore? SnapshotStore { get; init; }

    /// <summary>
    ///     Optional semantic-diff reader. When it is absent the capsule's top-level
    ///     <c>semantic_causes</c> stays empty.
    /// </summary>
    public ISemanticDiffStore? SemanticDiffStore { get; init; }

    public string SnapshotId { get; init; } = string.Empty;
    public SymbolId SymbolId { get; init; } = null!;
    public ContextIntent Intent { get; init; }
    public int Budget { get; init; }
    public required int MaxHops { get; init; }
    public bool IncludeGenerated { get; init; }
    public string? Scope { get; init; }
    public IReadOnlyList<string> AffectedProjects { get; init; } = [];
    public bool IncludeCompletenessDetail { get; init; }
    public ContextAssemblyMode SectionMode { get; init; } = ContextAssemblyMode.Full;
    public ContextSectionSet Sections { get; init; }
    public Func<ContextCapsule, int>? MeasureBytes { get; init; }

    private int MeasureCapsule(ContextCapsule capsule) =>
        MeasureBytes?.Invoke(capsule) ?? ContextCapsuleJson.Measure(capsule);

    internal sealed class SectionRequestState
    {
        public required string Section { get; init; }
        public required string AnchorId { get; init; }
        public required string Direction { get; init; }
        public required List<string> Relations { get; init; }
        public required bool IncludeDirect { get; init; }
        public required bool IncludePolymorphic { get; init; }
        public required string Evidence { get; init; }
        public required string? Scope { get; init; }
        public required bool ExcludeTests { get; init; }
        public required List<QueryRow> Rows { get; init; }
        public required List<int> QueryPositions { get; init; }
        public required bool Exact { get; init; }
        public required QueryEvidence EvidenceSource { get; init; }
        public required string Fingerprint { get; init; }
        public int ReachableCount { get; set; }
        public QueryEvidencePrepared Prepared { get; set; } = null!;
        public int ShownCount { get; set; }
    }

    internal sealed class SectionState
    {
        public required string Name { get; init; }
        public required List<SectionRequestState> Requests { get; init; }
        public bool ScanCapped => Requests.Exists(static request => !request.Exact);
    }

    private sealed class RelevantTestsState
    {
        public required List<CapsuleItem> Items { get; init; }
        public int ShownCount { get; set; }
    }

    private sealed record WalkState(List<ImpactPath> Incoming, List<ImpactPath> Outgoing, List<SemanticCauseJson> Causes,
        CapsuleTopology? Topology, List<TruncationEntry> Cuts);

    private sealed record FillResult(string Source, bool MetadataFits, bool Contended, List<FillList> Added, WalkState Walk);

    private sealed record FillList(string Name, SectionState? Section, RelevantTestsState Tests)
    {
        public int Total => Section?.Requests.Sum(static request => request.Rows.Count) ?? Tests.Items.Count;

        public int Shown => Section?.Requests.Sum(static request => request.ShownCount) ?? Tests.ShownCount;

        public void ShowNext()
        {
            if (Section is { } section)
                section.Requests.First(static request => request.ShownCount < request.Rows.Count).ShownCount++;
            else
                Tests.ShownCount++;
        }

        public void RemoveLast()
        {
            if (Section is { } section)
                section.Requests.Last(static request => request.ShownCount > 0).ShownCount--;
            else
                Tests.ShownCount--;
        }

        public void Clear()
        {
            Section?.Requests.ForEach(static request => request.ShownCount = 0);
            if (Section is null)
                Tests.ShownCount = 0;
        }
    }

    public ContextCapsule Assemble(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshotMetadata = SnapshotStore?.LoadSnapshotMetadata(SnapshotId);
        var context = new ContextTierContext(EdgeStore, DeclarationStore, SnapshotId, SymbolId, MaxHops, IncludeGenerated,
            snapshotMetadata is null ? null : ProjectFacts.FromRows(snapshotMetadata.Projects), cancellationToken);
        context.PrefetchSymbols([SymbolId.Value]);
        context.PrefetchDeclarationFacts([SymbolId.Value]);
        var anchor = BuildAnchor(context, snapshotMetadata?.ExtractorVersion ?? string.Empty);
        var capsule = new ContextCapsule(anchor)
        {
            Budget = Budget
        };

        var bindingIncompleteness = BindingIncompletenessStore?.GetBindingIncompleteness(SnapshotId) ?? [];
        var observation = BindingObservation.Create(anchor, SymbolId, BindingIncompletenessStore == null,
            bindingIncompleteness, snapshotMetadata?.Projects, cancellationToken);

        capsule.IncludeGeneratedFlag = IncludeGenerated;
        var includePaths = SectionMode == ContextAssemblyMode.Full
            || (SectionMode == ContextAssemblyMode.Selected && Sections.Paths);
        var computeTopology = SectionMode != ContextAssemblyMode.Selected || includePaths;
        var expandTests = SectionMode == ContextAssemblyMode.Full
            || (SectionMode == ContextAssemblyMode.Selected && Sections.RelevantTests);
        var countTests = expandTests || SectionMode == ContextAssemblyMode.Briefing;

        if (computeTopology)
        {
            var reachability = new ImpactReachability(context.TraversalGraph, EdgeStore, SnapshotId);
            var incoming = reachability.Trace(SymbolId.Value, ImpactDirection.Upstream, MaxHops, ImpactReachability.DefaultTraversalKinds, cancellationToken: cancellationToken);
            var outgoing = reachability.Trace(SymbolId.Value, ImpactDirection.Downstream, MaxHops, ImpactReachability.DefaultTraversalKinds, cancellationToken: cancellationToken);
            var incomingLeafPaths = incoming.WitnessLeafPaths();
            var outgoingLeafPaths = outgoing.WitnessLeafPaths();
            if (includePaths)
            {
                capsule.IncomingPaths.AddRange(incomingLeafPaths);
                capsule.OutgoingPaths.AddRange(outgoingLeafPaths);
                reachability.PopulateSites(
                    capsule.IncomingPaths.Concat(capsule.OutgoingPaths).SelectMany(static path => path.Hops));
            }

            var totalHops = incomingLeafPaths.Sum(static path => path.Hops.Count)
                            + outgoingLeafPaths.Sum(static path => path.Hops.Count);
            capsule.Topology = new CapsuleTopology(
                new CapsuleTopologyReference(
                    "see incoming_paths",
                    "see outgoing_paths",
                    incoming.Symbols.Count,
                    outgoing.Symbols.Count,
                    incomingLeafPaths.Count,
                    outgoingLeafPaths.Count,
                    totalHops));
        }

        var semanticCauses = SemanticDiffStore?.GetSemanticChangesForSymbol(SnapshotId, SymbolId.Value) ?? [];
        capsule.SemanticCauses.AddRange(semanticCauses.Select(SemanticCauseJson.From));

        var plans = BuildSectionPlans(context, snapshotMetadata, cancellationToken);
        var annotations = CapsuleAnnotationScope.Read(context);
        var detector = new UncertaintyDetector(context.TraversalGraph, SnapshotId, SymbolId, IncludeGenerated,
            snapshotMetadata, bindingIncompleteness, cancellationToken);

        var relevantTests = new RelevantTestsState { Items = [] };
        if (expandTests)
        {
            var testItems = MaterializeItems(context, context.Upstream.BuildTests());
            relevantTests = new RelevantTestsState { Items = testItems };
        }
        else if (countTests)
        {
            var eligibleTests = context.ListEligibleCandidates(context.Upstream.BuildTests());
            capsule.RelevantTestsTotal = eligibleTests.Count;
        }

        var lists = SectionMode == ContextAssemblyMode.Briefing
            ? new List<FillList>()
            : FillOrder(Intent, SymbolId.IsType)
                .Where(name => name == "relevant_tests" ? expandTests : plans.Exists(plan => plan.Name == name))
                .Select(name => new FillList(name, plans.Find(plan => plan.Name == name), relevantTests))
                .ToList();
        PrepareReachableRows(plans, relevantTests, context, SectionMode != ContextAssemblyMode.Briefing, expandTests, cancellationToken);

        var anchorSource = capsule.Anchor.Source;
        var anchorStartLine = anchor.Locations.Count > 0 ? anchor.Locations[0].StartLine : 1;
        var fullWalk = new WalkState(capsule.IncomingPaths.ToList(), capsule.OutgoingPaths.ToList(),
            capsule.SemanticCauses.ToList(), capsule.Topology, []);

        var canCutAnchor = MeasureBytes is null
            ? PageByteCap.JsonStringBytes(anchorSource) > Budget / 2
            : NumberedSourceBytes(anchorSource, anchorStartLine) > Budget / 2;
        var fill = MeasureBytes is null ? Fill(anchorSource, fullWalk) : FillText(anchorSource, fullWalk);
        var size = canCutAnchor && fill.Contended ? int.MaxValue : ApplyFinal(fill.Walk);
        if (canCutAnchor && (fill.Contended || size > Budget && (fill.Added.Count > 0 || (MeasureBytes is not null && SectionMode == ContextAssemblyMode.Briefing))))
        {
            if (MeasureBytes is null)
            {
                var cutFill = Fill(HalfBudgetSource(anchorSource), fullWalk with { Cuts = [new TruncationEntry("anchor", "summarized")] });
                var cutAddsNoRows = fill.Contended && fill.MetadataFits && cutFill.Added.Count <= fill.Added.Count;
                size = cutAddsNoRows ? Show(fill) : int.MaxValue;
                if (size > Budget)
                {
                    fill = cutFill;
                    size = Show(fill);
                }
            }
            else
            {
                var cutSource = HalfBudgetTextSource(anchorSource, anchorStartLine, Budget / 2);
                var cutFill = FillText(cutSource, fullWalk with
                {
                    Cuts = [new TruncationEntry("anchor", cutSource.Length == 0 ? "budget_exhausted" : "summarized")]
                });
                var cutAddsNoRows = fill.Contended && fill.MetadataFits && cutFill.Added.Count <= fill.Added.Count;
                size = cutAddsNoRows ? Show(fill) : int.MaxValue;
                if (size > Budget)
                {
                    fill = cutFill;
                    size = Show(fill);
                }
            }
        }
        while (size > Budget && fill.Added.Count > 0)
        {
            fill.Added[^1].RemoveLast();
            fill.Added.RemoveAt(fill.Added.Count - 1);
            size = ApplyFinal(fill.Walk);
        }
        FitCapsuleOnly(capsule, anchorSource, size, cancellationToken);

        return capsule;

        FillResult FillText(string source, WalkState walk)
        {
            capsule.Anchor.Source = source;
            lists.ForEach(static list => list.Clear());
            ApplyLists(walk);
            var emptySize = MeasureCapsule(capsule);
            if (emptySize > Budget)
            {
                CutWalkUntilFitsText(capsule, ref emptySize);
                if (emptySize > Budget && canCutAnchor && ReferenceEquals(source, anchorSource))
                    return new FillResult(source, false, true, [], walk);
                FitCapsuleOnly(capsule, anchorSource, emptySize, cancellationToken);
                walk = new WalkState(capsule.IncomingPaths.ToList(), capsule.OutgoingPaths.ToList(),
                    capsule.SemanticCauses.ToList(), capsule.Topology,
                    capsule.OmittedTiers.Where(static entry => IsBaseCategory(entry.Category)).ToList());
                ApplyLists(walk);
            }

            if (lists.Count == 0)
                return new FillResult(capsule.Anchor.Source, MeasureCapsule(capsule) <= Budget, false, [], walk);

            var added = new List<FillList>();
            var contended = FillListsText(added, walk);
            return new FillResult(capsule.Anchor.Source, true, contended, added, walk);

            bool FillListsText(List<FillList> accepted, WalkState currentWalk)
            {
                var anyContended = false;
                var open = lists.Where(static list => list.Total > 0).ToList();
                while (open.Count > 0)
                {
                    foreach (var list in open.ToList())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (list.Section?.Requests.First(static request => request.ShownCount < request.Rows.Count) is { } next
                            && next.ShownCount >= next.Prepared.AllowedRowCount)
                        {
                            open.Remove(list);
                            anyContended |= next.ShownCount >= next.ReachableCount;
                            continue;
                        }

                        if (open.Count == 1)
                        {
                            FillSingleListText(list, accepted, currentWalk, ref anyContended);
                            open.Remove(list);
                            continue;
                        }

                        list.ShowNext();
                        ApplyLists(currentWalk);
                        var measured = MeasureCapsule(capsule);
                        if (measured > Budget && HasCuttableWalk(currentWalk))
                        {
                            SummarizeTrialWalk(capsule);
                            measured = MeasureCapsule(capsule);
                        }
                        if (measured <= Budget)
                        {
                            accepted.Add(list);
                            if (list.Shown == list.Total)
                                open.Remove(list);
                            continue;
                        }
                        list.RemoveLast();
                        open.Remove(list);
                        anyContended = true;
                    }
                }
                return anyContended;
            }

            void FillSingleListText(FillList list, List<FillList> accepted, WalkState currentWalk, ref bool anyContended)
            {
                var maxAdditional = MaxAdditionalRows(list);
                if (maxAdditional <= 0)
                    return;
                var shownExtra = 0;
                int Measure(int count)
                {
                    while (shownExtra < count)
                    {
                        list.ShowNext();
                        shownExtra++;
                    }
                    while (shownExtra > count)
                    {
                        list.RemoveLast();
                        shownExtra--;
                    }
                    ApplyLists(currentWalk);
                    var measured = MeasureCapsule(capsule);
                    if (measured > Budget && HasCuttableWalk(currentWalk))
                    {
                        SummarizeTrialWalk(capsule);
                        measured = MeasureCapsule(capsule);
                    }
                    return measured;
                }
                var best = QueryPaging.LargestFittingCount(1, maxAdditional, Measure, Budget) ?? 0;
                while (shownExtra < best)
                {
                    list.ShowNext();
                    shownExtra++;
                }
                while (shownExtra > best)
                {
                    list.RemoveLast();
                    shownExtra--;
                }
                for (var index = 0; index < best; index++)
                    accepted.Add(list);
                if (best < maxAdditional)
                    anyContended = true;
            }
        }

        FillResult Fill(string source, WalkState walk)
        {
            capsule.Anchor.Source = source;
            lists.ForEach(static list => list.Clear());
            ApplyLists(walk);
            var emptySize = ContextCapsuleJson.Measure(capsule);
            var fixedBytes = emptySize - VariableBytes(capsule) - SerializedBytes(capsule.Anchor) - SerializedBytes(capsule.Topology);
            if (emptySize > Budget)
            {
                CutWalkUntilFits(capsule, ref emptySize);
                if (emptySize > Budget && canCutAnchor && ReferenceEquals(source, anchorSource)
                    && lists.Exists(static list => list.Total > 0))
                    return new FillResult(source, false, true, [], walk);
                FitCapsuleOnly(capsule, anchorSource, emptySize, cancellationToken);
                walk = new WalkState(capsule.IncomingPaths.ToList(), capsule.OutgoingPaths.ToList(),
                    capsule.SemanticCauses.ToList(), capsule.Topology,
                    capsule.OmittedTiers.Where(static entry => IsBaseCategory(entry.Category)).ToList());
                ApplyLists(walk);
            }
            fixedBytes += SerializedBytes(capsule.Anchor) + SerializedBytes(capsule.Topology);

            var ledger = new CapsuleFillLedger(capsule, fixedBytes, annotations.ConstraintScope(capsule),
                [.. _changeSiteKeys], IsExposed(context, SymbolId.Value) == ExposureState.Unknown);
            var reserveCuts = capsule.OmittedTiers
                .Where(static entry => entry.Category is "uncertainties" or "suggested_verification").ToList();
            var fullWalkBytes = WalkBytes(capsule);
            CutWalk(capsule);
            var cutWalkBytes = WalkBytes(capsule);
            var walkCuts = capsule.OmittedTiers.Where(static entry => IsBaseCategory(entry.Category)).ToList();
            var statusBytes = new Dictionary<(string Cuts, bool HasSurfaces, bool MissingFriendFacts), (long Full, long Cut)>();

            var added = new List<FillList>();
            var contended = FillLists(lists, added, ledger, TotalBytes, context, annotations, cancellationToken);
            return new FillResult(capsule.Anchor.Source, true, contended, added, walk);

            long TotalBytes()
            {
                var cutNames = CutNames(lists);
                var key = (string.Join(',', cutNames.Order(StringComparer.Ordinal)), ledger.HasSurfaces, ledger.MissingFriendFacts);
                if (!statusBytes.TryGetValue(key, out var status))
                    statusBytes[key] = status = (StatusOf(cutNames, walk.Cuts), StatusOf(cutNames, walkCuts));
                return ledger.Bytes + Math.Min(status.Full + fullWalkBytes, status.Cut + cutWalkBytes);
            }

            long StatusOf(HashSet<string> cutNames, List<TruncationEntry> cuts)
            {
                var status = new ContextCapsule(capsule.Anchor);
                foreach (var entry in cuts.Concat(reserveCuts))
                    RecordTruncation(status, entry);
                foreach (var name in SectionNames)
                    status.InclusionReasons[name] = InclusionReasons[name];
                RecordSurfaceOutcome(status, ledger.HasSurfaces, cutNames, plans, ledger.MissingFriendFacts, observation,
                    HasUnexpandedFeeders(plans));
                RecordSectionOutcomes(status, plans, cutNames, capsule.RelevantTestsTotal ?? relevantTests.Items.Count, context, observation, cancellationToken);
                return StatusBytes(status);
            }
        }

        int Show(FillResult result)
        {
            capsule.Anchor.Source = result.Source;
            lists.ForEach(static list => list.Clear());
            result.Added.ForEach(static list => list.ShowNext());
            return ApplyFinal(result.Walk);
        }

        int ApplyFinal(WalkState walk)
        {
            ApplyLists(walk);
            var measured = MeasureCapsule(capsule);
            if (measured > Budget)
            {
                if (MeasureBytes is null)
                {
                    measured += (int)CutWalk(capsule);
                }
                else
                {
                    measured += (int)CutWalkText(capsule);
                    OrderBaseCutsFirst(capsule);
                }
            }
            return measured;
        }

        void ApplyLists(WalkState walk)
        {
            capsule.OmittedTiers.Clear();
            capsule.TruncatedCategories.Clear();
            capsule.Truncated = false;
            foreach (var entry in walk.Cuts)
                RecordTruncation(capsule, entry);
            capsule.IncomingPaths.Clear();
            capsule.IncomingPaths.AddRange(walk.Incoming);
            capsule.OutgoingPaths.Clear();
            capsule.OutgoingPaths.AddRange(walk.Outgoing);
            capsule.SemanticCauses.Clear();
            capsule.SemanticCauses.AddRange(walk.Causes);
            capsule.Topology = walk.Topology;
            ApplySections(capsule, plans, cancellationToken);
            capsule.RelevantTests.Clear();
            capsule.RelevantTests.AddRange(relevantTests.Items.Take(relevantTests.ShownCount));
            var cutNames = CutNames(lists);
            RecomputeCapsuleOnly(capsule, context, cutNames, plans, bindingIncompleteness, snapshotMetadata,
                observation, annotations, detector, cancellationToken);
            RecordSectionOutcomes(capsule, plans, cutNames, capsule.RelevantTestsTotal ?? relevantTests.Items.Count, context, observation, cancellationToken);
        }
    }

    private void PrepareReachableRows(List<SectionState> plans, RelevantTestsState tests, ContextTierContext context,
        bool expandMapped, bool expandTests, CancellationToken cancellationToken)
    {
        var symbolIds = new List<string>();
        if (expandMapped)
        {
            foreach (var request in plans.SelectMany(static plan => plan.Requests))
            {
                var rows = ReachableRows(request.Rows);
                request.ReachableCount = rows.Count;
                request.Prepared = request.EvidenceSource.Prepare(rows, cancellationToken);
                symbolIds.AddRange(rows.Select(static row => row.symbol.symbol_id));
            }
            if (symbolIds.Count > 0)
            {
                context.PrefetchDeclarationFacts(symbolIds);
                context.PrefetchSymbols(symbolIds);
            }
        }
        if (expandTests)
        {
            long testBytes = 0;
            if (MeasureBytes is null)
                symbolIds.AddRange(tests.Items.TakeWhile(item => (testBytes += SerializedBytes(item)) <= Budget)
                    .Select(static item => item.SymbolId));
            else
                symbolIds.AddRange(tests.Items.TakeWhile(item => (testBytes += CompactTestFloorBytes(item)) <= Budget)
                    .Select(static item => item.SymbolId));
        }
        context.TraversalGraph.ReadUncertaintyEvidence(SymbolId.Value, symbolIds, cancellationToken);
    }

    private static long CompactTestFloorBytes(CapsuleItem item) =>
        2 + SymbolId.DocCommentIdOf(item.SymbolId).Length + item.Kind.Length + 4 + item.EdgeKind.Length + 1;

    private static long CompactRowFloorBytes(QueryRow row)
    {
        long bytes = 2 + row.direction.Length + 1 + row.relation.Length + 1
            + SymbolId.DocCommentIdOf(row.symbol.symbol_id).Length
            + (row.symbol.kind is { Length: > 0 } kind ? kind.Length + 3 : 0) + 9;
        if (row.sites.Count > 0)
            bytes += 11 + row.sites[0].document.Length + 9;
        return bytes;
    }

    private static HashSet<string> CutNames(List<FillList> lists) =>
        lists.Where(static list => list.Shown < list.Total).Select(static list => list.Name).ToHashSet(StringComparer.Ordinal);

    private static long WalkBytes(ContextCapsule capsule) =>
        SerializedBytes(capsule.IncomingPaths) + SerializedBytes(capsule.OutgoingPaths) + SerializedBytes(capsule.SemanticCauses);

    private static long StatusBytes(ContextCapsule capsule) =>
        SerializedBytes(capsule.InclusionReasons) + SerializedBytes(capsule.OmittedTiers)
        + SerializedBytes(capsule.TruncatedCategories) + SerializedBytes(capsule.Truncated);

    private static long VariableBytes(ContextCapsule capsule) =>
        MappedSectionNames.Sum(name => SerializedBytes(SectionFor(capsule, name)))
        + SerializedBytes(capsule.RelevantTests) + SerializedBytes(capsule.Constraints)
        + SerializedBytes(capsule.LikelyChangeSites) + SerializedBytes(capsule.AffectedPublicSurfaces)
        + SerializedBytes(capsule.Uncertainties) + SerializedBytes(capsule.SuggestedVerification)
        + WalkBytes(capsule) + StatusBytes(capsule);

    private List<QueryRow> ReachableRows(List<QueryRow> rows)
    {
        long bytes = 0;
        if (MeasureBytes is not null)
            return rows.TakeWhile(row => (bytes += CompactRowFloorBytes(row)) <= Budget).ToList();
        return rows.TakeWhile(row => (bytes += SerializedBytes(row)) <= Budget).ToList();
    }

    private static bool IsBaseCategory(string category) =>
        category is "anchor" or "topology" or "incoming_paths" or "outgoing_paths" or "semantic_causes";

    private static void OrderBaseCutsFirst(ContextCapsule capsule)
    {
        if (capsule.OmittedTiers.Count < 2)
            return;
        var ordered = capsule.OmittedTiers.Where(static entry => IsBaseCategory(entry.Category))
            .Concat(capsule.OmittedTiers.Where(static entry => !IsBaseCategory(entry.Category)))
            .ToList();
        capsule.OmittedTiers.Clear();
        capsule.OmittedTiers.AddRange(ordered);
    }

    private string HalfBudgetSource(string source) =>
        PageByteCap.JsonStringPrefix(source, Budget / 2 - PageByteCap.JsonStringBytes(SourceTruncationMarker))
        + SourceTruncationMarker;

    private static int NumberedSourceBytes(string source, int startLine)
    {
        var lines = SplitWholeLines(source);
        long total = 0;
        for (var i = 0; i < lines.Count; i++)
            total += PageByteCap.Utf8Bytes((startLine + i).ToString(CultureInfo.InvariantCulture)) + 1 + PageByteCap.Utf8Bytes(lines[i]) + 1;
        return (int)Math.Min(int.MaxValue, total);
    }

    private static List<string> SplitWholeLines(string source)
    {
        var rawLines = source.Split('\n');
        var count = rawLines.Length;
        if (count > 1 && source.EndsWith('\n'))
            count--;
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var line = rawLines[i];
            if (line.EndsWith('\r'))
                line = line[..^1];
            result.Add(line);
        }
        return result;
    }

    private static string HalfBudgetTextSource(string source, int startLine, int maxBytes)
    {
        var lines = SplitWholeLines(source);
        var sb = new System.Text.StringBuilder();
        var used = 0;
        var kept = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var lineBytes = PageByteCap.Utf8Bytes((startLine + i).ToString(CultureInfo.InvariantCulture)) + 1 + PageByteCap.Utf8Bytes(line) + 1;
            var markerBytes = PageByteCap.Utf8Bytes((startLine + i + 1).ToString(CultureInfo.InvariantCulture)) + 1 + PageByteCap.Utf8Bytes(SourceTruncationMarkerLine) + 1;
            if (used + lineBytes + markerBytes > maxBytes)
                break;
            if (kept > 0)
                sb.Append('\n');
            sb.Append(line);
            used += lineBytes;
            kept++;
        }
        return kept > 0 ? sb.Append(SourceTruncationMarker).ToString() : string.Empty;
    }

    private void CutWalkUntilFits(ContextCapsule capsule, ref int size)
    {
        size += (int)Summarize(capsule, capsule.IncomingPaths, 3, "incoming_paths");
        if (size > Budget)
            size += (int)Summarize(capsule, capsule.OutgoingPaths, 3, "outgoing_paths");
        if (size > Budget)
            size += (int)Summarize(capsule, capsule.SemanticCauses, 10, "semantic_causes");
    }

    private void CutWalkUntilFitsText(ContextCapsule capsule, ref int size)
    {
        size += (int)SummarizeText(capsule, capsule.IncomingPaths, 3, "incoming_paths");
        if (size > Budget)
            size += (int)SummarizeText(capsule, capsule.OutgoingPaths, 3, "outgoing_paths");
        if (size > Budget)
            size += (int)SummarizeText(capsule, capsule.SemanticCauses, 10, "semantic_causes");
    }

    private static long CutWalk(ContextCapsule capsule) =>
        Summarize(capsule, capsule.IncomingPaths, 3, "incoming_paths")
        + Summarize(capsule, capsule.OutgoingPaths, 3, "outgoing_paths")
        + Summarize(capsule, capsule.SemanticCauses, 10, "semantic_causes");

    private long CutWalkText(ContextCapsule capsule) =>
        SummarizeText(capsule, capsule.IncomingPaths, 3, "incoming_paths")
        + SummarizeText(capsule, capsule.OutgoingPaths, 3, "outgoing_paths")
        + SummarizeText(capsule, capsule.SemanticCauses, 10, "semantic_causes");

    private long SummarizeText<T>(ContextCapsule capsule, List<T> items, int kept, string category)
    {
        if (items.Count <= kept)
            return 0;
        var before = MeasureCapsule(capsule);
        items.RemoveRange(kept, items.Count - kept);
        RecordTruncation(capsule, new TruncationEntry(category, "summarized"));
        return MeasureCapsule(capsule) - before;
    }

    private static bool HasCuttableWalk(WalkState walk) =>
        walk.Incoming.Count > 3 || walk.Outgoing.Count > 3 || walk.Causes.Count > 10;

    private static void SummarizeTrialWalk(ContextCapsule capsule)
    {
        if (capsule.IncomingPaths.Count > 3)
        {
            capsule.IncomingPaths.RemoveRange(3, capsule.IncomingPaths.Count - 3);
            RecordTruncation(capsule, new TruncationEntry("incoming_paths", "summarized"));
        }
        if (capsule.OutgoingPaths.Count > 3)
        {
            capsule.OutgoingPaths.RemoveRange(3, capsule.OutgoingPaths.Count - 3);
            RecordTruncation(capsule, new TruncationEntry("outgoing_paths", "summarized"));
        }
        if (capsule.SemanticCauses.Count > 10)
        {
            capsule.SemanticCauses.RemoveRange(10, capsule.SemanticCauses.Count - 10);
            RecordTruncation(capsule, new TruncationEntry("semantic_causes", "summarized"));
        }
    }

    private static int MaxAdditionalRows(FillList list)
    {
        if (list.Section is not { } section)
            return Math.Max(0, list.Tests.Items.Count - list.Tests.ShownCount);
        var total = 0;
        foreach (var request in section.Requests)
        {
            if (request.ShownCount >= request.Rows.Count)
                continue;
            var allowed = Math.Max(0, request.Prepared.AllowedRowCount - request.ShownCount);
            var canShow = Math.Min(request.Rows.Count - request.ShownCount, allowed);
            total += canShow;
            if (request.ShownCount + canShow < request.Rows.Count)
                break;
        }
        return total;
    }

    private bool HasUnexpandedFeeders(List<SectionState> plans)
    {
        if (SectionMode == ContextAssemblyMode.Full)
            return false;
        if (SectionMode == ContextAssemblyMode.Selected)
            return PublicSurfaceFeederTiers.Any(tier => !Sections.IncludesMapped(tier));
        return plans.Exists(plan => PublicSurfaceFeederTiers.Contains(plan.Name, StringComparer.Ordinal)
            && plan.Requests.Exists(static request => request.Rows.Count > 0 || !request.Exact));
    }

    private static long Summarize<T>(ContextCapsule capsule, List<T> items, int kept, string category)
    {
        if (items.Count <= kept)
            return 0;
        var before = SerializedBytes(items) + StatusBytes(capsule);
        items.RemoveRange(kept, items.Count - kept);
        RecordTruncation(capsule, new TruncationEntry(category, "summarized"));
        return SerializedBytes(items) + StatusBytes(capsule) - before;
    }

    private List<SectionState> BuildSectionPlans(ContextTierContext context, SnapshotRow? snapshotMetadata,
        CancellationToken cancellationToken)
    {
        var engine = new GraphQueryEngine(EdgeStore, DeclarationStore, SnapshotId, IncludeGenerated,
            BindingIncompletenessStore, snapshotMetadata, context.TraversalGraph);
        var plans = new List<SectionState>();
        foreach (var name in MappedSectionNames)
        {
            if (SectionMode == ContextAssemblyMode.Selected && !Sections.IncludesMapped(name))
                continue;
            var requests = new List<SectionRequestState>();
            switch (name)
            {
                case "contracts":
                    AddRequest(requests, name, SymbolId.Value, QueryDirections.Outgoing,
                        [nameof(EdgeKind.Implements), nameof(EdgeKind.Inherits), nameof(EdgeKind.Overrides)],
                        true, false, QueryEvidenceLevels.Signature, context, engine, null, cancellationToken);
                    AddRequest(requests, name, SymbolId.Value, QueryDirections.Incoming,
                        [nameof(EdgeKind.MayDispatchTo)],
                        false, true, QueryEvidenceLevels.Signature, context, engine, null, cancellationToken);
                    break;
                case "direct_callers":
                    AddRequest(requests, name, SymbolId.Value, QueryDirections.Incoming,
                        [nameof(EdgeKind.Calls), nameof(EdgeKind.Constructs), nameof(EdgeKind.MethodGroupRef),
                            nameof(EdgeKind.Reads), nameof(EdgeKind.Writes)],
                        true, true, QueryEvidenceLevels.SiteLine, context, engine, NormalizeCallerRow, cancellationToken);
                    break;
                case "direct_callees":
                    AddRequest(requests, name, SymbolId.Value, QueryDirections.Outgoing,
                        [nameof(EdgeKind.Calls), nameof(EdgeKind.Constructs), nameof(EdgeKind.MethodGroupRef),
                            nameof(EdgeKind.Reads), nameof(EdgeKind.Writes), nameof(EdgeKind.Throws),
                            nameof(EdgeKind.Catches)],
                        true, true, QueryEvidenceLevels.Signature, context, engine, MarkDirectCallee, cancellationToken);
                    break;
                case "registered_implementations":
                    AddRequest(requests, name, SymbolId.Value, QueryDirections.Outgoing,
                        [nameof(EdgeKind.Registers), nameof(EdgeKind.Handles), nameof(EdgeKind.MayDispatchTo)],
                        true, true, QueryEvidenceLevels.SiteLine, context, engine, null, cancellationToken);
                    AddRequest(requests, name, SymbolId.Value, QueryDirections.Incoming,
                        [nameof(EdgeKind.Registers), nameof(EdgeKind.Handles)],
                        true, true, QueryEvidenceLevels.SiteLine, context, engine, null, cancellationToken);
                    foreach (var declaringType in DeclaringRegistrationTypes(context))
                    {
                        AddRequest(requests, name, declaringType, QueryDirections.Outgoing,
                            [nameof(EdgeKind.Registers)],
                            true, false, QueryEvidenceLevels.SiteLine, context, engine, null, cancellationToken,
                            row => row.RelationshipSourceId == declaringType);
                        AddRequest(requests, name, declaringType, QueryDirections.Incoming,
                            [nameof(EdgeKind.Registers)],
                            true, false, QueryEvidenceLevels.SiteLine, context, engine, null, cancellationToken,
                            row => row.RelationshipTargetId == declaringType);
                    }
                    break;
                case "surrounding_source":
                    if (SymbolId.IsType && EnclosingType(context, cancellationToken) is { } outerType)
                        AddRequest(requests, name, outerType, QueryDirections.Outgoing,
                            [nameof(EdgeKind.Contains)],
                            true, false, QueryEvidenceLevels.Signature, context, engine, null, cancellationToken);
                    else if (ContainingType(context, cancellationToken) is { } containingType)
                        AddRequest(requests, name, containingType, QueryDirections.Outgoing,
                            [nameof(EdgeKind.Declares)],
                            true, false, QueryEvidenceLevels.Signature, context, engine, null, cancellationToken);
                    break;
            }
            plans.Add(new SectionState { Name = name, Requests = requests });
        }

        return plans;
    }

    private static QueryRow NormalizeCallerRow(QueryRow row)
    {
        if (row.symbol.kind == null && GraphNodeIds.SourceNodeKind(row.symbol.symbol_id) is { } sourceNodeKind)
            return row with { symbol = row.symbol with { kind = sourceNodeKind } };
        return row;
    }

    private static QueryRow MarkDirectCallee(QueryRow row)
    {
        if (row.dispatch_route == QueryRoutes.Direct)
            return row with { relationship = CapsuleRelationship.DirectCallee, direct = true };
        return row with { relationship = CapsuleRelationship.IndirectDispatchCandidate, direct = false };
    }

    private void AddRequest(List<SectionRequestState> requests, string section, string anchorId, string direction,
        IReadOnlyList<string> relations, bool includeDirect, bool includePolymorphic, string evidence,
        ContextTierContext context, GraphQueryEngine engine, Func<QueryRow, QueryRow>? transform,
        CancellationToken cancellationToken, Func<QueryRow, bool>? include = null)
    {
        var canonicalRelations = relations.Order(StringComparer.Ordinal).ToList();
        var relationSet = new HashSet<string>(canonicalRelations, StringComparer.Ordinal);
        var directions = direction == QueryDirections.Incoming
            ? new[] { ImpactDirection.Upstream }
            : new[] { ImpactDirection.Downstream };
        var normalizedScope = GraphQueryEngine.NormalizeScope(Scope);
        var excludeTests = section == "direct_callees" && context.ProjectFacts is { } facts &&
            !facts.IsTestProject(MetadataReferenceIdentity.SimpleName(context.SymbolId.AssemblyIdentity));
        var selection = engine.Select(anchorId, directions, relationSet, includeDirect, includePolymorphic,
            new GraphQueryEngine.QueryNodeFilter(null, excludeTests, null, normalizedScope), null, cancellationToken);
        var rows = new List<QueryRow>();
        var positions = new List<int>();
        for (var position = 0; position < selection.Rows.Count; position++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = selection.Rows[position];
            if (include != null && !include(row))
                continue;
            rows.Add(transform == null ? row : transform(row));
            positions.Add(position);
        }

        var fingerprint = QueryRequest.ComputeFingerprint(anchorId, direction, canonicalRelations,
            includeDirect, includePolymorphic, null, excludeTests, null, null, [], IncludeGenerated, normalizedScope);
        requests.Add(new SectionRequestState
        {
            Section = section,
            AnchorId = anchorId,
            Direction = direction,
            Relations = canonicalRelations,
            IncludeDirect = includeDirect,
            IncludePolymorphic = includePolymorphic,
            Evidence = evidence,
            Scope = normalizedScope,
            ExcludeTests = excludeTests,
            Rows = rows,
            QueryPositions = positions,
            Exact = selection.Exact,
            EvidenceSource = new QueryEvidence(context.Cache, evidence),
            Fingerprint = fingerprint
        });
    }

    private IEnumerable<string> DeclaringRegistrationTypes(ContextTierContext context) => SymbolId.IsType
        ? []
        : context.RegistrationScopeIds.Where(static id => SymbolId.DocCommentIdOf(id) is ['T', ':', ..]);

    private string? EnclosingType(ContextTierContext context, CancellationToken cancellationToken)
    {
        var incoming = context.TraversalGraph.ReadIncoming(SymbolId.Value, [nameof(EdgeKind.Contains)], cancellationToken);
        return incoming
            .Where(static edge => SymbolId.DocCommentIdOf(edge.SourceSymbolId) is ['T', ':', ..])
            .Select(static edge => edge.SourceSymbolId)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private string? ContainingType(ContextTierContext context, CancellationToken cancellationToken)
    {
        if (SymbolId.IsType)
            return SymbolId.Value;
        var incoming = context.TraversalGraph.ReadIncoming(SymbolId.Value, [nameof(EdgeKind.Declares)], cancellationToken);
        return incoming
            .Where(static edge => SymbolId.DocCommentIdOf(edge.SourceSymbolId) is ['T', ':', ..])
            .Select(static edge => edge.SourceSymbolId)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static List<CapsuleItem> MaterializeItems(ContextTierContext context, IEnumerable<ContextTierCandidate> candidates)
    {
        var eligible = context.ListEligibleCandidates(candidates);
        return context.MaterializeCandidates(eligible);
    }

    private bool FillLists(List<FillList> lists, List<FillList> added, CapsuleFillLedger ledger, Func<long> totalBytes,
        ContextTierContext context, CapsuleAnnotationScope annotations, CancellationToken cancellationToken)
    {
        var tables = new Dictionary<SectionRequestState, (QuerySourceTable Table, int Offset)>();
        var contended = false;
        var open = lists.Where(static list => list.Total > 0).ToList();
        while (open.Count > 0)
        {
            foreach (var list in open.ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (list.Section?.Requests.First(static request => request.ShownCount < request.Rows.Count) is { } next
                    && next.ShownCount >= next.Prepared.AllowedRowCount)
                {
                    open.Remove(list);
                    contended |= next.ShownCount >= next.ReachableCount;
                    continue;
                }

                var undo = ledger.Apply(list.Section is { } section
                    ? ChargeRow(section, ledger, tables, context, annotations)
                    : ChargeTest(list.Tests, ledger, annotations));
                if (totalBytes() <= Budget)
                {
                    added.Add(list);
                    if (list.Shown == list.Total)
                        open.Remove(list);
                    continue;
                }
                undo();
                list.RemoveLast();
                open.Remove(list);
                contended = true;
            }
        }
        return contended;
    }

    private static CapsuleRowCharge ChargeTest(RelevantTestsState tests, CapsuleFillLedger ledger,
        CapsuleAnnotationScope annotations)
    {
        var item = tests.Items[tests.ShownCount++];
        var (count, bytes) = ConstraintCost(item.SymbolId, ledger, annotations);
        return new CapsuleRowCharge(null, SerializedBytes(item), 0, 0, 0, item.SymbolId, count, bytes, null, null, false);
    }

    private CapsuleRowCharge ChargeRow(SectionState section, CapsuleFillLedger ledger,
        Dictionary<SectionRequestState, (QuerySourceTable Table, int Offset)> tables, ContextTierContext context,
        CapsuleAnnotationScope annotations)
    {
        var request = section.Requests.First(static candidate => candidate.ShownCount < candidate.Rows.Count);
        var row = request.Rows[request.ShownCount++];
        if (!tables.TryGetValue(request, out var target))
            tables[request] = target = (new QuerySourceTable(), ledger.SourceCount(section.Name));
        var known = target.Table.Sources.Count;
        var rendered = RenderRow(request, row, target.Table, target.Offset);
        long sourceBytes = 0;
        for (var index = known; index < target.Table.Sources.Count; index++)
            sourceBytes += SerializedBytes(OffsetSource(target.Table, index, target.Offset));

        var symbolId = row.symbol.symbol_id;
        var (constraintCount, constraintBytes) = ConstraintCost(symbolId, ledger, annotations);

        (string Key, long Bytes)? changeSite = null;
        if (ChangeSiteRole(section.Name) is { } role && RowLocation(context, row) is { } location)
        {
            var site = new LikelyChangeSite(location.DocumentPath, role.Rank, role.Role, symbolId);
            var key = ChangeSiteKey(site);
            if (ledger.NeedsChangeSite(key))
                changeSite = (key, SerializedBytes(site));
        }

        (int Rank, long? Bytes)? surface = null;
        var missingFriendFacts = false;
        var rank = Array.IndexOf(PublicSurfaceFeederTiers, section.Name) + 1;
        if (rank > 0 && ledger.NeedsSurface(symbolId, rank))
        {
            var exposure = IsExposed(context, symbolId);
            missingFriendFacts = exposure == ExposureState.Unknown;
            surface = (rank, exposure == ExposureState.Exposed
                ? SerializedBytes(SurfaceReference(context, row, section.Name))
                : null);
        }

        return new CapsuleRowCharge(section.Name, SerializedBytes(rendered), target.Table.Sources.Count - known,
            sourceBytes, CapsuleFillLedger.HeaderBytesOf(SectionHeader(section)), symbolId, constraintCount,
            constraintBytes, changeSite, surface, missingFriendFacts);
    }

    private static (int Count, long Bytes) ConstraintCost(string symbolId, CapsuleFillLedger ledger,
        CapsuleAnnotationScope annotations)
    {
        if (!ledger.NeedsConstraints(symbolId))
            return (0, 0);
        var constraints = annotations.ConstraintsOf(symbolId).ToList();
        return (constraints.Count, constraints.Sum(SerializedBytes));
    }

    private void RecomputeCapsuleOnly(ContextCapsule capsule, ContextTierContext context, HashSet<string> cutNames,
        List<SectionState> plans, IReadOnlyList<BindingIncompletenessRecord> bindingIncompleteness, SnapshotRow? snapshotMetadata,
        BindingObservation observation, CapsuleAnnotationScope annotations, UncertaintyDetector detector,
        CancellationToken cancellationToken)
    {
        capsule.Constraints.Clear();
        annotations.AddConstraints(capsule);
        capsule.Uncertainties.Clear();
        capsule.SuggestedVerification.Clear();
        detector.PopulateSuggestedVerification(capsule);
        detector.PopulateUncertainties(capsule, annotations.MediatRPatterns(capsule));
        capsule.OmittedTiers.RemoveAll(static entry => entry.Category == "affected_public_surfaces");
        PopulateDerivedSections(capsule, context, cutNames, plans, bindingIncompleteness, snapshotMetadata,
            observation, cancellationToken);
        BoundReserveLists(capsule);
    }

    private void ApplySections(ContextCapsule capsule, List<SectionState> plans, CancellationToken cancellationToken)
    {
        foreach (var plan in plans)
        {
            var rows = new List<QueryRow>();
            var sources = new List<QuerySource>();
            foreach (var request in plan.Requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var table = new QuerySourceTable();
                var offset = sources.Count;
                foreach (var row in request.Rows.Take(request.ShownCount))
                    rows.Add(RenderRow(request, row, table, offset));
                for (var index = 0; index < table.Sources.Count; index++)
                    sources.Add(OffsetSource(table, index, offset));
            }

            var header = SectionHeader(plan);
            var section = SectionFor(capsule, plan.Name);
            section.Total = header.Total;
            section.Exact = header.Exact;
            section.Returned = header.Returned;
            section.Remaining = header.Remaining;
            section.Rows = rows;
            section.Sources = sources;
            section.ContinueWith = header.ContinueWith;
        }
    }

    private static QueryRow RenderRow(SectionRequestState request, QueryRow row, QuerySourceTable table, int offset)
    {
        var rendered = request.Prepared.Render(row, table, null, null, null);
        var entries = offset == 0
            ? rendered.Entries
            : rendered.Entries.Select(entry => entry with
            {
                source_ids = entry.source_ids?.Select(id => $"s{offset + ParseSourceIndex(id)}").ToList()
            }).ToList();
        return row with
        {
            evidence = entries,
            shortened = rendered.Shortened ? true : row.shortened
        };
    }

    private static QuerySource OffsetSource(QuerySourceTable table, int index, int offset) =>
        table.Sources[index] with { id = $"s{offset + index + 1}" };

    private CapsuleSection SectionHeader(SectionState plan)
    {
        var exact = !plan.ScanCapped;
        var total = plan.Requests.Sum(static request => request.Rows.Count);
        var returned = plan.Requests.Sum(static request => request.ShownCount);
        return new CapsuleSection
        {
            Total = exact ? total : null,
            Exact = exact,
            Returned = returned,
            Remaining = exact ? total - returned : null,
            ContinueWith = plan.Requests.Where(static request => request.ShownCount < request.Rows.Count)
                .Select(Continuation)
                .Concat(plan.Requests.Where(static request => !request.Exact).Select(ImpactContinuation))
                .ToList()
        };
    }

    private CapsuleContinuation Continuation(SectionRequestState request)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["symbol"] = request.AnchorId,
            ["direction"] = request.Direction,
            ["relations"] = request.Relations,
            ["dispatch"] = DispatchList(request.IncludeDirect, request.IncludePolymorphic),
            ["evidence"] = request.Evidence
        };
        if (request.ShownCount > 0)
            arguments["cursor"] = QueryPaging.RowCursor(SnapshotId, request.Fingerprint,
                request.QueryPositions[request.ShownCount - 1], request.Rows[request.ShownCount - 1]);
        if (request.Scope is not null)
            arguments["scope"] = request.Scope;
        if (request.ExcludeTests)
            arguments["exclude_tests"] = true;
        if (IncludeGenerated)
            arguments["include_generated"] = true;
        return new CapsuleContinuation("lurp_query", arguments);
    }

    private CapsuleContinuation ImpactContinuation(SectionRequestState request)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["symbol"] = request.AnchorId,
            ["direction"] = request.Direction == QueryDirections.Incoming ? "upstream" : "downstream",
            ["kinds"] = request.IncludePolymorphic
                ? request.Relations.Union(GraphQueryEngine.BridgeKinds, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                : request.Relations,
            ["max_depth"] = 1
        };
        if (!IncludeGenerated)
            arguments["exclude_generated"] = true;
        return new CapsuleContinuation("lurp_impact", arguments);
    }

    private static int ParseSourceIndex(string id) =>
        id.Length > 1 && id[0] == 's' && int.TryParse(id[1..], out var index) ? index : 0;

    private static List<string> DispatchList(bool includeDirect, bool includePolymorphic)
    {
        var result = new List<string>();
        if (includeDirect) result.Add("direct");
        if (includePolymorphic) result.Add("polymorphic");
        return result;
    }

    internal static int GetSectionRowCount(ContextCapsule capsule, string name) =>
        SectionFor(capsule, name).Rows.Count;

    internal static CapsuleSection SectionFor(ContextCapsule capsule, string name) => name switch
    {
        "contracts" => capsule.Contracts,
        "direct_callees" => capsule.DirectCallees,
        "direct_callers" => capsule.DirectCallers,
        "registered_implementations" => capsule.RegisteredImplementations,
        "surrounding_source" => capsule.SurroundingSource,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    internal static string[] FillOrder(ContextIntent intent, bool isType) => (intent, isType) switch
    {
        (ContextIntent.Modify, true) => ["contracts", "direct_callers", "relevant_tests", "registered_implementations", "surrounding_source", "direct_callees"],
        (ContextIntent.Modify, false) => ["contracts", "direct_callers", "relevant_tests", "registered_implementations", "direct_callees", "surrounding_source"],
        (ContextIntent.Diagnose, _) => ["direct_callers", "relevant_tests", "registered_implementations", "contracts", "direct_callees", "surrounding_source"],
        _ => ["contracts", "direct_callees", "direct_callers", "relevant_tests", "registered_implementations", "surrounding_source"]
    };

    private void PopulateDerivedSections(ContextCapsule capsule, ContextTierContext context, HashSet<string> cutNames,
        List<SectionState> plans, IReadOnlyList<BindingIncompletenessRecord> bindingIncompleteness, SnapshotRow? snapshotMetadata,
        BindingObservation observation, CancellationToken cancellationToken)
    {
        foreach (var name in SectionNames)
            capsule.InclusionReasons[name] = InclusionReasons[name];

        capsule.LikelyChangeSites.Clear();
        _changeSiteKeys.Clear();
        if (SectionMode == ContextAssemblyMode.Full
            || (SectionMode == ContextAssemblyMode.Selected && (Sections.DirectCallers || Sections.RegisteredImplementations)))
        {
            AddChangeSites(capsule, [capsule.Anchor.Locations], "anchor", 0, capsule.Anchor.SymbolId);
            AddRowChangeSites(capsule, context, "direct_callers");
            AddRowChangeSites(capsule, context, "registered_implementations");
            capsule.LikelyChangeSites.Sort(static (left, right) =>
            {
                var comparison = left.Rank.CompareTo(right.Rank);
                if (comparison != 0) return comparison;
                comparison = string.Compare(left.Path, right.Path, StringComparison.Ordinal);
                if (comparison != 0) return comparison;
                comparison = string.Compare(left.Role, right.Role, StringComparison.Ordinal);
                if (comparison != 0) return comparison;
                return string.Compare(left.SymbolId, right.SymbolId, StringComparison.Ordinal);
            });
        }

        capsule.AffectedPublicSurfaces.Clear();
        var candidates = new List<CapsuleSurfaceReference> { CapsuleSurfaceReference.FromAnchor(capsule.Anchor) };
        var presentFeeders = PublicSurfaceFeederTiers
            .Where(tier => plans.Exists(plan => plan.Name == tier))
            .ToList();
        var surfaceIdsToPrefetch = presentFeeders
            .SelectMany(tier => SectionFor(capsule, tier).Rows)
            .Select(static row => row.symbol.symbol_id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (surfaceIdsToPrefetch.Count > 0)
            context.PrefetchDeclarationFacts(surfaceIdsToPrefetch);
        foreach (var tier in presentFeeders)
            candidates.AddRange(SectionFor(capsule, tier).Rows.Select(row => SurfaceReference(context, row, tier)));
        context.PrefetchSymbols(candidates.Select(static candidate => candidate.SymbolId));
        var surfaceIds = new HashSet<string>(StringComparer.Ordinal);
        var missingFriendFacts = false;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!surfaceIds.Add(candidate.SymbolId))
                continue;
            var exposure = IsExposed(context, candidate.SymbolId);
            if (exposure == ExposureState.Exposed)
                capsule.AffectedPublicSurfaces.Add(candidate);
            missingFriendFacts |= exposure == ExposureState.Unknown;
        }

        RecordSurfaceOutcome(capsule, capsule.AffectedPublicSurfaces.Count > 0, cutNames, plans, missingFriendFacts, observation, HasUnexpandedFeeders(plans));

        if (capsule.OmittedTiers.Any(entry => entry.Reason == "unresolved"))
            capsule.InclusionReasons["omitted_tiers_unresolved"] =
                observation.Explain(missingFriendFacts && capsule.OmittedTiers.Any(
                    static entry => entry is { Category: "affected_public_surfaces", Reason: "unresolved" }));

        if (BindingIncompletenessStore != null)
        {
            // Storage is the only producer of completeness; the hydrated
            // manifest completeness (TFMs, skipped adapters, ...) is
            // enriched with binding detail through the one method that
            // keeps detail, summary, and total together. Detailed
            // per-document rows are emitted only behind an explicit
            // detail option; the default is a deterministic
            // reason/project rollup that stays within a bounded size.
            var baseCompleteness = snapshotMetadata != null
                ? SnapshotManifest.StorageCompleteness(snapshotMetadata, snapshotMetadata.Projects)
                : new SnapshotCompleteness();
            capsule.Completeness = baseCompleteness.WithBindingIncompleteness(bindingIncompleteness, IncludeCompletenessDetail);
        }
    }

    private static void RecordSurfaceOutcome(ContextCapsule capsule, bool hasSurfaces, HashSet<string> cutNames,
        List<SectionState> plans, bool missingFriendFacts, BindingObservation observation, bool hasUnexpandedFeeders)
    {
        if (cutNames.Overlaps(PublicSurfaceFeederTiers))
            RecordTruncation(capsule, new TruncationEntry("affected_public_surfaces", "budget_exhausted"));
        else if (plans.Exists(static plan => plan.ScanCapped && PublicSurfaceFeederTiers.Contains(plan.Name, StringComparer.Ordinal)))
            RecordTruncation(capsule, new TruncationEntry("affected_public_surfaces", "scan_capped"));
        else if (hasUnexpandedFeeders)
            RecordOmission(capsule, new TruncationEntry("affected_public_surfaces", "not_requested"));
        else if (!hasSurfaces)
            RecordOmission(capsule, new TruncationEntry("affected_public_surfaces",
                observation.IsUnobservable(TierBindingScope.CallerProjects) || missingFriendFacts ? "unresolved" : "empty"));
    }

    private static ExposureState IsExposed(ContextTierContext context, string symbolId)
    {
        if (context.GetSymbolInfo(symbolId) is not { } info)
            return ExposureState.NotIndexed;
        var metadata = context.GetSymbolMetadata(symbolId);
        return PublicSurface.IsExposed(SymbolMetadata.GetString(metadata, SymbolMetadataKeys.Accessibility),
            SymbolMetadata.GetString(metadata, SymbolMetadataKeys.EffectiveAccessibility),
            MetadataReferenceIdentity.SimpleName(info.SymbolId.AssemblyIdentity), context.ProjectFacts) switch
        {
            true => ExposureState.Exposed,
            false => ExposureState.Hidden,
            null => ExposureState.Unknown
        };
    }

    private static CapsuleSurfaceReference SurfaceReference(ContextTierContext context, QueryRow row, string tier)
    {
        var location = context.Cache.GetLocations(row.symbol.symbol_id, context.CancellationToken).FirstOrDefault();
        return new CapsuleSurfaceReference(row.symbol.symbol_id, row.symbol.fqn ?? row.symbol.symbol_id,
            row.symbol.kind ?? string.Empty, row.provenance, location?.DocumentPath, location?.StartLine,
            location?.StartColumn, location?.EndLine, location?.EndColumn, tier);
    }

    private static (string Role, int Rank)? ChangeSiteRole(string section) => section switch
    {
        "direct_callers" => ("direct caller", 1),
        "registered_implementations" => ("composition point", 2),
        _ => null
    };

    private void AddRowChangeSites(ContextCapsule capsule, ContextTierContext context, string section)
    {
        var (role, rank) = ChangeSiteRole(section)!.Value;
        foreach (var row in SectionFor(capsule, section).Rows)
            if (RowLocation(context, row) is { } location)
                AddChangeSite(capsule, location.DocumentPath, rank, role, row.symbol.symbol_id);
    }

    private static DeclarationLocation? RowLocation(ContextTierContext context, QueryRow row)
    {
        if (row.sites.Count > 0)
        {
            var site = row.sites[0];
            return new DeclarationLocation(site.document, site.line, site.column, site.end_line, site.end_column, false);
        }
        return context.Cache.GetLocations(row.symbol.symbol_id, context.CancellationToken).FirstOrDefault();
    }

    private void AddChangeSites(ContextCapsule capsule, IEnumerable<List<DeclarationLocation>> locationGroups, string role, int rank, string symbolId)
    {
        foreach (var location in locationGroups.SelectMany(static locations => locations))
            AddChangeSite(capsule, location.DocumentPath, rank, role, symbolId);
    }

    private void AddChangeSite(ContextCapsule capsule, string path, int rank, string role, string symbolId)
    {
        var site = new LikelyChangeSite(path, rank, role, symbolId);
        if (_changeSiteKeys.Add(ChangeSiteKey(site)))
            capsule.LikelyChangeSites.Add(site);
    }

    private static string ChangeSiteKey(LikelyChangeSite site) => $"{site.Path}\u0001{site.Role}\u0001{site.SymbolId}";

    private static string EmptyReason(SectionState plan, ContextTierContext context, BindingObservation observation)
    {
        var scope = plan.Name is "contracts" or "direct_callees" or "surrounding_source"
            ? TierBindingScope.AnchorDocuments
            : TierBindingScope.CallerProjects;
        return plan.Name == "registered_implementations" && context.HasUnmodeledRegistrations()
            ? "unmodeled_construct"
            : observation.IsUnobservable(scope) ? "unresolved" : "empty";
    }

    private void RecordSectionOutcomes(ContextCapsule capsule, List<SectionState> plans, HashSet<string> cutNames, int testTotal,
        ContextTierContext context, BindingObservation observation, CancellationToken cancellationToken)
    {
        var briefing = SectionMode == ContextAssemblyMode.Briefing;
        foreach (var plan in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (briefing)
            {
                if (plan.ScanCapped)
                    RecordTruncation(capsule, new TruncationEntry(plan.Name, "scan_capped"));
                else if (plan.Requests.TrueForAll(static request => request.Rows.Count == 0))
                    RecordOmission(capsule, new TruncationEntry(plan.Name, EmptyReason(plan, context, observation)));
                continue;
            }
            if (cutNames.Contains(plan.Name))
                RecordTruncation(capsule, new TruncationEntry(plan.Name, "budget_exhausted"));
            else if (plan.ScanCapped)
                RecordTruncation(capsule, new TruncationEntry(plan.Name, "scan_capped"));
            else if (plan.Requests.TrueForAll(static request => request.Rows.Count == 0))
                RecordOmission(capsule, new TruncationEntry(plan.Name, EmptyReason(plan, context, observation)));
        }

        var testsIncluded = SectionMode == ContextAssemblyMode.Full
            || briefing
            || (SectionMode == ContextAssemblyMode.Selected && Sections.RelevantTests);
        var testsCut = cutNames.Contains("relevant_tests");
        if (testsIncluded)
        {
            if (testsCut)
                RecordTruncation(capsule, new TruncationEntry("relevant_tests", "budget_exhausted"));
            else if (testTotal == 0)
            {
                var reason = observation.IsUnobservable(TierBindingScope.CallerProjects) ? "unresolved" : "empty";
                RecordOmission(capsule, new TruncationEntry("relevant_tests", reason));
            }
        }

        var anyCut = plans.Any(plan => cutNames.Contains(plan.Name));
        if (anyCut)
            capsule.InclusionReasons["omitted_tiers_budget_exhausted"] =
                "Continue a cut section with its continue_with lurp_query request and follow page.next_cursor; request a larger content budget to show more in the capsule.";
        else if (testsCut)
            capsule.InclusionReasons["omitted_tiers_budget_exhausted"] =
                "Request a larger content budget to show more relevant tests in the capsule.";
        else if (capsule.OmittedTiers.Any(entry =>
                     entry.Reason is "summarized" or "budget_exhausted"
                     && !HasContinueWith(capsule, entry.Category)))
            capsule.InclusionReasons["omitted_tiers_budget_exhausted"] =
                "Some sections were shortened to fit the capsule; request a larger content budget to show more.";
        else
            capsule.InclusionReasons.Remove("omitted_tiers_budget_exhausted");

        if (plans.Exists(static plan => plan.ScanCapped))
            capsule.InclusionReasons["omitted_tiers_scan_capped"] = ScanCappedReason;
        else
            capsule.InclusionReasons.Remove("omitted_tiers_scan_capped");

        if (capsule.OmittedTiers.Any(static entry => entry.Reason == "unresolved"))
            capsule.InclusionReasons["omitted_tiers_unresolved"] =
                observation.Explain(capsule.OmittedTiers.Any(
                    static entry => entry is { Category: "affected_public_surfaces", Reason: "unresolved" }));
        else
            capsule.InclusionReasons.Remove("omitted_tiers_unresolved");
    }

    private static bool HasContinueWith(ContextCapsule capsule, string category) => category switch
    {
        "contracts" => capsule.Contracts.ContinueWith.Count > 0,
        "direct_callees" => capsule.DirectCallees.ContinueWith.Count > 0,
        "direct_callers" => capsule.DirectCallers.ContinueWith.Count > 0,
        "registered_implementations" => capsule.RegisteredImplementations.ContinueWith.Count > 0,
        "surrounding_source" => capsule.SurroundingSource.ContinueWith.Count > 0,
        _ => false
    };

    private static readonly string ScanCappedReason = string.Create(CultureInfo.InvariantCulture,
        $"The scan of a section with exact false stopped at {GraphQueryEngine.MaxExaminedEdges:N0} edges or {GraphQueryEngine.MaxNodes:N0} nodes, so a missing row is NOT evidence of absence. The section's continue_with lurp_impact request has no scan cap and lists the direct relations; raise its max_depth to follow contracts, overrides and framework routes.");

    private const int MaxReserveBytes = 1500;

    private static int ReserveFor(int budget) => Math.Min(Math.Max(0, budget) / 4, MaxReserveBytes);

    private static long SerializedBytes<T>(T value) => CapsuleFillLedger.SerializedBytes(value);

    private static List<UncertaintyGroup> CopyGroups(IReadOnlyList<UncertaintyGroup> groups) =>
        groups.Select(static group => new UncertaintyGroup(group.Kind, group.Count, group.Items.ToList())).ToList();

    private static long[] EntryMarginals(List<VerificationSuggestion> entries)
    {
        var marginals = new long[entries.Count];
        for (var index = 0; index < entries.Count; index++)
            marginals[index] = SerializedBytes(entries[index]) + (index == 0 ? 0 : 1);
        return marginals;
    }

    private static (long Used, List<RemovedUncertainty> Removed) TrimUncertaintyGroups(
        List<UncertaintyGroup> groups, long allowance)
    {
        var used = SerializedBytes(groups);
        var removed = new List<RemovedUncertainty>();
        while (used > allowance)
        {
            var index = -1;
            var largest = 0;
            for (var candidate = 0; candidate < groups.Count; candidate++)
            {
                if (string.Equals(groups[candidate].Kind, "location_gap", StringComparison.Ordinal))
                    continue;
                var count = groups[candidate].Items.Count;
                if (count <= largest)
                    continue;
                largest = count;
                index = candidate;
            }
            if (index < 0)
                break;
            var group = groups[index];
            var item = group.Items[^1];
            var chars = SerializedBytes(item) + (group.Items.Count > 1 ? 1 : 0);
            group.Items.RemoveAt(group.Items.Count - 1);
            used -= chars;
            removed.Add(new RemovedUncertainty(index, item, chars));
        }
        return (used, removed);
    }

    private static void ExtendUncertaintyGroups(List<UncertaintyGroup> groups,
        List<RemovedUncertainty> removed, ref long unused)
    {
        for (var index = removed.Count - 1; index >= 0; index--)
        {
            var entry = removed[index];
            if (entry.Chars > unused)
                break;
            unused -= entry.Chars;
            groups[entry.GroupIndex].Items.Add(entry.Item);
        }
    }

    private static (int Kept, long Used) Prefix(long[] marginals, long allowance)
    {
        var kept = 0;
        long used = 0;
        while (kept < marginals.Length && used + marginals[kept] <= allowance)
        {
            used += marginals[kept];
            kept++;
        }
        return (kept, used);
    }

    private static (int Kept, long Used) Extend(long[] marginals, (int Kept, long Used) prefix, ref long unused)
    {
        var (kept, used) = prefix;
        while (kept < marginals.Length && marginals[kept] <= unused)
        {
            unused -= marginals[kept];
            used += marginals[kept];
            kept++;
        }
        return (kept, used);
    }

    private sealed record RemovedUncertainty(int GroupIndex, UncertaintyEntry Item, long Chars);

    private static void BoundReserveLists(ContextCapsule capsule)
    {
        var reserveBytes = ReserveFor(capsule.Budget);
        var groups = CopyGroups(capsule.Uncertainties);
        var verificationCandidates = capsule.SuggestedVerification.ToList();
        var eligibleVerification = verificationCandidates.Count;
        var totalAllowance = (long)Math.Max(0, reserveBytes);
        var verificationMarginals = EntryMarginals(verificationCandidates);

        var (warningsUsed, removed) = TrimUncertaintyGroups(groups, (totalAllowance + 1) / 2);
        var verification = Prefix(verificationMarginals, totalAllowance / 2);
        var unused = Math.Max(0, totalAllowance - warningsUsed - verification.Used);
        ExtendUncertaintyGroups(groups, removed, ref unused);
        verification = Extend(verificationMarginals, verification, ref unused);

        capsule.Uncertainties.Clear();
        capsule.Uncertainties.AddRange(groups);
        SyncReserveRecord(capsule, "uncertainties",
            capsule.Uncertainties.Any(static group => group.Count > group.Items.Count));

        capsule.SuggestedVerification.Clear();
        capsule.SuggestedVerification.AddRange(verificationCandidates.Take(verification.Kept));
        SyncReserveRecord(capsule, "suggested_verification", verification.Kept < eligibleVerification);
    }

    private static void SyncReserveRecord(ContextCapsule capsule, string category, bool cut)
    {
        var index = capsule.OmittedTiers.FindIndex(record =>
            string.Equals(record.Category, category, StringComparison.Ordinal));
        if (cut)
        {
            if (index < 0 || capsule.OmittedTiers[index].Reason != "budget_exhausted")
                RecordTruncation(capsule, new TruncationEntry(category, "budget_exhausted"));
            return;
        }

        if (index >= 0 && capsule.OmittedTiers[index].Reason == "budget_exhausted")
        {
            capsule.OmittedTiers.RemoveAt(index);
            capsule.TruncatedCategories.RemoveAll(record =>
                string.Equals(record, category, StringComparison.Ordinal));
            if (capsule.TruncatedCategories.Count == 0
                && !capsule.OmittedTiers.Any(record => record.Reason is "budget_exhausted" or "summarized"))
                capsule.Truncated = false;
        }
    }

    private void FitCapsuleOnly(ContextCapsule capsule, string anchorSource, int size, CancellationToken cancellationToken)
    {
        if (size <= Budget)
            return;

        bool Over() => MeasureCapsule(capsule) > Budget;

        if (!capsule.InclusionReasons.ContainsKey("omitted_tiers_budget_exhausted"))
            capsule.InclusionReasons["omitted_tiers_budget_exhausted"] =
                "Request a larger content budget to show more in the capsule.";

        if (MeasureBytes is null && capsule.InclusionReasons.Keys.Any(static key => !key.StartsWith("omitted_tiers_", StringComparison.Ordinal)))
        {
            foreach (var key in capsule.InclusionReasons.Keys.Where(static key => !key.StartsWith("omitted_tiers_", StringComparison.Ordinal)).ToList())
                capsule.InclusionReasons.Remove(key);
            RecordTruncation(capsule, new TruncationEntry("inclusion_reasons", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.AffectedPublicSurfaces.Count > 0)
        {
            capsule.AffectedPublicSurfaces.Clear();
            RecordTruncation(capsule, new TruncationEntry("affected_public_surfaces", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.LikelyChangeSites.Count > 0)
        {
            capsule.LikelyChangeSites.Clear();
            RecordTruncation(capsule, new TruncationEntry("likely_change_sites", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.Completeness is { BindingIncompleteness.Count: > 0 })
        {
            capsule.Completeness.BindingIncompleteness.Clear();
            RecordTruncation(capsule, new TruncationEntry("completeness", "summarized"));
            if (!Over()) return;
        }

        if (capsule.Completeness != null)
        {
            capsule.Completeness = null;
            RecordTruncation(capsule, new TruncationEntry("completeness", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.Constraints.Count > 0)
        {
            capsule.Constraints.Clear();
            RecordTruncation(capsule, new TruncationEntry("constraints", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.Topology != null)
        {
            capsule.Topology = null;
            RecordTruncation(capsule, new TruncationEntry("topology", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.SemanticCauses.Count > 0)
        {
            capsule.SemanticCauses.Clear();
            RecordTruncation(capsule, new TruncationEntry("semantic_causes", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.OutgoingPaths.Count > 0)
        {
            capsule.OutgoingPaths.Clear();
            RecordTruncation(capsule, new TruncationEntry("outgoing_paths", "budget_exhausted"));
            if (!Over()) return;
        }

        if (capsule.IncomingPaths.Count > 0)
        {
            capsule.IncomingPaths.Clear();
            RecordTruncation(capsule, new TruncationEntry("incoming_paths", "budget_exhausted"));
            if (!Over()) return;
        }

        while (capsule.SuggestedVerification.Count > 0 && Over())
        {
            capsule.SuggestedVerification.RemoveAt(capsule.SuggestedVerification.Count - 1);
            RecordTruncation(capsule, new TruncationEntry("suggested_verification", "budget_exhausted"));
        }
        if (!Over()) return;

        while (Over())
        {
            var index = -1;
            var largest = 0;
            for (var candidate = 0; candidate < capsule.Uncertainties.Count; candidate++)
            {
                var group = capsule.Uncertainties[candidate];
                if (string.Equals(group.Kind, "location_gap", StringComparison.Ordinal))
                    continue;
                if (group.Items.Count <= largest)
                    continue;
                largest = group.Items.Count;
                index = candidate;
            }
            if (index < 0)
                break;
            capsule.Uncertainties[index].Items.RemoveAt(capsule.Uncertainties[index].Items.Count - 1);
            RecordTruncation(capsule, new TruncationEntry("uncertainties", "budget_exhausted"));
        }
        if (!Over()) return;

        if (capsule.Anchor.Source.Length > 0)
        {
            if (MeasureBytes is null)
            {
                var lineEnd = anchorSource.AsSpan().IndexOfAny('\r', '\n');
                var firstLine = lineEnd < 0 ? anchorSource.Length : lineEnd;
                RecordTruncation(capsule, new TruncationEntry("anchor", "summarized"));
                if (TryCutAnchor(capsule, anchorSource, firstLine, SourceTruncationMarker)
                    || TryCutAnchor(capsule, anchorSource, firstLine, string.Empty))
                    return;
                RecordTruncation(capsule, new TruncationEntry("anchor", "budget_exhausted"));
                if (TryCutAnchor(capsule, anchorSource, 0, SourceTruncationMarker)
                    || TryCutAnchor(capsule, anchorSource, 0, string.Empty))
                    return;
                capsule.Anchor.Source = string.Empty;
            }
            else
            {
                var lines = SplitWholeLines(anchorSource);
                var originalSource = capsule.Anchor.Source;
                var beforeAnchor = MeasureCapsule(capsule);
                RecordTruncation(capsule, new TruncationEntry("anchor", "summarized"));
                if (TryCutAnchorText(capsule, lines, SourceTruncationMarker)
                    || TryCutAnchorText(capsule, lines, string.Empty))
                    return;
                capsule.Anchor.Source = string.Empty;
                RecordTruncation(capsule, new TruncationEntry("anchor", "budget_exhausted"));
                if (MeasureCapsule(capsule) > beforeAnchor)
                {
                    capsule.Anchor.Source = originalSource;
                    capsule.OmittedTiers.RemoveAll(static entry => string.Equals(entry.Category, "anchor", StringComparison.Ordinal));
                    capsule.TruncatedCategories.RemoveAll(static category => string.Equals(category, "anchor", StringComparison.Ordinal));
                    if (capsule.TruncatedCategories.Count == 0
                        && !capsule.OmittedTiers.Any(static record => record.Reason is "budget_exhausted" or "summarized"))
                        capsule.Truncated = false;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Over() && (MeasureBytes is null || capsule.Anchor.Source.Length == 0))
            RecordTruncation(capsule, new TruncationEntry("anchor", "budget_exhausted"));
        if (!Over()) return;
        foreach (var key in capsule.InclusionReasons.Keys
                     .Where(static key => key.StartsWith("omitted_tiers_", StringComparison.Ordinal))
                     .ToList())
            capsule.InclusionReasons.Remove(key);
    }

    private bool TryCutAnchor(ContextCapsule capsule, string source, int minimum, string suffix)
    {
        var fitting = QueryPaging.LargestFittingCount(minimum, source.Length - 1, count =>
        {
            capsule.Anchor.Source = PageByteCap.Prefix(source, count) + suffix;
            return ContextCapsuleJson.Measure(capsule);
        }, Budget);
        if (fitting is not { } count)
            return false;
        capsule.Anchor.Source = PageByteCap.Prefix(source, count) + suffix;
        return true;
    }

    private bool TryCutAnchorText(ContextCapsule capsule, List<string> lines, string suffix)
    {
        var max = lines.Count - 1;
        if (max < 1)
            return false;
        var fitting = QueryPaging.LargestFittingCount(1, max, count =>
        {
            var joined = string.Join('\n', lines.Take(count));
            capsule.Anchor.Source = suffix.Length == 0 ? joined : joined + suffix;
            return MeasureCapsule(capsule);
        }, Budget);
        if (fitting is not { } kept)
            return false;
        var text = string.Join('\n', lines.Take(kept));
        capsule.Anchor.Source = suffix.Length == 0 ? text : text + suffix;
        return true;
    }

    internal static void RecordOmission(ContextCapsule capsule, TruncationEntry entry) => RecordTerminal(capsule, entry);

    internal static void RecordTruncation(ContextCapsule capsule, TruncationEntry entry)
    {
        capsule.Truncated = true;
        if (!capsule.TruncatedCategories.Contains(entry.Category))
            capsule.TruncatedCategories.Add(entry.Category);
        RecordTerminal(capsule, entry);
    }

    private static void RecordTerminal(ContextCapsule capsule, TruncationEntry entry)
    {
        var existing = capsule.OmittedTiers.FindIndex(record => string.Equals(record.Category, entry.Category, StringComparison.Ordinal));
        if (existing < 0)
            capsule.OmittedTiers.Add(entry);
        else if (!(entry.Reason == "summarized" && capsule.OmittedTiers[existing].Reason == "budget_exhausted"))
            capsule.OmittedTiers[existing] = entry;
    }

    internal static IEnumerable<(string SymbolId, string EdgeKind, string? DocumentPath)> EnumerateEmittedItems(ContextCapsule capsule)
    {
        foreach (var row in capsule.Contracts.Rows) yield return (row.symbol.symbol_id, row.relation, row.sites.Count > 0 ? row.sites[0].document : null);
        foreach (var row in capsule.DirectCallees.Rows) yield return (row.symbol.symbol_id, row.relation, row.sites.Count > 0 ? row.sites[0].document : null);
        foreach (var row in capsule.DirectCallers.Rows) yield return (row.symbol.symbol_id, row.relation, row.sites.Count > 0 ? row.sites[0].document : null);
        foreach (var row in capsule.RegisteredImplementations.Rows) yield return (row.symbol.symbol_id, row.relation, row.sites.Count > 0 ? row.sites[0].document : null);
        foreach (var row in capsule.SurroundingSource.Rows) yield return (row.symbol.symbol_id, row.relation, row.sites.Count > 0 ? row.sites[0].document : null);
        foreach (var item in capsule.RelevantTests) yield return (item.SymbolId, item.EdgeKind, item.DocumentPath);
    }

    private CapsuleAnchor BuildAnchor(ContextTierContext context, string extractorIdentity)
    {
        var info = context.GetSymbolInfo(SymbolId.Value);
        if (info == null) throw new InvalidOperationException($"Symbol '{SymbolId.Value}' not found in snapshot '{SnapshotId}'.");

        var source = context.GetDeclarationSource(SymbolId.Value) ?? string.Empty;

        return new CapsuleAnchor(SymbolId.Value, info.FullyQualifiedName ?? SymbolId.Value, info.Kind.ToString(),
            source)
        {
            Scope = Scope ?? SymbolId.Value,
            Intent = Intent.ToString().ToLowerInvariant(),
            MaxHops = MaxHops,
            SnapshotId = SnapshotId,
            AffectedProjects = [.. AffectedProjects.Distinct(StringComparer.Ordinal).OrderBy(static value => value, StringComparer.Ordinal)],
            Provenance = Provenance.CompilerProved,
            ExtractorIdentity = extractorIdentity,
            Locations = context.GetDeclarationLocations(SymbolId.Value)
        };
    }

    public static ContextCapsule ResolveAndAssemble(IEdgeStore edgeStore, IDeclarationStore declarationStore, ContextLookup lookup, ContextAssemblyOptions options, IBindingIncompletenessStore? bindingIncompletenessStore = null,
        SqliteIndexStore? snapshotStore = null, ISemanticDiffStore? semanticDiffStore = null, CancellationToken cancellationToken = default)
    {
        SymbolId resolvedSymbolId;
        if (!string.IsNullOrEmpty(lookup.SymbolArg))
        {
            resolvedSymbolId = SymbolId.Parse(lookup.SymbolArg!);
        }
        else
        {
            var resolvedId = declarationStore.NavigateToLocation(lookup.FileArg!, lookup.LineNumber!.Value, lookup.SnapshotId, options.IncludeGenerated)?.SymbolId;
            cancellationToken.ThrowIfCancellationRequested();

            if (resolvedId == null)
            {
                var gapBudget = ResolveBudget(options.Budget, null);
                // A gap capsule is a real capsule and obeys the same finalization
                // contract as any other. In particular its tiers are NOT bare `[]`:
                // under the capsule's own empty/unresolved semantics a bare `[]`
                // asserts a proved absence, and nothing was proved here : the anchor
                // itself could not be resolved. Every tier is therefore reason-coded
                // "unresolved", the snapshot that was consulted is recorded, the
                // anchor carries no evidence grade (it asserts the absence of a
                // symbol, so "compiler_proved" would be a false claim).
                var gapAnchor = new CapsuleAnchor(
                    $"file://{lookup.FileArg}:{lookup.LineNumber}",
                    $"<no symbol at {lookup.FileArg}:{lookup.LineNumber}>",
                    "gap",
                    string.Empty)
                {
                    SnapshotId = lookup.SnapshotId,
                    Intent = options.Intent.ToString().ToLowerInvariant(),
                    MaxHops = options.MaxHops,
                    Provenance = string.Empty
                };

                var gapCapsule = new ContextCapsule(gapAnchor)
                {
                    Budget = gapBudget
                };

                foreach (var tierName in SectionNames)
                    gapCapsule.OmittedTiers.Add(new TruncationEntry(tierName, "unresolved"));

                gapCapsule.InclusionReasons["omitted_tiers_unresolved"] =
                    "No symbol resolved at the requested location, so every tier is marked "
                    + "'unresolved': the relation could not be observed. It is NOT evidence that "
                    + "no such relation exists. Only tiers marked 'empty' are a proved absence.";

                gapCapsule.Uncertainties.Add(new UncertaintyGroup(
                    "location_gap",
                    1,
                    [new UncertaintyEntry(
                        [gapAnchor.SymbolId],
                        "location_gap",
                        $"No symbol found at {lookup.FileArg}:{lookup.LineNumber}. The location may be in a comment, whitespace, or within a region not represented in the index.")]));

                return gapCapsule;
            }

            resolvedSymbolId = SymbolId.Parse(resolvedId);
        }

        var assembler = new ContextAssembler
        {
            EdgeStore = edgeStore,
            DeclarationStore = declarationStore,
            BindingIncompletenessStore = bindingIncompletenessStore,
            SnapshotStore = snapshotStore,
            SemanticDiffStore = semanticDiffStore,
            SnapshotId = lookup.SnapshotId,
            SymbolId = resolvedSymbolId,
            Intent = options.Intent,
            Budget = ResolveBudget(options.Budget, resolvedSymbolId),
            MaxHops = options.MaxHops,
            IncludeGenerated = options.IncludeGenerated,
            Scope = options.Scope,
            AffectedProjects = options.AffectedProjects ?? [],
            IncludeCompletenessDetail = options.IncludeCompletenessDetail,
            SectionMode = options.SectionMode,
            Sections = options.Sections,
            MeasureBytes = options.MeasureBytes
        };
        return assembler.Assemble(cancellationToken);
    }

    private static int ResolveBudget(int? explicitBudget, SymbolId? symbolId) =>
        explicitBudget ?? (symbolId is { IsType: true } ? ContextRequest.DefaultTypeAnchorBudget : ContextRequest.DefaultBudget);
}
