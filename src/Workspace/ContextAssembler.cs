using Lurp.Handlers;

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
    CapsuleDeliveryFormat DeliveryFormat = CapsuleDeliveryFormat.Indented
);

internal sealed class ContextAssembler
{
    /// <summary>
    ///     Single registry of every tier a capsule can carry : the canonical name,
    ///     the factory that builds its builder, and the capsule collection the
    ///     builder's items are added to. <c>ResolveTierBuilder</c>, <c>TierNames</c>,
    ///     <c>AddTierToCapsule</c>, and the capsule inclusion-reason set all derive
    ///     from this registry (inclusion-reason text lives on each
    ///     <see cref="IContextTierBuilder" />). Adding a tier means: append an entry
    ///     here, add its builder (with its <c>InclusionReason</c>), and extend the
    ///     per-intent index orderings in <c>GetTierBuilders</c>.
    /// </summary>
    private static readonly (string Name, Func<ContextTierContext, IContextTierBuilder> Factory, Func<ContextCapsule, List<CapsuleItem>> Collection)[] TierBuilders =
    [
        ("contracts", static context => new ContractsTierBuilder(context), static capsule => capsule.Contracts),
        ("direct_callees", static context => new DirectCalleesTierBuilder(context), static capsule => capsule.DirectCallees),
        ("direct_callers", static context => new DirectCallersTierBuilder(context), static capsule => capsule.DirectCallers),
        ("registered_implementations", static context => new RegisteredImplementationsTierBuilder(context), static capsule => capsule.RegisteredImplementations),
        ("relevant_tests", static context => new RelevantTestsTierBuilder(context), static capsule => capsule.RelevantTests),
        ("second_degree_context", static context => new SecondDegreeContextTierBuilder(context), static capsule => capsule.SecondDegreeContext),
        ("surrounding_source", static context => new SurroundingSiblingsTierBuilder(context), static capsule => capsule.SurroundingSource)
    ];

    private static readonly Dictionary<string, (Func<ContextTierContext, IContextTierBuilder> Factory, Func<ContextCapsule, List<CapsuleItem>> Collection)> TierBuilderLookup =
        TierBuilders.ToDictionary(entry => entry.Name, entry => (entry.Factory, entry.Collection), StringComparer.Ordinal);

    /// <summary>
    ///     Every tier name a capsule can carry. Ordering here is presentation only :
    ///     the assembly priority is intent-dependent and lives in <c>GetTierBuilders</c>.
    /// </summary>
    internal static readonly string[] TierNames =
        [.. TierBuilders.Select(static entry => entry.Name)];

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
    public CapsuleDeliveryFormat DeliveryFormat { get; init; }

    public ContextCapsule Assemble(CancellationToken cancellationToken = default)
    {
        var snapshotMetadata = SnapshotStore?.LoadSnapshotMetadata(SnapshotId);
        // The spans of the anchor source, before the budget pass can cut it. The sibling tier
        // leaves out the members whose source these spans already deliver.
        var anchorSourceSpans = DeclarationStore.GetDeclarationSourceSpans(SnapshotId, [SymbolId.Value], IncludeGenerated)
            .GetValueOrDefault(SymbolId.Value) ?? [];
        var context = new ContextTierContext(EdgeStore, DeclarationStore, SnapshotId, SymbolId, MaxHops, IncludeGenerated,
            snapshotMetadata is null ? null : ProjectFacts.FromRows(snapshotMetadata.Projects), cancellationToken)
        {
            AnchorSourceSpans = anchorSourceSpans
        };
        var anchor = BuildAnchor(context, snapshotMetadata?.ExtractorVersion ?? string.Empty);
        var capsule = new ContextCapsule(anchor)
        {
            Budget = Budget
        };

        var bindingIncompleteness = BindingIncompletenessStore?.GetBindingIncompleteness(SnapshotId) ?? [];
        var observation = BindingObservation.Create(anchor, SymbolId, BindingIncompletenessStore == null,
            bindingIncompleteness, snapshotMetadata?.Projects, cancellationToken);

        // Non-tier sections (paths, topology, constraints, completeness
        // summary, inclusion reasons) are populated after the tier budgeter
        // runs. Reserve a fraction of the budget so the tier-level
        // greedy-prefix decisions do not exhaust the budget before those
        // sections are added : the CapsuleBudgetEnforcer re-measures the
        // whole artifact afterward, but the tier *selection* quality improves
        // when the budgeter knows its effective headroom.
        var nonTierReserve = Math.Min(Budget / 4, 500);
        var tiers = GetTierBuilders(context);
        var runningTotal = ContextBudgeter.Apply(capsule, tiers, Budget - nonTierReserve,
            EstimateTokens(anchor.Source), observation);
        cancellationToken.ThrowIfCancellationRequested();
        capsule.EstimatedTokens = runningTotal;

        PopulateContractSections(capsule, context, tiers, bindingIncompleteness, snapshotMetadata, observation, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var annotations = CapsuleAnnotationScope.Read(context);
        annotations.AddConstraints(capsule);

        var uncertaintyDetector = new UncertaintyDetector(EdgeStore, DeclarationStore, SnapshotId, SymbolId, IncludeGenerated, snapshotMetadata, bindingIncompleteness, cancellationToken);
        uncertaintyDetector.PopulateSuggestedVerification(capsule);
        cancellationToken.ThrowIfCancellationRequested();

        // The tier budgeter bounds tier item source; this final pass measures the
        // emitted capsule representation itself and trims/summarizes every
        // consumer-visible section (paths, topology, completeness, constraints,
        // verification, ...) against the same estimator. Run enforcement before
        // uncertainty detection so tier sections get their full budget allocation
        // before untiered metadata (uncertainties) is appended.
        var anchorCoversSiblings = tiers.OfType<SurroundingSiblingsTierBuilder>().Any(static tier => tier.AnchorCoveredCount > 0);
        CapsuleBudgetEnforcer.Enforce(capsule, Budget, [.. tiers.Select(static tier => tier.Name)], annotations, anchorCoversSiblings);

        uncertaintyDetector.PopulateUncertainties(capsule, annotations.MediatRPatterns(capsule));

        CapsuleBudgetEnforcer.StampArtifactEstimate(capsule, DeliveryFormat);

        return capsule;
    }

    private void PopulateContractSections(ContextCapsule capsule, ContextTierContext context, IReadOnlyList<IContextTierBuilder> tiers, IReadOnlyList<BindingIncompletenessRecord> bindingIncompleteness, SnapshotRow? snapshotMetadata,
        BindingObservation observation, CancellationToken cancellationToken)
    {
        // Each tier owns its inclusion-reason text; emit them in the canonical
        // registry order (TierNames) so the reason set is stable regardless of
        // the intent-dependent assembly order.
        var reasonByName = tiers.ToDictionary(static tier => tier.Name, static tier => tier.InclusionReason, StringComparer.Ordinal);
        foreach (var name in TierNames)
            if (reasonByName.TryGetValue(name, out var reason))
                capsule.InclusionReasons[name] = reason;

        // A budget_exhausted omission is only honest if it is also actionable, so the
        // capsule states the continuation in-band: a consumer holding just this capsule
        // can recover the omitted section without widening the budget and re-reading
        // everything it already has.
        //
        // The instruction is composed by CapsuleBudgetEnforcer from the omissions the
        // tier budgeter and this trim pass actually recorded, stamped before every
        // measured estimate so its own cost is always counted. It promises
        // --tier=<category> only for the tier-builder tiers the CLI can serve; sections
        // that are budget-governed but not fetchable (likely_change_sites,
        // affected_public_surfaces) are named with the only honest recovery: re-running
        // with a larger --content-budget.

        var reachability = new ImpactReachability(EdgeStore, SnapshotId, DeclarationStore);
        var incoming = reachability.Trace(SymbolId.Value, ImpactDirection.Upstream, MaxHops, ImpactReachability.DefaultTraversalKinds, cancellationToken: cancellationToken);
        var outgoing = reachability.Trace(SymbolId.Value, ImpactDirection.Downstream, MaxHops, ImpactReachability.DefaultTraversalKinds, cancellationToken: cancellationToken);
        capsule.IncomingPaths.AddRange(incoming.WitnessLeafPaths());
        capsule.OutgoingPaths.AddRange(outgoing.WitnessLeafPaths());
        reachability.PopulateSites(
            capsule.IncomingPaths.Concat(capsule.OutgoingPaths).SelectMany(static path => path.Hops));
        // Read the anchor's causes once per capsule rather than per trace.
        var semanticCauses = SemanticDiffStore?.GetSemanticChangesForSymbol(SnapshotId, SymbolId.Value) ?? [];
        capsule.SemanticCauses.AddRange(semanticCauses.Select(SemanticCauseJson.From));

        // The current topology is the union of incoming_paths and outgoing_paths.
        // Those collections are serialized once above; the reference summary
        // preserves the topology meaning (direction, path and hop counts)
        // without duplicating the path data.
        var totalHops = capsule.IncomingPaths.Sum(path => path.Hops.Count)
                        + capsule.OutgoingPaths.Sum(path => path.Hops.Count);
        capsule.Topology = new CapsuleTopology(
            new CapsuleTopologyReference(
                "see incoming_paths",
                "see outgoing_paths",
                incoming.Symbols.Count,
                outgoing.Symbols.Count,
                capsule.IncomingPaths.Count,
                capsule.OutgoingPaths.Count,
                totalHops));

        AddChangeSites(capsule, [capsule.Anchor.Locations], "anchor", 0, capsule.Anchor.SymbolId);
        AddItemChangeSites(capsule, capsule.DirectCallers, "direct caller", 1);
        AddItemChangeSites(capsule, capsule.RegisteredImplementations, "composition point", 2);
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

        // A surface is a reference to the anchor or to an item of another tier. Its source is
        // already in the capsule there, so the reference carries none.
        IEnumerable<CapsuleSurfaceReference> candidates =
        [
            CapsuleSurfaceReference.FromAnchor(capsule.Anchor),
            .. capsule.Contracts.Select(static item => CapsuleSurfaceReference.FromItem(item, "contracts")),
            .. capsule.DirectCallers.Select(static item => CapsuleSurfaceReference.FromItem(item, "direct_callers")),
            .. capsule.RegisteredImplementations.Select(static item => CapsuleSurfaceReference.FromItem(item, "registered_implementations"))
        ];
        var projects = snapshotMetadata != null ? ProjectFacts.FromRows(snapshotMetadata.Projects) : null;
        var surfaceIds = new HashSet<string>(StringComparer.Ordinal);
        var missingFriendFacts = false;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!surfaceIds.Add(candidate.SymbolId) || context.GetSymbolInfo(candidate.SymbolId) is not { } info)
                continue;

            var metadata = context.GetSymbolMetadata(candidate.SymbolId);
            var exposed = PublicSurface.IsExposed(SymbolMetadata.GetString(metadata, SymbolMetadataKeys.Accessibility),
                SymbolMetadata.GetString(metadata, SymbolMetadataKeys.EffectiveAccessibility),
                MetadataReferenceIdentity.SimpleName(info.SymbolId.AssemblyIdentity), projects);
            if (exposed == true)
                capsule.AffectedPublicSurfaces.Add(candidate);
            else if (exposed == null)
                missingFriendFacts = true;
        }

        if (capsule.AffectedPublicSurfaces.Count == 0)
        {
            var reason = observation.IsUnobservable(TierBindingScope.CallerProjects) || missingFriendFacts ? "unresolved" : "empty";
            capsule.OmittedTiers.Add(new TruncationEntry("affected_public_surfaces", reason));
        }

        if (capsule.OmittedTiers.Any(entry => entry.Reason == "unresolved"))
            capsule.InclusionReasons["omitted_tiers_unresolved"] =
                observation.Explain(missingFriendFacts && capsule.AffectedPublicSurfaces.Count == 0);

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

    private void AddItemChangeSites(ContextCapsule capsule, IEnumerable<CapsuleItem> items, string role, int rank)
    {
        foreach (var item in items)
            if (item.DocumentPath != null)
                AddChangeSite(capsule, item.DocumentPath, rank, role, item.SymbolId);
    }

    private void AddChangeSites(ContextCapsule capsule, IEnumerable<List<DeclarationLocation>> locationGroups, string role, int rank, string symbolId)
    {
        foreach (var location in locationGroups.SelectMany(static locations => locations))
            AddChangeSite(capsule, location.DocumentPath, rank, role, symbolId);
    }

    private void AddChangeSite(ContextCapsule capsule, string path, int rank, string role, string symbolId)
    {
        if (!_changeSiteKeys.Add($"{path}\u0001{role}\u0001{symbolId}"))
            return;
        capsule.LikelyChangeSites.Add(new LikelyChangeSite(path, rank, role, symbolId));
    }

    private List<IContextTierBuilder> GetTierBuilders(ContextTierContext context)
    {
        // Per-intent assembly priority is expressed as an ordering of indices
        // into TierBuilders, so tier names themselves live in exactly one place
        // (the TierBuilders registry). The base order (Inspect / default) is the
        // registry order; other intents only permute those references.
        // TierBuilders index reference:
        //   0 contracts            3 registered_implementations   6 surrounding_source
        //   1 direct_callees       4 relevant_tests
        //   2 direct_callers       5 second_degree_context
        var order = Intent switch
        {
            ContextIntent.Modify => new[] { 0, 2, 3, 4, 1, 5, 6 },
            ContextIntent.Diagnose => new[] { 2, 3, 0, 1, 4, 5, 6 },
            _ => new[] { 0, 1, 2, 3, 4, 5, 6 }
        };

        var tiers = order.Select(index => TierBuilders[index].Name).ToArray();

        if (!SymbolId.IsType)
            return ResolveInOrder(context, tiers);

        // Types favour their surrounding declarations over tests: swap the
        // two tiers' positions wherever the intent placed them.
        var rt = Array.IndexOf(tiers, "relevant_tests");
        var ss = Array.IndexOf(tiers, "surrounding_source");
        if (rt >= 0 && ss >= 0)
        {
            tiers[rt] = "surrounding_source";
            tiers[ss] = "relevant_tests";
        }

        return ResolveInOrder(context, tiers);
    }

    private static List<IContextTierBuilder> ResolveInOrder(ContextTierContext context, params string[] tierNames)
    {
        return [.. tierNames.Select(name => ResolveTierBuilder(context, name)!)];
    }

    internal static IContextTierBuilder? ResolveTierBuilder(ContextTierContext context, string tierName)
    {
        return TierBuilderLookup.TryGetValue(tierName, out var entry) ? entry.Factory(context) : null;
    }

    /// <summary>
    ///     Builds one tier on its own, outside the capsule budget, and returns a page of it.
    ///     This exists because a capsule that reports a tier as <c>budget_exhausted</c>
    ///     previously left the consumer no way to act on that admission except to widen the
    ///     whole budget and re-read the entire capsule to recover one section. The tier is
    ///     rebuilt from the same immutable snapshot by the same builder, so a page fetched
    ///     this way is the same evidence the capsule would have carried : it is bounded by
    ///     <paramref name="limit" /> rather than by the capsule's token budget, because the
    ///     caller asked for exactly this one section.
    /// </summary>
    internal static CapsuleTierPage BuildTierPage(
        IEdgeStore edgeStore,
        IDeclarationStore declarationStore,
        SqliteIndexStore snapshotStore,
        string snapshotId,
        SymbolId symbolId,
        string tierName,
        int maxHops,
        bool includeGenerated,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = declarationStore.GetSymbolInfo(symbolId.Value, snapshotId)
                   ?? throw new InvalidOperationException($"Symbol '{symbolId.Value}' not found in snapshot '{snapshotId}'.");

        var snapshotMetadata = snapshotStore.LoadSnapshotMetadata(snapshotId);
        var context = new ContextTierContext(edgeStore, declarationStore, snapshotId, symbolId, maxHops, includeGenerated,
            snapshotMetadata is null ? null : ProjectFacts.FromRows(snapshotMetadata.Projects), cancellationToken);
        var builder = ResolveTierBuilder(context, tierName)
                      ?? throw new ArgumentException($"Unknown tier '{tierName}'. Valid tiers: {string.Join(", ", TierNames)}.");

        var items = builder.Build();
        var page = items.Skip(offset).Take(limit).ToList();

        return new CapsuleTierPage(
            tierName,
            symbolId.Value,
            info.FullyQualifiedName ?? symbolId.Value,
            info.Kind.ToString(),
            items.Count,
            offset,
            page,
            offset + page.Count < items.Count,
            offset + page.Count < items.Count ? PageEnds.Limit : null);
    }

    /// <summary>Ends the source of a tier item that alone does not fit in a page.</summary>
    internal const string PageSourceTruncationMarker =
        "\n// … source truncated to fit the page; read the whole declaration with get-source (CLI) or lurp_get_source (MCP) …";

    /// <summary>
    ///     Cuts a tier page to the items that fit in <see cref="PageByteCap.MaxBytes" />, as
    ///     <paramref name="measureBytes" /> measures the caller's surface, and sets
    ///     <see cref="CapsuleTierPage.PageEnd" /> to <c>size</c> when the cap ended the page.
    ///     When the first item alone does not fit, the page carries that one item with its
    ///     source cut and <see cref="PageSourceTruncationMarker" /> appended, so the cursor
    ///     still moves on.
    /// </summary>
    internal static CapsuleTierPage FitTierPage(CapsuleTierPage page, Func<CapsuleTierPage, int> measureBytes)
    {
        bool Fits(CapsuleTierPage candidate) => PageByteCap.Fits(measureBytes(candidate));

        CapsuleTierPage Cut(int count) => count == page.Items.Count
            ? page
            : page with { Items = page.Items.Take(count).ToList(), HasMore = true, PageEnd = PageEnds.Size };

        if (page.Items.Count == 0)
            return page;

        var count = PageByteCap.LargestFitting(1, page.Items.Count, n => Fits(Cut(n)));
        if (count is { } fitting)
            return Cut(fitting);

        var single = Cut(1);
        var first = page.Items[0];
        if (string.IsNullOrEmpty(first.Source))
            return single;

        var source = first.Source;
        CapsuleTierPage Bounded(int length) => single with
        {
            Items = [first.WithSource(PageByteCap.Prefix(source, length) + PageSourceTruncationMarker)]
        };

        return Bounded(PageByteCap.LargestFitting(0, source.Length - 1, length => Fits(Bounded(length))) ?? 0);
    }

    internal static IEnumerable<CapsuleItem> EnumerateTierItems(ContextCapsule capsule) =>
        TierBuilders.SelectMany(entry => entry.Collection(capsule));

    internal static List<CapsuleItem>? GetTierItems(ContextCapsule capsule, string tierName) =>
        TierBuilderLookup.TryGetValue(tierName, out var entry) ? entry.Collection(capsule) : null;

    internal static void AddTierToCapsule(ContextCapsule capsule, string tierName, List<CapsuleItem> items)
    {
        GetTierItems(capsule, tierName)?.AddRange(items);
    }

    private CapsuleAnchor BuildAnchor(ContextTierContext context, string extractorIdentity)
    {
        var info = context.GetSymbolInfo(SymbolId.Value);
        if (info == null) throw new InvalidOperationException($"Symbol '{SymbolId.Value}' not found in snapshot '{SnapshotId}'.");

        var source = DeclarationStore.GetSymbolSource(SymbolId.Value, SnapshotId, ViewKind.Declaration, IncludeGenerated);
        source ??= string.Empty;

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
            Locations = DeclarationStore.GetDeclarationLocations(SymbolId.Value, SnapshotId, IncludeGenerated)
        };
    }

    /// <summary>
    ///     Model-neutral size hint: characters per token. Lurp ships no tokenizer.
    ///     Measured once on eNoteV2 capsules (whole file, 2026-10-02): OpenAI
    ///     o200k_base 3.82-4.02, cl100k_base 3.86-4.08; DeepSeek V4.1-Flash and V3
    ///     3.17-3.51. 3 sits below every measured value, so estimates err large,
    ///     which is the safe side for a context window.
    /// </summary>
    internal const int CharsPerToken = 3;

    internal static int EstimateTokens(string? text)
    {
        return (text ?? string.Empty).Length / CharsPerToken;
    }

    /// <summary>
    ///     Estimates the token cost of one tier item, charging a small framing
    ///     constant for path-only items that carry no source. The anchor pass
    ///     keeps the string overload (a null anchor source costs nothing: the
    ///     anchor carries no JSON framing), but tier selection must not treat a
    ///     source-less item as free — a path-heavy tier would otherwise leapfrog
    ///     a source-bearing tier at the selection boundary.
    /// </summary>
    internal static int EstimateTokens(CapsuleItem item)
    {
        if (!string.IsNullOrEmpty(item.Source))
            return item.Source!.Length / CharsPerToken;

        // Framing estimate for a path-only item: path + FQN + provenance +
        // edge_kind + coordinates + inclusion_reason, matching the JSON
        // envelope emitted by CapsuleBudgetEnforcer's serializer. Keep the
        // constant conservative so it bounds tier selection without
        // starving low-priority tiers that legitimately carry small sources.
        const int PathOnlyFramingChars = 160; // ~53 tokens
        return PathOnlyFramingChars / CharsPerToken;
    }

    public static ContextCapsule ResolveAndAssemble(IEdgeStore edgeStore, IDeclarationStore declarationStore, ContextLookup lookup, ContextAssemblyOptions options, IBindingIncompletenessStore? bindingIncompletenessStore = null,
        SqliteIndexStore? snapshotStore = null, ISemanticDiffStore? semanticDiffStore = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(lookup.SymbolArg))
        {
            var symbolId = SymbolId.Parse(lookup.SymbolArg!);
            var assembler = new ContextAssembler
            {
                EdgeStore = edgeStore,
                DeclarationStore = declarationStore,
                BindingIncompletenessStore = bindingIncompletenessStore,
                SnapshotStore = snapshotStore,
                SemanticDiffStore = semanticDiffStore,
                SnapshotId = lookup.SnapshotId,
                SymbolId = symbolId,
                Intent = options.Intent,
                Budget = ResolveBudget(options.Budget, symbolId),
                MaxHops = options.MaxHops,
                IncludeGenerated = options.IncludeGenerated,
                Scope = options.Scope,
                AffectedProjects = options.AffectedProjects ?? [],
                IncludeCompletenessDetail = options.IncludeCompletenessDetail,
                DeliveryFormat = options.DeliveryFormat
            };
            return assembler.Assemble(cancellationToken);
        }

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
            // symbol, so "compiler_proved" would be a false claim), and the
            // budget enforcer settles estimated_tokens the same way it does
            // everywhere else.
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

            foreach (var tierName in TierNames)
                gapCapsule.OmittedTiers.Add(new TruncationEntry(tierName, "unresolved"));

            gapCapsule.InclusionReasons["omitted_tiers_unresolved"] =
                "No symbol resolved at the requested location, so every tier is marked "
                + "'unresolved': the relation could not be observed. It is NOT evidence that "
                + "no such relation exists. Only tiers marked 'empty' are a proved absence.";

            CapsuleBudgetEnforcer.Enforce(gapCapsule, gapBudget, TierNames);

            gapCapsule.Uncertainties.Add(new UncertaintyEntry(
                [gapAnchor.SymbolId],
                "location_gap",
                $"No symbol found at {lookup.FileArg}:{lookup.LineNumber}. The location may be in a comment, whitespace, or within a region not represented in the index."));

            CapsuleBudgetEnforcer.StampArtifactEstimate(gapCapsule, options.DeliveryFormat);

            return gapCapsule;
        }

        var resolvedSymbolId = SymbolId.Parse(resolvedId);
        var resolvedAssembler = new ContextAssembler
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
            DeliveryFormat = options.DeliveryFormat
        };
        return resolvedAssembler.Assemble(cancellationToken);
    }

    private static int ResolveBudget(int? explicitBudget, SymbolId? symbolId) =>
        explicitBudget ?? (symbolId is { IsType: true } ? ContextRequest.DefaultTypeAnchorBudget : ContextRequest.DefaultBudget);
}
