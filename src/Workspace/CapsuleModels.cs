using System.Text.Json.Serialization;

namespace Lurp.Workspace;

internal enum ContextIntent
{
    Inspect,
    Modify,
    Diagnose
}

internal sealed class CapsuleAnchor
{
    public CapsuleAnchor(string symbolId, string fullyQualifiedName, string kind, string source)
    {
        SymbolId = symbolId ?? throw new ArgumentNullException(nameof(symbolId));
        FullyQualifiedName = fullyQualifiedName ?? throw new ArgumentNullException(nameof(fullyQualifiedName));
        Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        Source = source ?? throw new ArgumentNullException(nameof(source));
    }

    [JsonPropertyName("symbol_id")] public string SymbolId { get; init; }

    [JsonPropertyName("fully_qualified_name")]
    public string FullyQualifiedName { get; init; }

    [JsonPropertyName("kind")] public string Kind { get; init; }

    // Settable so the budget enforcer can bound the anchor's source as the
    // last-resort trim step; the anchor itself is never dropped.
    [JsonPropertyName("source")] public string Source { get; set; }

    [JsonPropertyName("scope")] public string Scope { get; init; } = "symbol";

    [JsonPropertyName("intent")] public string Intent { get; init; } = "inspect";

    [JsonPropertyName("max_hops")] public int MaxHops { get; init; }

    [JsonPropertyName("snapshot_id")] public string SnapshotId { get; init; } = "";

    [JsonPropertyName("affected_projects")]
    public List<string> AffectedProjects { get; init; } = [];

    [JsonPropertyName("provenance")] public string Provenance { get; init; } = "compiler_proved";

    [JsonPropertyName("extractor_identity")]
    public string ExtractorIdentity { get; init; } = "";

    [JsonPropertyName("locations")] public List<DeclarationLocation> Locations { get; init; } = [];
}

/// <summary>
///     Canonical relationship vocabulary for capsule items. The relationship
///     states how the item relates to the anchor, independently of the graph
///     edge kind that surfaced it: an item built from a Calls hop can still be
///     an indirect dispatch candidate rather than a direct caller/callee.
/// </summary>
internal static class CapsuleRelationship
{
    /// <summary>A source-level call that directly targets the anchor.</summary>
    public const string DirectCaller = "direct_caller";

    /// <summary>A source-level call or construction directly targeted by the anchor.</summary>
    public const string DirectCallee = "direct_callee";

    /// <summary>
    ///     A symbol connected to the anchor through Calls + MayDispatchTo, in
    ///     either direction. As a caller: the caller directly calls an
    ///     interface/abstract member (compiler-proved Calls edge); that member
    ///     may dispatch to the anchor at runtime (MayDispatchTo edge). As a
    ///     callee: the anchor calls an interface/abstract member that may
    ///     dispatch to this implementation at runtime. In both directions the
    ///     composed claim is possible : the runtime dispatch target is not
    ///     compiler-established.
    /// </summary>
    public const string IndirectDispatchCandidate = "indirect_dispatch_candidate";
}

/// <summary>
///     Evidence grades produced only during capsule projection (never stored on graph edges).
/// </summary>
internal static class CapsuleProvenance
{
    /// <summary>
    ///     A true global implementation/override relation (proven by the compiler) projected
    ///     into a specific call site without filtering by that call site's static receiver
    ///     type. The relation itself is real; whether it is reachable from this particular
    ///     call is not established.
    /// </summary>
    public const string GlobalImplementationRelation = "global_implementation_relation";

    public const string ReceiverFilteredDispatchCandidate = "receiver_filtered_dispatch_candidate";
}

internal sealed class CapsuleItem
{
    // Capsule items are ordinarily authored through the invariant-enforcing
    // constructor below, but emitted capsules are also machine-readable
    // artifacts. A parameterless JSON constructor lets the JSON contract
    // round-trip the flattened location fields without inventing a
    // synthetic `location` property solely for deserialization.
    [JsonConstructor]
    public CapsuleItem()
    {
        SymbolId = string.Empty;
        Kind = string.Empty;
        FullyQualifiedName = string.Empty;
        Provenance = string.Empty;
        EdgeKind = string.Empty;
    }

    public CapsuleItem(string symbolId, string kind, string fullyQualifiedName, string provenance, string edgeKind, string? source = null,
        DeclarationLocation? location = null, string? inclusionReason = null, string? relationship = null, bool? direct = null)
    {
        SymbolId = symbolId ?? throw new ArgumentNullException(nameof(symbolId));
        Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        FullyQualifiedName = fullyQualifiedName ?? throw new ArgumentNullException(nameof(fullyQualifiedName));
        Provenance = provenance ?? string.Empty;
        EdgeKind = edgeKind ?? throw new ArgumentNullException(nameof(edgeKind));
        Source = source;
        DocumentPath = location?.DocumentPath;
        StartLine = location?.StartLine;
        StartColumn = location?.StartColumn;
        EndLine = location?.EndLine;
        EndColumn = location?.EndColumn;
        InclusionReason = inclusionReason;
        Relationship = relationship;
        Direct = direct;
    }

    [JsonPropertyName("symbol_id")] public string SymbolId { get; init; }

    [JsonPropertyName("kind")] public string Kind { get; init; }

    [JsonPropertyName("fully_qualified_name")]
    public string FullyQualifiedName { get; init; }

    [JsonPropertyName("provenance")] public string Provenance { get; init; }

    [JsonPropertyName("edge_kind")] public string EdgeKind { get; init; }

    [JsonPropertyName("source")] public string? Source { get; init; }

    [JsonPropertyName("document_path")] public string? DocumentPath { get; init; }

    [JsonPropertyName("start_line")] public int? StartLine { get; init; }

    [JsonPropertyName("start_column")] public int? StartColumn { get; init; }

    [JsonPropertyName("end_line")] public int? EndLine { get; init; }

    [JsonPropertyName("end_column")] public int? EndColumn { get; init; }

    [JsonPropertyName("inclusion_reason")] public string? InclusionReason { get; init; }

    /// <summary>
    ///     How the item relates to the anchor when the graph edge kind alone
    ///     cannot say (see <see cref="CapsuleRelationship" />). Null when the
    ///     edge kind already conveys the relationship.
    /// </summary>
    [JsonPropertyName("relationship")]
    public string? Relationship { get; init; }

    /// <summary>
    ///     Whether the item is a direct source-level relationship to the
    ///     anchor. False for dispatch-mediated items; they must never be read
    ///     as direct callers. Null when directness is not part of the claim.
    /// </summary>
    [JsonPropertyName("direct")]
    public bool? Direct { get; init; }

    /// <summary>A copy of the item with <paramref name="source" /> in place of its source.</summary>
    internal CapsuleItem WithSource(string? source) => new()
    {
        SymbolId = SymbolId,
        Kind = Kind,
        FullyQualifiedName = FullyQualifiedName,
        Provenance = Provenance,
        EdgeKind = EdgeKind,
        Source = source,
        DocumentPath = DocumentPath,
        StartLine = StartLine,
        StartColumn = StartColumn,
        EndLine = EndLine,
        EndColumn = EndColumn,
        InclusionReason = InclusionReason,
        Relationship = Relationship,
        Direct = Direct
    };
}

/// <summary>
///     One entry of <c>affected_public_surfaces</c>: a reference to the anchor or to an
///     item of another tier, with no source. The source of a surface is already in the
///     capsule, in the anchor or in the tier that <see cref="FromTier" /> names.
/// </summary>
internal sealed record CapsuleSurfaceReference(
    [property: JsonPropertyName("symbol_id")]
    string SymbolId,
    [property: JsonPropertyName("fully_qualified_name")]
    string FullyQualifiedName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("provenance")]
    string Provenance,
    [property: JsonPropertyName("document_path")]
    string? DocumentPath,
    [property: JsonPropertyName("start_line")]
    int? StartLine,
    [property: JsonPropertyName("start_column")]
    int? StartColumn,
    [property: JsonPropertyName("end_line")]
    int? EndLine,
    [property: JsonPropertyName("end_column")]
    int? EndColumn,
    [property: JsonPropertyName("from_tier")]
    string FromTier)
{
    internal static CapsuleSurfaceReference FromAnchor(CapsuleAnchor anchor)
    {
        var location = anchor.Locations.FirstOrDefault();
        return new CapsuleSurfaceReference(anchor.SymbolId, anchor.FullyQualifiedName, anchor.Kind, anchor.Provenance,
            location?.DocumentPath, location?.StartLine, location?.StartColumn, location?.EndLine, location?.EndColumn,
            "anchor");
    }

    internal static CapsuleSurfaceReference FromItem(CapsuleItem item, string tierName) =>
        new(item.SymbolId, item.FullyQualifiedName, item.Kind, item.Provenance,
            item.DocumentPath, item.StartLine, item.StartColumn, item.EndLine, item.EndColumn, tierName);
}

internal sealed record CapsuleConstraint(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("annotation_kind")]
    string? AnnotationKind = null,
    [property: JsonPropertyName("symbol_id")]
    string? SymbolId = null);

internal sealed record LikelyChangeSite(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("rank")] int Rank,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("symbol_id")]
    string SymbolId);

internal sealed record CapsuleTopology(
    [property: JsonPropertyName("current")]
    CapsuleTopologyReference Current);

// The capsule's current topology is the union of incoming_paths and
// outgoing_paths. Those collections carry witness leaf paths, not one entry
// per simple path: each emitted path is the deterministic witness path to a
// reached symbol that no other emitted path passes through. The symbol,
// witness-path and hop counts are all taken before the budget trim; this
// reference summary preserves the topology meaning without duplicating the
// path data.
internal sealed record CapsuleTopologyReference(
    [property: JsonPropertyName("incoming_reference")]
    string IncomingReference,
    [property: JsonPropertyName("outgoing_reference")]
    string OutgoingReference,
    [property: JsonPropertyName("incoming_symbol_count")]
    int IncomingSymbolCount,
    [property: JsonPropertyName("outgoing_symbol_count")]
    int OutgoingSymbolCount,
    [property: JsonPropertyName("incoming_witness_path_count")]
    int IncomingWitnessPathCount,
    [property: JsonPropertyName("outgoing_witness_path_count")]
    int OutgoingWitnessPathCount,
    [property: JsonPropertyName("total_hop_count")]
    int TotalHopCount)
{
}

internal sealed class UncertaintyEntry
{
    public UncertaintyEntry(List<string> symbolIds, string relationshipKind, string description)
    {
        SymbolIds = symbolIds ?? throw new ArgumentNullException(nameof(symbolIds));
        RelationshipKind = relationshipKind ?? throw new ArgumentNullException(nameof(relationshipKind));
        Description = description ?? throw new ArgumentNullException(nameof(description));
    }

    [JsonPropertyName("symbol_ids")] public List<string> SymbolIds { get; init; }

    [JsonPropertyName("relationship_kind")]
    public string RelationshipKind { get; init; }

    [JsonPropertyName("description")] public string Description { get; init; }
}

internal sealed class UncertaintyGroup
{
    public UncertaintyGroup(string kind, int count, List<UncertaintyEntry> items)
    {
        Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        Count = count;
        Items = items ?? throw new ArgumentNullException(nameof(items));
    }

    [JsonPropertyName("kind")] public string Kind { get; init; }

    [JsonPropertyName("count")] public int Count { get; init; }

    [JsonPropertyName("items")] public List<UncertaintyEntry> Items { get; init; }
}

internal sealed class VerificationSuggestion
{
    public VerificationSuggestion(string testId, string testName, string description, string? command = null, string reason = "direct_test_coverage")
    {
        TestId = testId ?? throw new ArgumentNullException(nameof(testId));
        TestName = testName ?? throw new ArgumentNullException(nameof(testName));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        Command = command;
        Reason = reason ?? throw new ArgumentNullException(nameof(reason));
    }

    [JsonPropertyName("test_id")] public string TestId { get; init; }

    [JsonPropertyName("test_name")] public string TestName { get; init; }

    [JsonPropertyName("description")] public string Description { get; init; }

    [JsonPropertyName("command")] public string? Command { get; init; }

    [JsonPropertyName("reason")] public string Reason { get; init; }
}

internal sealed record TruncationEntry(
    [property: JsonPropertyName("category")]
    string Category,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>
///     One capsule tier, fetched on its own and paged. Carries anchor identity only :
///     no anchor source, no other tiers, no paths : because the caller already has the
///     capsule this continues and is asking for the one section it could not fit.
/// </summary>
internal sealed record CapsuleTierPage(
    string TierName,
    string SymbolId,
    string FullyQualifiedName,
    string Kind,
    int TotalItems,
    int Offset,
    List<CapsuleItem> Items,
    bool HasMore,
    string? PageEnd);

/// <summary>
///     Advisory restatement of the capsule's two token figures under role-named
///     fields. <c>budgetBasis</c> is what <c>--content-budget</c> bounded (the content
///     measure; per-item identity/provenance framing is excluded navigation
///     metadata). <c>delivery</c> is the whole capsule as the surface delivers it
///     (the indented CLI file or the compact MCP text), which the consumer must
///     reserve a context window for. The two are not interchangeable and
///     <c>delivery</c> is always the larger, so it is the one to size a context
///     window from.
/// </summary>
internal sealed record TokenEstimateAdvisory(
    [property: JsonPropertyName("budget_basis")]
    int BudgetBasis,
    [property: JsonPropertyName("delivery")]
    int Delivery);

internal sealed class ContextCapsule
{
    public ContextCapsule(CapsuleAnchor anchor)
    {
        Anchor = anchor ?? throw new ArgumentNullException(nameof(anchor));
    }

    [JsonPropertyName("snapshot_id")] public string SnapshotId => Anchor.SnapshotId;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "System.Text.Json serializes instance members only; a static property would drop this field from the capsule JSON.")]
    [JsonPropertyName("tool_version")] public string ToolVersion => VersionConstants.ToolVersion;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "System.Text.Json serializes instance members only; a static property would drop this field from the capsule JSON.")]
    [JsonPropertyName("output_schema_version")]
    public int OutputSchemaVersion => VersionConstants.OutputSchemaVersion;

    [JsonPropertyName("anchor")] public CapsuleAnchor Anchor { get; init; }

    [JsonPropertyName("contracts")] public List<CapsuleItem> Contracts { get; init; } = [];

    [JsonPropertyName("direct_callees")] public List<CapsuleItem> DirectCallees { get; init; } = [];

    [JsonPropertyName("direct_callers")] public List<CapsuleItem> DirectCallers { get; init; } = [];

    [JsonPropertyName("registered_implementations")]
    public List<CapsuleItem> RegisteredImplementations { get; init; } = [];

    [JsonPropertyName("relevant_tests")] public List<CapsuleItem> RelevantTests { get; init; } = [];

    [JsonPropertyName("second_degree_context")]
    public List<CapsuleItem> SecondDegreeContext { get; init; } = [];

    [JsonPropertyName("surrounding_source")]
    public List<CapsuleItem> SurroundingSource { get; init; } = [];

    [JsonPropertyName("incoming_paths")] public List<ImpactPath> IncomingPaths { get; init; } = [];

    [JsonPropertyName("outgoing_paths")] public List<ImpactPath> OutgoingPaths { get; init; } = [];

    [JsonPropertyName("semantic_causes")] public List<SemanticCauseJson> SemanticCauses { get; init; } = [];

    [JsonPropertyName("constraints")] public List<CapsuleConstraint> Constraints { get; init; } = [];

    [JsonPropertyName("inclusion_reasons")]
    public Dictionary<string, string> InclusionReasons { get; init; } = [];

    [JsonPropertyName("likely_change_sites")]
    public List<LikelyChangeSite> LikelyChangeSites { get; init; } = [];

    [JsonPropertyName("affected_public_surfaces")]
    public List<CapsuleSurfaceReference> AffectedPublicSurfaces { get; init; } = [];

    // Null once the budget enforcer drops it: zeroed counts would read as a
    // positive "no references" claim. Its absence is declared in omitted_tiers.
    [JsonPropertyName("topology")] [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public CapsuleTopology? Topology { get; set; }

    [JsonPropertyName("completeness")] public SnapshotCompleteness? Completeness { get; set; }

    [JsonPropertyName("budget")] public int Budget { get; init; }

    /// <summary>
    ///     The settled CONTENT measure this capsule was budgeted against: anchor
    ///     and item source plus the serialized weight of the substantive
    ///     non-source sections. Per-item identity and provenance framing is
    ///     navigation metadata and is deliberately not counted, so the emitted
    ///     file is larger than this number. To size a context window, use
    ///     <see cref="EstimatedArtifactTokens" />.
    /// </summary>
    [JsonPropertyName("estimated_tokens")]
    public int EstimatedTokens { get; set; }

    /// <summary>
    ///     Estimate of the whole delivered capsule (serialized length ÷ 3, a model-neutral size hint,
    ///     in the delivery format of the surface: the indented CLI file or the compact MCP text),
    ///     including the identity/provenance framing <see cref="EstimatedTokens" />
    ///     excludes. Reported, never budgeted against.
    /// </summary>
    [JsonPropertyName("estimated_artifact_tokens")]
    public int EstimatedArtifactTokens { get; set; }

    /// <summary>
    ///     Advisory block restating <see cref="EstimatedTokens" /> and
    ///     <see cref="EstimatedArtifactTokens" /> under names that carry their
    ///     roles, so a consumer reading only the JSON payload : without
    ///     <c>--help</c> or the summary line : cannot mistake the budget basis
    ///     for the delivery size. Computed from the two integer fields, so it
    ///     is always in sync with them; <see cref="CapsuleBudgetEnforcer" />'s
    ///     artifact-estimate fixed point converges on the full serialization
    ///     including this block.
    /// </summary>
    [JsonPropertyName("token_estimate")]
    public TokenEstimateAdvisory TokenEstimate
        => new(EstimatedTokens, EstimatedArtifactTokens);

    [JsonPropertyName("truncated")] public bool Truncated { get; set; }

    [JsonPropertyName("truncated_categories")]
    public List<string> TruncatedCategories { get; set; } = [];

    [JsonPropertyName("omitted_tiers")] public List<TruncationEntry> OmittedTiers { get; set; } = [];

    [JsonPropertyName("uncertainties")] public List<UncertaintyGroup> Uncertainties { get; init; } = [];

    [JsonPropertyName("suggested_verification")]
    public List<VerificationSuggestion> SuggestedVerification { get; init; } = [];
}