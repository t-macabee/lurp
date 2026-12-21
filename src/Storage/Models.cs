using System.Text.Json.Serialization;

namespace Lurp.Storage;

public class SnapshotRow
{
    public string SnapshotId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string GitRoot { get; init; } = string.Empty;
    public string SolutionPath { get; init; } = string.Empty;
    public string SdkVersion { get; init; } = string.Empty;
    public string CompilerVersion { get; init; } = string.Empty;
    public DateTime CreatedAtUtc { get; init; }
    public DateTime SelectedAtUtc { get; init; }
    public List<DocumentVersion> Documents { get; init; } = [];
    public int DatabaseSchemaVersion { get; init; }
    public int OutputSchemaVersion { get; init; }
    public string ExtractorVersion { get; init; } = string.Empty;
    public string ToolVersion { get; init; } = string.Empty;
    public string? PreviousSnapshotId { get; init; }
    public List<ProjectRow> Projects { get; init; } = [];
    [JsonIgnore] public IReadOnlyList<string> UnloadedProjects { get; init; } = [];
    public List<string> SkippedAdapters { get; init; } = [];
    public bool AnalyzersSkipped { get; init; }
    public bool GeneratedTreesIncluded { get; init; }
    public string BuildStrategy { get; init; } = SnapshotBuildStrategies.Incremental;

    /// <summary>
    ///     SHA-256 of the configuration half of the snapshot identity. NULL for a
    ///     snapshot written before the column existed; NULL counts as a mismatch.
    /// </summary>
    public string? ConfigurationHash { get; init; }
}

public sealed class ProjectRow
{
    public string Name { get; init; } = string.Empty;

    /// <summary>
    ///     The project's compiled assembly name (<see cref="Project.AssemblyName" />),
    ///     which differs from <see cref="Name" /> when the project file sets
    ///     <c>AssemblyName</c>. NULL for snapshots indexed before migration 034; the
    ///     reader then falls back to <see cref="Name" />.
    /// </summary>
    public string? AssemblyName { get; init; }

    public string TargetFramework { get; init; } = string.Empty;
    public List<string> References { get; init; } = [];
    public string? MetadataReferenceIdentitiesJson { get; init; }
    public string? CompilationOptionsFingerprint { get; init; }
    public string? ExcludedDocumentsFingerprint { get; init; }
    public IReadOnlyList<string>? DocumentPaths { get; init; }
    public string? InternalsVisibleToJson { get; init; }
    public string? ProjectPath { get; init; }
}

public sealed record OrphanEdgeDropSummary(int Total, int External, int CompilerSynthesized, int ExcludedDocument, int Other)
{
    public static readonly OrphanEdgeDropSummary Empty = new(0, 0, 0, 0, 0);

    public string FormatDropSummary()
    {
        return $"{Total} (external={External}, compiler_synthesized={CompilerSynthesized}, excluded_document={ExcludedDocument}, other={Other})";
    }

    public string? FormatWarning()
    {
        return Other > 0
            ? $"  ⚠ edges_dropped_reason_other: {Other} — investigate (endpoints outside declared scope for no known reason)"
            : null;
    }
}

public sealed record EdgeSite(
    string DocumentPath,
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn);

internal readonly record struct EdgeSiteEvidence(
    EdgeSite Site,
    string Provenance,
    string ExtractorVersion,
    bool IsCrossGenerated,
    string? CatchFilterJson = null,
    string? RegistrationJson = null,
    string? TypeArgumentsJson = null,
    string? ReceiverTypeConstraintsJson = null,
    string? TargetAssemblyIdentitiesJson = null);

public sealed class EdgeRecord
{
    public string SourceSymbolId { get; init; } = string.Empty;
    public string TargetSymbolId { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Provenance { get; init; } = string.Empty;
    public string SnapshotId { get; init; } = string.Empty;
    public string ExtractorVersion { get; init; } = string.Empty;
    public string? SourceDocumentPath { get; init; }

    /// <summary>
    ///     0-based (Roslyn-native). Storage keeps the raw
    ///     <c>LinePosition.Line</c>; convert with <see cref="LineNumbers.ToOneBased(int?)" />
    ///     before this value reaches a consumer. See LineNumbers.cs (audit T4).
    /// </summary>
    public int? SourceStartLine { get; init; }

    public int? SourceStartColumn { get; init; }

    /// <summary>0-based (Roslyn-native) — see <see cref="SourceStartLine" />.</summary>
    public int? SourceEndLine { get; init; }

    public int? SourceEndColumn { get; init; }
    public bool IsCrossGenerated { get; init; }
    public string? TypeArgumentsJson { get; init; }
    public string? ReceiverTypeConstraintsJson { get; init; }
    public bool SourceIsBoundary { get; init; }
    public bool TargetIsBoundary { get; init; }
    public IReadOnlyList<EdgeSite> Sites { get; init; } = [];
    internal IReadOnlyList<EdgeSiteEvidence> Evidence { get; init; } = [];
    internal int? MarkerVisibility { get; init; }
    internal string? RegistrationJson { get; init; }
    internal string? CatchFilterJson { get; init; }
    internal string? TargetAssemblyIdentitiesJson { get; init; }

    /// <summary>
    ///     Returns a copy of this edge with <see cref="Sites" /> (and the primary location
    ///     fields when <paramref name="sites" /> is non-empty), keeping existing payloads.
    ///     Returns <see langword="this" /> when nothing changed.
    /// </summary>
    public EdgeRecord WithSites(IReadOnlyList<EdgeSite> sites) =>
        WithSites(sites, TypeArgumentsJson, ReceiverTypeConstraintsJson);

    /// <summary>
    ///     Returns a copy of this edge with <see cref="Sites" /> (and the primary location
    ///     fields when <paramref name="sites" /> is non-empty) and the specified
    ///     type-argument and receiver-constraint payloads. Returns <see langword="this" />
    ///     when nothing changed.
    /// </summary>
    public EdgeRecord WithSites(
        IReadOnlyList<EdgeSite> sites,
        string? typeArgumentsJson,
        string? receiverTypeConstraintsJson) =>
        WithSites(sites, typeArgumentsJson, receiverTypeConstraintsJson, Evidence, null, TargetAssemblyIdentitiesJson);

    internal EdgeRecord WithSites(
        IReadOnlyList<EdgeSite> sites,
        string? typeArgumentsJson,
        string? receiverTypeConstraintsJson,
        IReadOnlyList<EdgeSiteEvidence> evidence,
        EdgeSiteEvidence? winner,
        string? targetAssemblyIdentitiesJson)
    {
        ArgumentNullException.ThrowIfNull(sites);

        var first = sites.Count > 0 ? sites[0] : null;
        if (winner == null && ReferenceEquals(Evidence, evidence) &&
            string.Equals(typeArgumentsJson, TypeArgumentsJson, StringComparison.Ordinal) &&
            string.Equals(receiverTypeConstraintsJson, ReceiverTypeConstraintsJson, StringComparison.Ordinal) &&
            string.Equals(targetAssemblyIdentitiesJson, TargetAssemblyIdentitiesJson, StringComparison.Ordinal) &&
            Sites.SequenceEqual(sites) &&
            (first == null || (
                string.Equals(SourceDocumentPath, first.DocumentPath, StringComparison.Ordinal) &&
                SourceStartLine == first.StartLine &&
                SourceStartColumn == first.StartColumn &&
                SourceEndLine == first.EndLine &&
                SourceEndColumn == first.EndColumn)))
            return this;

        return new EdgeRecord
        {
            SourceSymbolId = SourceSymbolId,
            TargetSymbolId = TargetSymbolId,
            Kind = Kind,
            Provenance = winner?.Provenance ?? Provenance,
            SnapshotId = SnapshotId,
            ExtractorVersion = winner?.ExtractorVersion ?? ExtractorVersion,
            SourceDocumentPath = first?.DocumentPath ?? SourceDocumentPath,
            SourceStartLine = first?.StartLine ?? SourceStartLine,
            SourceStartColumn = first?.StartColumn ?? SourceStartColumn,
            SourceEndLine = first?.EndLine ?? SourceEndLine,
            SourceEndColumn = first?.EndColumn ?? SourceEndColumn,
            IsCrossGenerated = winner?.IsCrossGenerated ?? IsCrossGenerated,
            TypeArgumentsJson = typeArgumentsJson,
            ReceiverTypeConstraintsJson = receiverTypeConstraintsJson,
            SourceIsBoundary = SourceIsBoundary,
            TargetIsBoundary = TargetIsBoundary,
            CatchFilterJson = CatchFilterJson,
            RegistrationJson = RegistrationJson,
            TargetAssemblyIdentitiesJson = targetAssemblyIdentitiesJson,
            Evidence = evidence,
            Sites = sites
        };
    }

    internal EdgeRecord WithEndpoints(string sourceSymbolId, string targetSymbolId) => new()
    {
        SourceSymbolId = sourceSymbolId,
        TargetSymbolId = targetSymbolId,
        Kind = Kind,
        Provenance = Provenance,
        SnapshotId = SnapshotId,
        ExtractorVersion = ExtractorVersion,
        SourceDocumentPath = SourceDocumentPath,
        SourceStartLine = SourceStartLine,
        SourceStartColumn = SourceStartColumn,
        SourceEndLine = SourceEndLine,
        SourceEndColumn = SourceEndColumn,
        IsCrossGenerated = IsCrossGenerated,
        TypeArgumentsJson = TypeArgumentsJson,
        ReceiverTypeConstraintsJson = ReceiverTypeConstraintsJson,
        SourceIsBoundary = SourceIsBoundary,
        TargetIsBoundary = TargetIsBoundary,
        CatchFilterJson = CatchFilterJson,
        RegistrationJson = RegistrationJson,
        TargetAssemblyIdentitiesJson = TargetAssemblyIdentitiesJson,
        Evidence = Evidence,
        Sites = Sites,
        MarkerVisibility = MarkerVisibility
    };
}

public sealed class DiagnosticRecord
{
    public string ProjectName { get; init; } = string.Empty;
    public string? DocumentPath { get; init; }
    public string Severity { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int? StartLine { get; init; }
    public int? StartColumn { get; init; }
    public int? EndLine { get; init; }
    public int? EndColumn { get; init; }
}

/// <summary>
///     Read-surface wrapper around <see cref="DiagnosticRecord" /> that adds
///     computed fields (<see cref="InSnapshot" />) without polluting the
///     index-time extraction type. The <see cref="DocumentPath" /> on this
///     record is the normalized git-relative path, not the raw stored value.
/// </summary>
public sealed record DiagnosticEntry(DiagnosticRecord Record, string? NormalizedDocumentPath, bool? InSnapshot, long DiagnosticId = 0);

public sealed record BindingIncompletenessRecord(
    [property: JsonPropertyName("project_name")]
    string ProjectName,
    [property: JsonPropertyName("document_path")]
    string? DocumentPath,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("extractor_version")]
    string ExtractorVersion,
    [property: JsonPropertyName("detail")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Detail = null);

public sealed record BindingIncompletenessSummary(
    [property: JsonPropertyName("project_name")]
    string ProjectName,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("stages")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Stages = null);

public sealed class AnnotationRecord
{
    public AnnotationRecord(string symbolId, string kind, string value, string? documentPath = null, long annotationId = 0)
    {
        SymbolId = symbolId ?? throw new ArgumentNullException(nameof(symbolId));
        Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        Value = value ?? throw new ArgumentNullException(nameof(value));
        DocumentPath = documentPath;
        AnnotationId = annotationId;
    }

    public string SymbolId { get; }
    public string Kind { get; }
    public string Value { get; }

    /// <summary>
    ///     Git-root-relative path of the document whose walk produced the
    ///     annotation, or null for user-authored annotations (which are never
    ///     retired by the incremental path-scoped delete).
    /// </summary>
    public string? DocumentPath { get; }

    /// <summary>
    ///     Surrogate primary key from <c>annotations.annotation_id</c>. Zero when the record was constructed
    ///     before being persisted (e.g. via <c>SaveAnnotations</c>). Populated on reads so a caller can
    ///     address a single row for retraction (<c>--mode=retract-annotation --annotation-id=&lt;n&gt;</c>).
    /// </summary>
    public long AnnotationId { get; }
}

/// <summary>
///     Persisted TEXT change-type tokens (Migration_007). These are write-mostly:
///     emitted verbatim to JSON output (<c>DiffHandler</c>, <c>ImpactHandler</c>)
///     and never parsed back into a typed switch — per §5.6, unknown enum values are
///     survivable input. Producers and comparators reference these compiler-checked
///     constants, not raw literals.
/// </summary>
public static class ChangeType
{
    public const string SymbolAdded = "symbol_added";
    public const string SymbolRemoved = "symbol_removed";
    public const string SymbolRenamed = "symbol_renamed";
    public const string SymbolMoved = "symbol_moved";
    public const string SymbolRelocated = "symbol_relocated";
    public const string AccessibilityChanged = "accessibility_changed";
    public const string SignatureChanged = "signature_changed";
    public const string BaseTypeChanged = "base_type_changed";
    public const string InterfacesChanged = "interfaces_changed";
    public const string RecordChanged = "record_changed";
    public const string MetadataChanged = "metadata_changed";
    public const string EdgeAdded = "edge_added";
    public const string EdgeRemoved = "edge_removed";
    public const string EdgeEvidenceChanged = "edge_evidence_changed";
    public const string EdgeLocationChanged = "edge_location_changed";
    public const string AttributeChanged = "attribute_changed";
    public const string BodyOnlyChanged = "body_only_changed";
    public const string ComparisonUnavailable = "comparison_unavailable";
}

public sealed class SemanticChange
{
    [JsonPropertyName("change_id")] public string ChangeId { get; init; } = string.Empty;

    [JsonPropertyName("from_snapshot_id")] public string FromSnapshotId { get; init; } = string.Empty;

    [JsonPropertyName("to_snapshot_id")] public string ToSnapshotId { get; init; } = string.Empty;

    [JsonPropertyName("change_type")] public string ChangeType { get; init; } = string.Empty;

    [JsonPropertyName("symbol_id")] public string SymbolId { get; init; } = string.Empty;

    [JsonPropertyName("detail_json")] public string? DetailJson { get; init; }

    [JsonPropertyName("created_at_utc")] public DateTime CreatedAtUtc { get; init; }
}

public sealed class SnapshotTimingRow
{
    public SnapshotTimingRow(string stepName, long elapsedMs)
    {
        StepName = stepName ?? throw new ArgumentNullException(nameof(stepName));
        ElapsedMs = elapsedMs;
    }

    public string StepName { get; }
    public long ElapsedMs { get; }
}

public sealed record SnapshotFailureRow(string SnapshotId, string ReasonCode, string? Message, DateTime CreatedAtUtc);

public sealed record PinnedSnapshotRow(string WorkspaceId, string PinnedSnapshotId, DateTime PinnedAtUtc, string? PreviousPinnedSnapshotId, DateTime? BuiltAtUtc);

public sealed record SetPinnedSnapshotResult(PinnedSnapshotRow PinnedSnapshot, string? PreviousPinnedSnapshotId, string? StalePinnedSnapshotId, string? EffectiveLatestSnapshotId, string? SelectedLatestSnapshotId);

internal static class DocumentOrigins
{
    internal const string Source = "source";
    internal const string Generator = "generator";
}

public class DocumentVersion
{
    public DocumentVersion()
    {
    }

    public DocumentVersion(byte[]? content)
    {
        Content = content;
    }

    public string DocumentId { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public string ContentHash { get; init; } = string.Empty;
    public string Encoding { get; init; } = string.Empty;

    public byte[]? Content { get; }
    public int ByteCount => Content?.Length ?? 0;
    public string? LineStarts { get; init; }
    public bool IsGenerated { get; init; }
    public string Origin { get; init; } = DocumentOrigins.Source;
}
