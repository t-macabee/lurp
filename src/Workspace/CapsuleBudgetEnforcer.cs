using System.Globalization;
using System.Text.Json;

namespace Lurp.Workspace;

// The tier budgeter bounds tier-item source against the same estimate; this
// final pass applies the architecture's greedy priority policy across every
// counted section. The budget measures CONTENT the agent consumes: anchor and
// item source, plus the serialized weight of the substantive non-source
// sections (paths, semantic causes, constraints, inclusion reasons, likely
// change sites, topology, completeness, suggested verification, affected public
// surfaces). Per-item identity framing (symbol ids, fully-qualified names, edge
// kinds, provenance, coordinates) is navigation metadata and is not counted as
// content. `uncertainties` and `suggested_verification` are bounded inside
// the reserve before this pass and are counted here.
//
// Only when the residual non-anchor content alone still exceeds the budget is
// the overflow declared with budget_exhausted. estimated_tokens is set to the
// settled CONTENT measure of the capsule: the serialized artifact is larger,
// because per-item identity and provenance framing is uncounted navigation
// metadata; the whole-artifact figure is reported separately as
// estimated_artifact_tokens.
//
// omitted_tiers carries exactly ONE terminal record per category: a later trim
// of a category supersedes its earlier record in place, so the list describes
// the settled capsule rather than the history of how it settled. The one
// exception: summarized never supersedes budget_exhausted, because a tier cut
// to a prefix still misses items after its kept item source is bounded.
internal static class CapsuleBudgetEnforcer
{
    private static readonly string[] PublicSurfaceFeederTiers =
        ["contracts", "direct_callers", "registered_implementations"];

    private const int MaxBoundPaths = 3;
    private const int MaxBoundCauses = 10;
    private const int MaxItemSourceChars = 800;
    private const string SourceTruncationMarker = "\n// … source truncated by token budget …";

    private static readonly JsonSerializerOptions SectionOptions = LurpJsonOptions.CompactIgnoreNull;

    /// <param name="anchorCoversSiblings">
    ///     True when <c>surrounding_source</c> left out siblings because the anchor source holds
    ///     them. If the anchor source is then cut, those siblings are no longer delivered, so the
    ///     record of the tier becomes <c>budget_exhausted</c> and the recovery instruction offers
    ///     a tier fetch.
    /// </param>
    internal static void Enforce(ContextCapsule capsule, int budget, IReadOnlyList<string> tierPriority,
        CapsuleAnnotationScope? annotations = null, bool anchorCoversSiblings = false,
        UncertaintyDetector? detector = null, CancellationToken cancellationToken = default)
    {
        void ThrowIfCancelled()
        {
            cancellationToken.ThrowIfCancellationRequested();
            detector?.CancellationToken.ThrowIfCancellationRequested();
        }

        var reserveTokens = Math.Min(Math.Max(0, budget) / 4, 500);
        var trimmer = new SectionTrimmer(capsule);

        bool Finalize(bool membershipChanged)
        {
            ThrowIfCancelled();
            if (membershipChanged)
            {
                annotations?.RetainConstraints(capsule);
                if (detector != null)
                    RefreshReserveLists(capsule, annotations, detector, reserveTokens);
            }

            ThrowIfCancelled();
            SettlePublicSurfaces(capsule);
            ComposeRecoveryInstruction(capsule, tierPriority);
            ThrowIfCancelled();
            var estimate = Measure(capsule);
            capsule.EstimatedTokens = estimate;
            return estimate <= budget;
        }

        ThrowIfCancelled();

        if (Finalize(membershipChanged: false))
            return;

        if (PathBoundStep(capsule.IncomingPaths)(capsule))
        {
            RecordTruncation(capsule, new TruncationEntry("incoming_paths", "summarized"));
            if (Finalize(membershipChanged: true))
                return;
        }

        if (PathBoundStep(capsule.OutgoingPaths)(capsule))
        {
            RecordTruncation(capsule, new TruncationEntry("outgoing_paths", "summarized"));
            if (Finalize(membershipChanged: true))
                return;
        }

        if (CauseBoundStep(capsule.SemanticCauses)(capsule))
        {
            RecordTruncation(capsule, new TruncationEntry("semantic_causes", "summarized"));
            if (Finalize(membershipChanged: false))
                return;
        }

        foreach (var name in tierPriority.Reverse())
        {
            var items = ContextAssembler.GetTierItems(capsule, name);
            if (items == null)
                continue;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                ThrowIfCancelled();
                var item = items[i];
                if (item.Source == null || item.Source.Length <= MaxItemSourceChars)
                    continue;
                items[i] = BoundItemSource(item, MaxItemSourceChars);
                RecordTruncation(capsule, new TruncationEntry(name, "summarized"));
                if (Finalize(membershipChanged: false))
                    return;
            }
        }

        while (trimmer.TrimNext() is { } trimmed)
        {
            ThrowIfCancelled();
            RecordTruncation(capsule, trimmed.Entry);
            if (Finalize(trimmed.MembershipChanged))
                return;
        }

        foreach (var name in tierPriority.Reverse())
        {
            var items = ContextAssembler.GetTierItems(capsule, name);
            if (items == null)
                continue;
            while (items.Count > 0)
            {
                ThrowIfCancelled();
                items.RemoveAt(items.Count - 1);
                RecordTruncation(capsule, new TruncationEntry(name, "budget_exhausted"));
                if (Finalize(membershipChanged: true))
                    return;
            }
        }

        ThrowIfCancelled();
        var siblingsMarked = false;
        var anchorRecorded = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ComposeRecoveryInstruction(capsule, tierPriority);
            var allowed = AllowedAnchorChars(capsule, budget);
            var effectiveAllowed = siblingsMarked
                ? Math.Min(allowed, capsule.Anchor.Source.Length - 1)
                : allowed;
            if (capsule.Anchor.Source.Length <= effectiveAllowed)
                break;
            if (!anchorRecorded)
            {
                if (anchorCoversSiblings && !siblingsMarked)
                {
                    MarkSiblingsCut(capsule);
                    siblingsMarked = true;
                }
                RecordTruncation(capsule, new TruncationEntry("anchor", "summarized"));
                anchorRecorded = true;
                continue;
            }

            BoundAnchorSourceToFit(capsule, effectiveAllowed);
            break;
        }

        ThrowIfCancelled();
        capsule.EstimatedTokens = Measure(capsule);
        if (capsule.EstimatedTokens > budget)
            RecordTruncation(capsule, new TruncationEntry("anchor", "budget_exhausted"));
        ComposeRecoveryInstruction(capsule, tierPriority);
        ThrowIfCancelled();
        capsule.EstimatedTokens = Measure(capsule);
    }

    private static void RefreshReserveLists(ContextCapsule capsule, CapsuleAnnotationScope? annotations,
        UncertaintyDetector detector, int reserveTokens)
    {
        var previousWarnings = capsule.Uncertainties.Count;
        var previousVerification = capsule.SuggestedVerification.Count;

        var eligibleUncertainties = detector.ComputeUncertainties(capsule,
            annotations?.MediatRPatterns(capsule) ?? []);
        var eligibleVerification = detector.ComputeSuggestedVerification(capsule);

        var warningCandidates = eligibleUncertainties.Take(previousWarnings).ToList();
        var verificationCandidates = eligibleVerification.Take(previousVerification).ToList();
        ApplyReserveBounds(capsule, warningCandidates, verificationCandidates,
            eligibleUncertainties.Count, eligibleVerification.Count, reserveTokens, detector.CancellationToken);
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

    internal static void BoundReserveLists(ContextCapsule capsule, int reserveTokens,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ApplyReserveBounds(capsule, capsule.Uncertainties.ToList(), capsule.SuggestedVerification.ToList(),
            capsule.Uncertainties.Count, capsule.SuggestedVerification.Count, reserveTokens, cancellationToken);
    }

    private static void ApplyReserveBounds(ContextCapsule capsule,
        List<UncertaintyEntry> warningCandidates, List<VerificationSuggestion> verificationCandidates,
        int eligibleWarnings, int eligibleVerification, int reserveTokens,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var totalAllowance = 3L * Math.Max(0, reserveTokens);
        var warningMarginals = EntryMarginals(warningCandidates);
        var verificationMarginals = EntryMarginals(verificationCandidates);
        var mandatoryFirst = warningCandidates.Count > 0
            && string.Equals(warningCandidates[0].RelationshipKind, "location_gap", StringComparison.Ordinal);

        var warnings = Prefix(warningMarginals, (totalAllowance + 1) / 2, mandatoryFirst);
        var verification = Prefix(verificationMarginals, totalAllowance / 2, mandatoryFirst: false);
        var unused = Math.Max(0, totalAllowance - warnings.Used - verification.Used);
        warnings = Extend(warningMarginals, warnings, ref unused);
        verification = Extend(verificationMarginals, verification, ref unused);

        cancellationToken.ThrowIfCancellationRequested();
        capsule.Uncertainties.Clear();
        capsule.Uncertainties.AddRange(warningCandidates.Take(warnings.Kept));
        capsule.UncertaintiesOmitted = Math.Max(0, eligibleWarnings - warnings.Kept);
        SyncReserveRecord(capsule, "uncertainties", capsule.UncertaintiesOmitted > 0);

        capsule.SuggestedVerification.Clear();
        capsule.SuggestedVerification.AddRange(verificationCandidates.Take(verification.Kept));
        SyncReserveRecord(capsule, "suggested_verification", verification.Kept < eligibleVerification);
    }

    private static long[] EntryMarginals<T>(IReadOnlyList<T> entries)
    {
        var marginals = new long[entries.Count];
        for (var index = 0; index < entries.Count; index++)
            marginals[index] = SerializedChars(entries[index]) + (index == 0 ? 0 : 1);
        return marginals;
    }

    private static (int Kept, long Used) Prefix(long[] marginals, long allowance, bool mandatoryFirst)
    {
        var kept = 0;
        long used = 0;
        while (kept < marginals.Length && used + marginals[kept] <= allowance)
        {
            used += marginals[kept];
            kept++;
        }

        if (mandatoryFirst && kept == 0 && marginals.Length > 0)
        {
            kept = 1;
            used = marginals[0];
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

    private static void ComposeRecoveryInstruction(ContextCapsule capsule, IReadOnlyList<string> tierPriority)
    {
        var fetchableOmitted = false;
        var droppedOmitted = false;
        var shortenedOmitted = false;
        foreach (var entry in capsule.OmittedTiers)
        {
            if (tierPriority.Contains(entry.Category, StringComparer.Ordinal))
            {
                if (entry.Reason is "budget_exhausted" or "summarized")
                    fetchableOmitted = true;
            }
            else if (entry.Reason == "budget_exhausted")
                droppedOmitted = true;
            else if (entry.Reason == "summarized")
                shortenedOmitted = true;
        }

        if (!fetchableOmitted && !droppedOmitted && !shortenedOmitted)
        {
            capsule.InclusionReasons.Remove("omitted_tiers_budget_exhausted");
            return;
        }

        var parts = new List<string>();
        if (fetchableOmitted)
            parts.Add("Fetch an omitted tier for this anchor on its own, unbudgeted, and follow next_cursor for further pages.");
        if (droppedOmitted)
            parts.Add("Sections not served by a tier fetch were dropped to fit the budget; request a larger content budget to retain them.");
        if (shortenedOmitted)
            parts.Add("Some sections not served by a tier fetch were shortened to fit the budget; request a larger content budget to retain them in full.");

        capsule.InclusionReasons["omitted_tiers_budget_exhausted"] = string.Join(" ", parts);
    }

    /// <summary>
    ///     Records the whole-serialization estimate the consumer needs to size a
    ///     context window. It is deliberately NOT the budget basis: budgeting on
    ///     the whole serialization was measured to gut tier content at realistic
    ///     budgets. The field is part of the document it measures, so its own
    ///     digits change the length; iterate to a fixed point, and accept the
    ///     last value if the length oscillates across a digit boundary (the
    ///     residual error is one character, far below one token). The estimate
    ///     measures the capsule in the delivery format of the surface that emits it.
    /// </summary>
    internal static void StampArtifactEstimate(ContextCapsule capsule, CapsuleDeliveryFormat format,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var estimate = ContextAssembler.EstimateTokens(ContextCapsuleJson.Serialize(capsule, format));
            if (estimate == capsule.EstimatedArtifactTokens)
                return;
            capsule.EstimatedArtifactTokens = estimate;
        }
    }

    /// <summary>
    ///     Content measure of the capsule: the source text of the anchor and
    ///     every item, plus the serialized weight of the substantive non-source
    ///     sections. Per-item identity framing is not counted.
    /// </summary>
    internal static int Measure(ContextCapsule capsule)
    {
        return (int)(MeasureChars(capsule) / ContextAssembler.CharsPerToken);
    }

    private static long MeasureChars(ContextCapsule capsule)
    {
        var chars = SourceChars(capsule.Anchor.Source);
        chars += SectionSourceChars(capsule.Contracts);
        chars += SectionSourceChars(capsule.DirectCallees);
        chars += SectionSourceChars(capsule.DirectCallers);
        chars += SectionSourceChars(capsule.RegisteredImplementations);
        chars += SectionSourceChars(capsule.RelevantTests);
        chars += SectionSourceChars(capsule.SecondDegreeContext);
        chars += SectionSourceChars(capsule.SurroundingSource);
        chars += SerializedChars(capsule.AffectedPublicSurfaces);
        chars += SerializedChars(capsule.IncomingPaths);
        chars += SerializedChars(capsule.OutgoingPaths);
        // The causes were part of the path sections before B60; they stay in the measure.
        chars += SerializedChars(capsule.SemanticCauses);
        chars += SerializedChars(capsule.Constraints);
        chars += SerializedChars(capsule.InclusionReasons);
        chars += SerializedChars(capsule.LikelyChangeSites);
        chars += SerializedChars(capsule.Topology);
        chars += SerializedChars(capsule.Completeness);
        chars += SerializedChars(capsule.SuggestedVerification);
        chars += SerializedChars(capsule.Uncertainties);
        chars += capsule.UncertaintiesOmitted.ToString(CultureInfo.InvariantCulture).Length;
        return chars;
    }

    /// <summary>
    ///     Last-resort trim: bounds the anchor's own source to
    ///     <paramref name="allowed" /> characters, keeping the truncation marker
    ///     whenever it fits so the bounded source declares its own truncation
    ///     the same way tier item sources do. Returns false when the anchor
    ///     already fits and the overage is residual non-anchor content.
    /// </summary>
    private static bool BoundAnchorSourceToFit(ContextCapsule capsule, int allowed)
    {
        var source = capsule.Anchor.Source;
        if (source.Length <= allowed)
            return false;

        var keepsMarker = allowed >= SourceTruncationMarker.Length;
        var contentChars = keepsMarker ? allowed - SourceTruncationMarker.Length : allowed;
        capsule.Anchor.Source = string.Concat(PageByteCap.Prefix(source, contentChars), keepsMarker ? SourceTruncationMarker : string.Empty);
        return true;
    }

    private static int AllowedAnchorChars(ContextCapsule capsule, int budget)
    {
        var otherChars = MeasureChars(capsule) - capsule.Anchor.Source.Length;
        return (int)Math.Clamp(3L * budget + 2 - otherChars, 0, int.MaxValue);
    }

    /// <summary>
    ///     Records <c>surrounding_source</c> as <c>budget_exhausted</c>. It supersedes
    ///     <c>empty</c> and <c>unresolved</c>: the siblings were observed, and the budget drops
    ///     them. The <c>unresolved</c> explanation leaves with the last record that it explains.
    /// </summary>
    private static void MarkSiblingsCut(ContextCapsule capsule)
    {
        RecordTruncation(capsule, new TruncationEntry("surrounding_source", "budget_exhausted"));
        if (!capsule.OmittedTiers.Any(static entry => entry.Reason == "unresolved"))
            capsule.InclusionReasons.Remove("omitted_tiers_unresolved");
    }

    private static long SourceChars(string? text)
    {
        return (text ?? string.Empty).Length;
    }

    private static long SectionSourceChars(IEnumerable<CapsuleItem> items)
    {
        return items.Sum(static item => (long)ContextAssembler.ItemChars(item));
    }

    private static long SerializedChars<T>(T value)
    {
        return JsonSerializer.Serialize(value, SectionOptions).Length;
    }

    internal static bool PublicSurfaceFeederCut(ContextCapsule capsule) =>
        PublicSurfaceFeederTiers.Any(feeder => capsule.OmittedTiers.Any(entry =>
            string.Equals(entry.Category, feeder, StringComparison.Ordinal) && entry.Reason == "budget_exhausted"));

    private static void SettlePublicSurfaces(ContextCapsule capsule)
    {
        if (!PublicSurfaceFeederCut(capsule))
            return;

        if (capsule.AffectedPublicSurfaces.Count > 0)
        {
            var holders = new Dictionary<string, CapsuleSurfaceReference>(StringComparer.Ordinal)
            {
                [capsule.Anchor.SymbolId] = CapsuleSurfaceReference.FromAnchor(capsule.Anchor)
            };
            AddSurfaceHolders(holders, capsule.Contracts, "contracts");
            AddSurfaceHolders(holders, capsule.DirectCallers, "direct_callers");
            AddSurfaceHolders(holders, capsule.RegisteredImplementations, "registered_implementations");

            for (var index = capsule.AffectedPublicSurfaces.Count - 1; index >= 0; index--)
            {
                if (holders.TryGetValue(capsule.AffectedPublicSurfaces[index].SymbolId, out var holder))
                    capsule.AffectedPublicSurfaces[index] = holder;
                else
                    capsule.AffectedPublicSurfaces.RemoveAt(index);
            }
        }

        var existing = capsule.OmittedTiers.FindIndex(record =>
            string.Equals(record.Category, "affected_public_surfaces", StringComparison.Ordinal));
        if (existing < 0 || capsule.OmittedTiers[existing].Reason != "budget_exhausted")
            RecordTruncation(capsule, new TruncationEntry("affected_public_surfaces", "budget_exhausted"));

        if (!capsule.OmittedTiers.Any(static entry => entry.Reason == "unresolved"))
            capsule.InclusionReasons.Remove("omitted_tiers_unresolved");
    }

    private static void AddSurfaceHolders(Dictionary<string, CapsuleSurfaceReference> holders,
        List<CapsuleItem> items, string tierName)
    {
        foreach (var item in items)
            holders.TryAdd(item.SymbolId, CapsuleSurfaceReference.FromItem(item, tierName));
    }

    internal static void RecordOmission(ContextCapsule capsule, TruncationEntry entry)
    {
        RecordTerminal(capsule, entry);
    }

    internal static void RecordTruncation(ContextCapsule capsule, TruncationEntry entry)
    {
        capsule.Truncated = true;
        if (!capsule.TruncatedCategories.Contains(entry.Category))
            capsule.TruncatedCategories.Add(entry.Category);

        RecordTerminal(capsule, entry);
    }

    private static void RecordTerminal(ContextCapsule capsule, TruncationEntry entry)
    {
        // One terminal record per category. A category can be trimmed more
        // than once (bounded, then cleared), and a chronological log of those
        // steps forces the consumer to reconstruct which record is current.
        // The later record supersedes the earlier one in place, so ordering
        // stays deterministic and the list always describes the emitted state.
        // Exception: summarized never supersedes budget_exhausted. A tier that the
        // budgeter cut to a prefix still misses items after its kept item source is
        // bounded, and summarized would claim that no item is missing.
        var existing = capsule.OmittedTiers.FindIndex(record => string.Equals(record.Category, entry.Category, StringComparison.Ordinal));
        if (existing < 0)
            capsule.OmittedTiers.Add(entry);
        else if (!(entry.Reason == "summarized" && capsule.OmittedTiers[existing].Reason == "budget_exhausted"))
            capsule.OmittedTiers[existing] = entry;
    }

    // Dropped, not zeroed. A retained topology whose counts are all zero
    // reads as "no incoming or outgoing references" : a positive claim, and a
    // false one beside a populated directCallers tier. Absence plus the
    // omitted_tiers record says what is true: the section was not emitted.
    private static Func<ContextCapsule, bool> TopologyResetStep(ContextCapsule capsule)
    {
        return _ =>
        {
            if (capsule.Topology == null)
                return false;
            capsule.Topology = null;
            return true;
        };
    }

    private static Func<ContextCapsule, bool> CompletenessDropDetailStep(ContextCapsule capsule)
    {
        return _ =>
        {
            if (capsule.Completeness == null || capsule.Completeness.BindingIncompleteness.Count == 0)
                return false;
            capsule.Completeness.BindingIncompleteness.Clear();
            return true;
        };
    }

    private static Func<ContextCapsule, bool> CompletenessDropStep(ContextCapsule capsule)
    {
        return _ =>
        {
            if (capsule.Completeness == null)
                return false;
            capsule.Completeness = null;
            return true;
        };
    }

    private static Func<ContextCapsule, bool> ClearStep<T>(List<T> items)
    {
        return _ =>
        {
            if (items.Count == 0)
                return false;
            items.Clear();
            return true;
        };
    }

    // The omitted_tiers_* entries are how a consumer interprets and recovers
    // the omissions this trim pass creates, so they must outlive the pressure
    // that makes them necessary : clearing them first (they are the
    // lowest-priority section) left the capsule that omitted the most as the
    // one with no instructions for recovering anything. They cost ~50 tokens.
    private static Func<ContextCapsule, bool> ClearDictionaryStep(Dictionary<string, string> items)
    {
        return _ =>
        {
            var removable = items.Keys
                .Where(static key => !key.StartsWith("omitted_tiers_", StringComparison.Ordinal))
                .ToList();
            if (removable.Count == 0)
                return false;
            foreach (var key in removable)
                items.Remove(key);
            return true;
        };
    }

    private static Func<ContextCapsule, bool> PathBoundStep(List<ImpactPath> paths)
    {
        return _ =>
        {
            if (paths.Count <= MaxBoundPaths)
                return false;
            paths.RemoveRange(MaxBoundPaths, paths.Count - MaxBoundPaths);
            return true;
        };
    }

    private static Func<ContextCapsule, bool> CauseBoundStep(List<SemanticCauseJson> causes)
    {
        return _ =>
        {
            if (causes.Count <= MaxBoundCauses)
                return false;
            causes.RemoveRange(MaxBoundCauses, causes.Count - MaxBoundCauses);
            return true;
        };
    }

    private static Func<ContextCapsule, bool> VerificationTailStep(ContextCapsule capsule)
    {
        return _ =>
        {
            if (capsule.SuggestedVerification.Count == 0)
                return false;
            capsule.SuggestedVerification.RemoveAt(capsule.SuggestedVerification.Count - 1);
            return true;
        };
    }

    private static Func<ContextCapsule, bool> UncertaintiesTailStep(ContextCapsule capsule)
    {
        return _ =>
        {
            var floor = capsule.Uncertainties.Count > 0
                && string.Equals(capsule.Uncertainties[0].RelationshipKind, "location_gap", StringComparison.Ordinal)
                ? 1
                : 0;
            if (capsule.Uncertainties.Count <= floor)
                return false;
            capsule.Uncertainties.RemoveAt(capsule.Uncertainties.Count - 1);
            capsule.UncertaintiesOmitted++;
            return true;
        };
    }

    /// <summary>
    ///     Bounds the item source to <paramref name="maxChars" /> characters. The
    ///     truncation marker counts toward the cap, as in
    ///     <see cref="BoundAnchorSourceToFit" />, so a bounded source is never
    ///     longer than the cap or than the original source.
    /// </summary>
    private static CapsuleItem BoundItemSource(CapsuleItem item, int maxChars)
    {
        var source = item.Source!;
        var bounded = string.Concat(PageByteCap.Prefix(source, maxChars - SourceTruncationMarker.Length), SourceTruncationMarker);
        return item.WithSource(bounded);
    }

    private sealed class SectionTrimmer(ContextCapsule capsule)
    {
        private readonly List<TrimmableSection> _sections =
        [
            TrimmableSection.ClearDictionary("inclusion_reasons", capsule.InclusionReasons),
            TrimmableSection.Clear("affected_public_surfaces", capsule.AffectedPublicSurfaces),
            TrimmableSection.Clear("likely_change_sites", capsule.LikelyChangeSites),
            TrimmableSection.WithSteps("completeness",
                new TrimStep("summarized", CompletenessDropDetailStep(capsule), MembershipChanged: false, Repeatable: false),
                new TrimStep("budget_exhausted", CompletenessDropStep(capsule), MembershipChanged: false, Repeatable: false)),
            TrimmableSection.Clear("constraints", capsule.Constraints),
            TrimmableSection.WithSteps("topology",
                new TrimStep("budget_exhausted", TopologyResetStep(capsule), MembershipChanged: false, Repeatable: false)),
            TrimmableSection.Clear("semantic_causes", capsule.SemanticCauses),
            TrimmableSection.Clear("outgoing_paths", capsule.OutgoingPaths, membershipChanged: true),
            TrimmableSection.Clear("incoming_paths", capsule.IncomingPaths, membershipChanged: true),
            TrimmableSection.WithSteps("suggested_verification",
                new TrimStep("budget_exhausted", VerificationTailStep(capsule), MembershipChanged: false, Repeatable: true)),
            TrimmableSection.WithSteps("uncertainties",
                new TrimStep("budget_exhausted", UncertaintiesTailStep(capsule), MembershipChanged: false, Repeatable: true))
        ];

        private int _nextIndex;

        public TrimResult? TrimNext()
        {
            while (_nextIndex < _sections.Count)
            {
                var section = _sections[_nextIndex];
                while (section.Steps.Count > 0)
                {
                    var step = section.Steps.Peek();
                    if (!step.Apply(capsule))
                    {
                        section.Steps.Dequeue();
                        continue;
                    }

                    if (!step.Repeatable)
                        section.Steps.Dequeue();
                    return new TrimResult(new TruncationEntry(section.Name, step.Reason), step.MembershipChanged);
                }

                _nextIndex++;
            }

            return null;
        }
    }

    private sealed class TrimmableSection(string name, Queue<TrimStep> steps)
    {
        public string Name { get; } = name;
        public Queue<TrimStep> Steps { get; } = steps;

        public static TrimmableSection Clear<T>(string name, List<T> items, bool membershipChanged = false)
        {
            return new TrimmableSection(name, new Queue<TrimStep>(
                [new TrimStep("budget_exhausted", ClearStep(items), membershipChanged, Repeatable: false)]));
        }

        public static TrimmableSection ClearDictionary(string name, Dictionary<string, string> items)
        {
            return new TrimmableSection(name, new Queue<TrimStep>(
                [new TrimStep("budget_exhausted", ClearDictionaryStep(items), MembershipChanged: false, Repeatable: false)]));
        }

        public static TrimmableSection WithSteps(string name, params TrimStep[] steps)
        {
            return new TrimmableSection(name, new Queue<TrimStep>(steps));
        }
    }

    private sealed record TrimStep(string Reason, Func<ContextCapsule, bool> Apply, bool MembershipChanged, bool Repeatable);

    private sealed record TrimResult(TruncationEntry Entry, bool MembershipChanged);
}
