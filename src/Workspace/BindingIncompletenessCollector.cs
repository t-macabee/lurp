using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

public sealed class BindingIncompletenessCollector(string projectName, EdgeLocationResolver locations)
{
    private static readonly HashSet<string> MissingMetadataDiagnosticIds =
        ["CS0012", "CS0234", "CS0246", "CS1069", "CS1705", "CS7069"];

    // D16: occurrence_count is the number of distinct binding sites. A site is a node span
    // in its document (or, for an extractor failure, the failed stage), so a site that
    // several extractors see counts once.
    private readonly Dictionary<(string? documentPath, string reason), HashSet<string>> _sites = [];
    private readonly Dictionary<(string? documentPath, string reason), SortedSet<string>> _details = [];

    internal void RecordUnresolved(SymbolInfo symbolInfo, SyntaxNode node, SemanticModel semanticModel)
    {
        var reason = Classify(symbolInfo, node, semanticModel);
        Record(reason, node);
    }

    internal void RecordUnresolved(SyntaxNode node, SemanticModel semanticModel)
    {
        var diagnostics = semanticModel.GetDiagnostics(node.Span)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
        var reason = diagnostics.Any(diagnostic => MissingMetadataDiagnosticIds.Contains(diagnostic.Id))
            ? BindingIncompletenessReason.UnresolvedMetadata
            : diagnostics.Count > 0
                ? BindingIncompletenessReason.CompilerError
                : BindingIncompletenessReason.UnsupportedSyntax;
        Record(reason, node);
    }

    /// <summary>
    ///     Records a resolved binding whose target lives in an assembly outside the
    ///     compilation. Such targets are never declared in the snapshot, so the edge
    ///     emitted for them is dropped by the orphan filter (OrphanEdgeClassifier)
    ///     and the relation is absent from the persisted graph. Counting the filtered
    ///     target is the §5.5 honest form: consumers can distinguish "no edge because
    ///     the target is external" from "no edge because nothing was resolved".
    /// </summary>
    internal void RecordFilteredExternal(ISymbol resolvedTarget, SyntaxNode? node, Compilation compilation)
    {
        if (!ExtractionUtils.IsOutsideCompilation(resolvedTarget, compilation))
            return;
        Record(BindingIncompletenessReason.FilteredExternal, node);
    }

    /// <summary>
    ///     Records a failed extraction stage on each document of the project (D34), so a
    ///     capsule, a dead candidate and an incremental pass see it per document. A project
    ///     with no document keeps one project-level row.
    /// </summary>
    internal void RecordExtractorFailure(string stage, string descriptor, IReadOnlyList<DocumentId> documents)
    {
        if (documents.Count == 0)
        {
            RecordFailure(null, stage, descriptor);
            return;
        }

        foreach (var document in documents)
            RecordFailure(document.RelativePath, stage, descriptor);
    }

    private void RecordFailure(string? documentPath, string stage, string descriptor)
    {
        Record(BindingIncompletenessReason.ExtractorFailure, documentPath, stage);
        var key = (documentPath, BindingIncompletenessReason.ExtractorFailure);
        if (!_details.TryGetValue(key, out var descriptors))
            _details[key] = descriptors = new SortedSet<string>(StringComparer.Ordinal);
        descriptors.Add(descriptor);
    }

    /// <summary>
    ///     Records a compile item under <c>bin/</c> or <c>obj/</c> excluded from the
    ///     snapshot (D4, D165.5). <paramref name="relativeDocumentPath" /> is already
    ///     git-root-relative.
    /// </summary>
    internal void RecordExcludedDocument(string relativeDocumentPath)
    {
        var path = new DocumentId(relativeDocumentPath).RelativePath;
        Record(BindingIncompletenessReason.ExcludedDocument, path, path);
    }

    /// <summary>
    ///     Records that a DI convention scan site has an open match set. The row seeds
    ///     the reverse-edge closure frontier (<see cref="BindingIncompletenessReason.IncrementalFrontierReasons" />),
    ///     so the registration document is re-examined on any change even though no
    ///     previous edge points at a type the convention could newly match.
    /// </summary>
    internal void RecordConventionScan(SyntaxNode node)
    {
        Record(BindingIncompletenessReason.ConventionScan, node);
    }

    internal IReadOnlyList<BindingIncompletenessRecord> ToRecords()
    {
        return [.. _sites
            .OrderBy(static pair => pair.Key.documentPath, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Key.reason, StringComparer.Ordinal)
            .Select(pair => new BindingIncompletenessRecord(projectName, pair.Key.documentPath, pair.Key.reason, pair.Value.Count, VersionConstants.ExtractorVersion,
                _details.TryGetValue(pair.Key, out var descriptors) ? string.Join("; ", descriptors) : null))];
    }

    private static string Classify(SymbolInfo symbolInfo, SyntaxNode node, SemanticModel semanticModel)
    {
        if (symbolInfo.CandidateReason == CandidateReason.Ambiguous ||
            symbolInfo is { CandidateReason: CandidateReason.OverloadResolutionFailure, CandidateSymbols.Length: > 1 })
            return BindingIncompletenessReason.AmbiguousOverload;

        var diagnostics = semanticModel.GetDiagnostics(node.Span)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (diagnostics.Any(diagnostic => MissingMetadataDiagnosticIds.Contains(diagnostic.Id)))
            return BindingIncompletenessReason.UnresolvedMetadata;
        if (diagnostics.Count > 0 || symbolInfo.CandidateReason == CandidateReason.OverloadResolutionFailure)
            return BindingIncompletenessReason.CompilerError;
        return BindingIncompletenessReason.UnsupportedSyntax;
    }

    /// <summary>A node site: its document and its span. A node with no tree is one document-less site.</summary>
    private void Record(string reason, SyntaxNode? node)
    {
        Record(reason, locations.ResolveDocumentId(node?.SyntaxTree)?.RelativePath, node == null ? "" : $"{node.Span.Start}:{node.Span.Length}");
    }

    private void Record(string reason, string? documentPath, string site)
    {
        var key = (documentPath, reason);
        if (!_sites.TryGetValue(key, out var sites))
            _sites[key] = sites = new HashSet<string>(StringComparer.Ordinal);
        sites.Add(site);
    }
}