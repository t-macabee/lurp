using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Lurp.Workspace;

public class SemanticDiffer
{
    // Intentionally excluded from comparison (captured by signature):
    // - returnType: included in signature for methods, properties, events
    // - arity: generic type parameter count included in signature
    private static readonly MetadataComparisonEntry[] MetadataComparisons =
    [
        new(SymbolMetadataKeys.Accessibility, ChangeType.AccessibilityChanged, MetadataComparisonKind.String),
        new(SymbolMetadataKeys.Signature, ChangeType.SignatureChanged, MetadataComparisonKind.String),
        new(SymbolMetadataKeys.BaseType, ChangeType.BaseTypeChanged, MetadataComparisonKind.String),
        new(SymbolMetadataKeys.Interfaces, ChangeType.InterfacesChanged, MetadataComparisonKind.Array),
        new(SymbolMetadataKeys.IsRecord, ChangeType.RecordChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.TypeKind, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsAbstract, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsVirtual, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsOverride, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsStatic, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsAsync, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsExtensionMethod, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsReadOnly, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsWriteOnly, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsConst, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.ConstantValue, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.IsVolatile, ChangeType.MetadataChanged, MetadataComparisonKind.Scalar),
        new(SymbolMetadataKeys.Attributes, ChangeType.AttributeChanged, MetadataComparisonKind.Array, AbsentMeansEmpty: true)
    ];

    // Reading only the changed symbols' edges and declaration document versions costs about
    // as much as loading the whole snapshot once the changed symbols reach about a quarter of
    // one snapshot's symbols (B47 proof, 16x). With two snapshots: read scoped while
    // changed × 8 < from + to symbols.
    private const int ScopedReadDivisor = 8;

    // Loading both symbol-info maps costs about 4 µs per snapshot symbol; a per-symbol
    // GetSymbolInfo call costs about 26 µs, two per common symbol (B42 M1b, 16x). Preloading
    // pays off once the common symbols reach about 1/13 of both snapshots' symbols.
    private const int SymbolInfoPreloadDivisor = 13;

    private readonly IDeclarationStore _declarationStore;
    private readonly IEdgeStore _edgeStore;

    private readonly SqliteIndexStore _store;

    public SemanticDiffer(SqliteIndexStore store, IDeclarationStore declarationStore, IEdgeStore edgeStore)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _declarationStore = declarationStore ?? throw new ArgumentNullException(nameof(declarationStore));
        _edgeStore = edgeStore ?? throw new ArgumentNullException(nameof(edgeStore));
    }

    public (List<SemanticChange> Changes, int SkippedComparisons) ComputeDiff(string fromSnapshotId, string toSnapshotId, string? targetToSnapshotId = null, CancellationToken cancellationToken = default)
    {
        return ComputeDiffInternal(fromSnapshotId, toSnapshotId, null, targetToSnapshotId, cancellationToken);
    }

    public (List<SemanticChange> Changes, int SkippedComparisons) ComputeDiff(string fromSnapshotId, string toSnapshotId, HashSet<string> changedSymbolIds, string? targetToSnapshotId = null, CancellationToken cancellationToken = default) =>
        ComputeDiff(fromSnapshotId, toSnapshotId, changedSymbolIds, targetToSnapshotId, null, cancellationToken);

    internal (List<SemanticChange> Changes, int SkippedComparisons) ComputeDiff(string fromSnapshotId, string toSnapshotId, HashSet<string> changedSymbolIds, string? targetToSnapshotId, HashSet<string>? affectedSources, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (changedSymbolIds.Count == 0 && affectedSources is not { Count: > 0 })
            return ([], 0);

        return ComputeDiffInternal(fromSnapshotId, toSnapshotId, changedSymbolIds, targetToSnapshotId, cancellationToken, affectedSources);
    }

    private (List<SemanticChange> Changes, int SkippedComparisons) ComputeDiffInternal(string fromSnapshotId, string toSnapshotId, HashSet<string>? changedSymbolIds, string? targetToSnapshotId, CancellationToken cancellationToken, HashSet<string>? affectedSources = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var interruptScope = _store.BeginCancellationInterrupt(cancellationToken);
        try
        {
            return ComputeDiffCore(fromSnapshotId, toSnapshotId, changedSymbolIds, targetToSnapshotId, cancellationToken, affectedSources);
        }
        catch (SqliteException ex) when (SqliteInterruptScope.IsTokenInterrupt(ex, cancellationToken))
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private (List<SemanticChange> Changes, int SkippedComparisons) ComputeDiffCore(string fromSnapshotId, string toSnapshotId, HashSet<string>? changedSymbolIds, string? targetToSnapshotId, CancellationToken cancellationToken, HashSet<string>? affectedSources = null)
    {
        var changes = new List<SemanticChange>();
        var skippedComparisons = 0;

        var fromSymbols = GetSymbolIdsInSnapshot(fromSnapshotId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var toSymbols = GetSymbolIdsInSnapshot(toSnapshotId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var fromSet = new HashSet<string>(fromSymbols);
        var toSet = new HashSet<string>(toSymbols);

        foreach (var symbolId in toSymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (changedSymbolIds != null && !changedSymbolIds.Contains(symbolId))
                continue;
            if (!fromSet.Contains(symbolId))
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.SymbolAdded, symbolId, new { symbol_id = symbolId }));
        }

        foreach (var symbolId in fromSymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (changedSymbolIds != null && !changedSymbolIds.Contains(symbolId))
                continue;
            if (!toSet.Contains(symbolId))
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.SymbolRemoved, symbolId, new { symbol_id = symbolId }));
        }
        cancellationToken.ThrowIfCancellationRequested();

        var common = fromSet.Intersect(toSet);
        if (changedSymbolIds != null)
            common = common.Where(changedSymbolIds.Contains);
        var commonList = common.ToList();
        cancellationToken.ThrowIfCancellationRequested();

        var scope = changedSymbolIds != null && changedSymbolIds.Count * ScopedReadDivisor < fromSymbols.Count + toSymbols.Count
            ? changedSymbolIds
            : null;

        var fromDocumentVersionsBySymbol = scope != null
            ? _declarationStore.GetDocumentVersionIdsBySymbol(fromSnapshotId, commonList, cancellationToken)
            : _declarationStore.GetDocumentVersionIdsBySymbol(fromSnapshotId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var toDocumentVersionsBySymbol = scope != null
            ? _declarationStore.GetDocumentVersionIdsBySymbol(toSnapshotId, commonList, cancellationToken)
            : _declarationStore.GetDocumentVersionIdsBySymbol(toSnapshotId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        Dictionary<string, SymbolDiffInfo>? fromSymbolInfo = null;
        Dictionary<string, SymbolDiffInfo>? toSymbolInfo = null;
        if (changedSymbolIds == null || commonList.Count * SymbolInfoPreloadDivisor >= fromSymbols.Count + toSymbols.Count)
        {
            fromSymbolInfo = _declarationStore.GetSymbolDiffInfoBySymbol(fromSnapshotId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            toSymbolInfo = _declarationStore.GetSymbolDiffInfoBySymbol(toSnapshotId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        foreach (var symbolId in commonList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fromDocumentVersionsBySymbol.TryGetValue(symbolId, out var fromDocumentVersionIds);
            toDocumentVersionsBySymbol.TryGetValue(symbolId, out var toDocumentVersionIds);
            var fromInfo = fromSymbolInfo != null ? fromSymbolInfo.GetValueOrDefault(symbolId) : ReadSymbolDiffInfo(symbolId, fromSnapshotId);
            cancellationToken.ThrowIfCancellationRequested();
            var toInfo = toSymbolInfo != null ? toSymbolInfo.GetValueOrDefault(symbolId) : ReadSymbolDiffInfo(symbolId, toSnapshotId);
            cancellationToken.ThrowIfCancellationRequested();
            var (symbolChanges, symbolSkipped) = ComputeSymbolDiff(symbolId, fromInfo, toInfo, fromSnapshotId, toSnapshotId, fromDocumentVersionIds, toDocumentVersionIds, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            changes.AddRange(symbolChanges);
            skippedComparisons += symbolSkipped;
        }

        MatchTransitions(changes, fromSnapshotId, toSnapshotId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var edgeIds = affectedSources == null || changedSymbolIds == null
            ? changedSymbolIds
            : changedSymbolIds.Concat(affectedSources).ToHashSet(StringComparer.Ordinal);
        List<EdgeRecord> fromEdges;
        List<EdgeRecord> toEdges;
        if (edgeIds != null && edgeIds.Count * ScopedReadDivisor < fromSymbols.Count + toSymbols.Count)
        {
            fromEdges = _edgeStore.GetEdgesTouchingSymbols(fromSnapshotId, edgeIds, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            toEdges = _edgeStore.GetEdgesTouchingSymbols(toSnapshotId, edgeIds, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            fromEdges = _edgeStore.GetEdges(fromSnapshotId, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            toEdges = _edgeStore.GetEdges(toSnapshotId, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (edgeIds != null)
            {
                fromEdges = [.. fromEdges.Where(e => edgeIds.Contains(e.SourceSymbolId) || edgeIds.Contains(e.TargetSymbolId))];
                toEdges = [.. toEdges.Where(e => edgeIds.Contains(e.SourceSymbolId) || edgeIds.Contains(e.TargetSymbolId))];
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        DiffEdges(fromEdges, toEdges, fromSnapshotId, toSnapshotId, changes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var ordered = changes.OrderBy(c => c.SymbolId, StringComparer.Ordinal)
            .ThenBy(c => c.ChangeType, StringComparer.Ordinal)
            .ThenBy(c => c.DetailJson, StringComparer.Ordinal).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        var ordinal = 0;
        SemanticChange? previous = null;
        for (var i = 0; i < ordered.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var c = ordered[i];
            ordinal = previous != null && previous.SymbolId == c.SymbolId &&
                previous.ChangeType == c.ChangeType && previous.DetailJson == c.DetailJson
                ? ordinal + 1 : 0;
            var payload = JsonSerializer.Serialize(new object?[] { fromSnapshotId, targetToSnapshotId ?? toSnapshotId, c.ChangeType, c.SymbolId, c.DetailJson, ordinal });
            ordered[i] = new SemanticChange
            {
                ChangeId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))),
                FromSnapshotId = c.FromSnapshotId,
                ToSnapshotId = targetToSnapshotId ?? toSnapshotId,
                ChangeType = c.ChangeType,
                SymbolId = c.SymbolId,
                DetailJson = c.DetailJson,
                CreatedAtUtc = c.CreatedAtUtc
            };
            previous = c;
        }
        return (ordered, skippedComparisons);
    }

    private (List<SemanticChange> Changes, int SkippedComparisons) ComputeSymbolDiff(string symbolId, SymbolDiffInfo? fromInfo, SymbolDiffInfo? toInfo, string fromSnapshotId, string toSnapshotId, List<string>? fromDocumentVersionIds, List<string>? toDocumentVersionIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changes = new List<SemanticChange>();
        var skippedComparisons = 0;

        if (fromInfo == null || toInfo == null)
        {
            skippedComparisons++;
            changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.ComparisonUnavailable, symbolId,
                new { reason = $"Symbol info missing: from={(fromInfo == null ? "missing" : "present")}, to={(toInfo == null ? "missing" : "present")}" }));
            return (changes, skippedComparisons);
        }

        if (!string.Equals(fromInfo.FullyQualifiedName, toInfo.FullyQualifiedName, StringComparison.Ordinal) &&
            fromInfo.DocCommentId == toInfo.DocCommentId)
        {
            var transition = FqnParts.ClassifyRenameMove(fromInfo.FullyQualifiedName, toInfo.FullyQualifiedName);

            if (transition is SymbolTransitionKind.Rename or SymbolTransitionKind.RenameAndMove)
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.SymbolRenamed, symbolId, new { before = fromInfo.FullyQualifiedName, after = toInfo.FullyQualifiedName }));

            if (transition is SymbolTransitionKind.Move or SymbolTransitionKind.RenameAndMove)
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.SymbolMoved, symbolId, new { before = FqnParts.Container(fromInfo.FullyQualifiedName), after = FqnParts.Container(toInfo.FullyQualifiedName) }));
        }

        var metaChanges = CompareMetadata(symbolId, fromInfo.MetadataJson, toInfo.MetadataJson, fromSnapshotId, toSnapshotId);
        changes.AddRange(metaChanges);

        var sharedDeclarationDocuments = fromDocumentVersionIds != null && toDocumentVersionIds != null &&
            fromDocumentVersionIds.SequenceEqual(toDocumentVersionIds, StringComparer.Ordinal);

        if (!sharedDeclarationDocuments)
        {
            var (sourceChanges, sourceSkipped) = CompareSource(symbolId, fromSnapshotId, toSnapshotId,
                fromInfo.Kind, toInfo.Kind, metaChanges.Any(change => change.ChangeType == ChangeType.SignatureChanged), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            changes.AddRange(sourceChanges);
            skippedComparisons += sourceSkipped;

            var fromLocations = _declarationStore.GetDeclarationLocations(symbolId, fromSnapshotId);
            cancellationToken.ThrowIfCancellationRequested();
            var toLocations = _declarationStore.GetDeclarationLocations(symbolId, toSnapshotId);
            cancellationToken.ThrowIfCancellationRequested();

            var fromPaths = fromLocations.Select(l => l.DocumentPath).ToHashSet(StringComparer.Ordinal);
            var toPaths = toLocations.Select(l => l.DocumentPath).ToHashSet(StringComparer.Ordinal);

            if (!fromPaths.SetEquals(toPaths))
            {
                var detail = new
                {
                    before = fromPaths.OrderBy(p => p, StringComparer.Ordinal).ToList(),
                    after = toPaths.OrderBy(p => p, StringComparer.Ordinal).ToList()
                };
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.SymbolRelocated, symbolId, detail));
            }
        }

        return (changes, skippedComparisons);
    }

    private void MatchTransitions(List<SemanticChange> changes, string fromSnapshotId, string toSnapshotId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removedIds = changes
            .Where(c => c.ChangeType == ChangeType.SymbolRemoved)
            .Select(c => c.SymbolId)
            .ToList();
        var addedIds = changes
            .Where(c => c.ChangeType == ChangeType.SymbolAdded)
            .Select(c => c.SymbolId)
            .ToList();

        if (removedIds.Count == 0 || addedIds.Count == 0)
            return;

        var removedCandidates = _store.LoadTransitionCandidates(fromSnapshotId, removedIds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var addedCandidates = _store.LoadTransitionCandidates(toSnapshotId, addedIds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var resolution = SymbolTransitionMatcher.MatchTransitions(removedCandidates, addedCandidates);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var transition in resolution.Transitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var detail = new
            {
                previous_symbol_id = transition.PreviousSymbolId,
                current_symbol_id = transition.CurrentSymbolId,
                previous_fqn = transition.PreviousFullyQualifiedName,
                current_fqn = transition.CurrentFullyQualifiedName,
                transition_kind = transition.Kind.ToString()
            };

            // All SymbolTransitionKind values (Rename, Move, RenameAndMove) are handled — exhaustive, no default needed
            switch (transition.Kind)
            {
                case SymbolTransitionKind.Rename:
                    changes.Add(MakeChange(fromSnapshotId, toSnapshotId,
                        ChangeType.SymbolRenamed, transition.CurrentSymbolId, detail));
                    break;
                case SymbolTransitionKind.Move:
                    changes.Add(MakeChange(fromSnapshotId, toSnapshotId,
                        ChangeType.SymbolMoved, transition.CurrentSymbolId, detail));
                    break;
                case SymbolTransitionKind.RenameAndMove:
                    changes.Add(MakeChange(fromSnapshotId, toSnapshotId,
                        ChangeType.SymbolRenamed, transition.CurrentSymbolId, detail));
                    changes.Add(MakeChange(fromSnapshotId, toSnapshotId,
                        ChangeType.SymbolMoved, transition.CurrentSymbolId, detail));
                    break;
            }
        }

        changes.RemoveAll(c =>
            (c.ChangeType == ChangeType.SymbolRemoved && resolution.ConsumedRemovedIds.Contains(c.SymbolId)) ||
            (c.ChangeType == ChangeType.SymbolAdded && resolution.ConsumedAddedIds.Contains(c.SymbolId)));
    }

    private static void DiffEdges(List<EdgeRecord> fromEdges, List<EdgeRecord> toEdges, string fromSnapshotId, string toSnapshotId, List<SemanticChange> changes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fromByKey = fromEdges.ToDictionary(EdgeKey);
        var toByKey = toEdges.ToDictionary(EdgeKey);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var edge in toEdges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = EdgeKey(edge);
            if (!fromByKey.TryGetValue(key, out var previous))
            {
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.EdgeAdded, edge.SourceSymbolId, new { source = edge.SourceSymbolId, target = edge.TargetSymbolId, kind = edge.Kind }));
                continue;
            }

            if (!EvidenceEquals(previous, edge))
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.EdgeEvidenceChanged, edge.SourceSymbolId, new
                {
                    source = edge.SourceSymbolId,
                    target = edge.TargetSymbolId,
                    kind = edge.Kind,
                    before = EvidencePayload(previous),
                    after = EvidencePayload(edge)
                }));

            if (!LocationEquals(previous, edge))
                changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.EdgeLocationChanged, edge.SourceSymbolId, new
                {
                    source = edge.SourceSymbolId,
                    target = edge.TargetSymbolId,
                    kind = edge.Kind,
                    before = LocationPayload(previous),
                    after = LocationPayload(edge)
                }));
        }

        cancellationToken.ThrowIfCancellationRequested();
        changes.AddRange(fromEdges
            .Where(edge => !toByKey.ContainsKey(EdgeKey(edge)))
            .Select(edge => MakeChange(fromSnapshotId, toSnapshotId, ChangeType.EdgeRemoved, edge.SourceSymbolId, new { source = edge.SourceSymbolId, target = edge.TargetSymbolId, kind = edge.Kind })));
        cancellationToken.ThrowIfCancellationRequested();

        static (string source, string target, string kind) EdgeKey(EdgeRecord edge)
        {
            return (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
        }

        static bool EvidenceEquals(EdgeRecord left, EdgeRecord right)
        {
            return string.Equals(left.Provenance, right.Provenance, StringComparison.Ordinal)
                   && string.Equals(NormalizeTypeArguments(left.TypeArgumentsJson), NormalizeTypeArguments(right.TypeArgumentsJson), StringComparison.Ordinal)
                   && string.Equals(NormalizeReceiverConstraints(left.ReceiverTypeConstraintsJson), NormalizeReceiverConstraints(right.ReceiverTypeConstraintsJson), StringComparison.Ordinal)
                   && left.IsCrossGenerated == right.IsCrossGenerated;
        }

        static string? NormalizeTypeArguments(string? json)
        {
            var variants = EdgeMerge.DeserializeTypeArguments(json);
            return variants.Count == 0 ? null : EdgeMerge.SerializeTypeArguments(variants);
        }

        static string? NormalizeReceiverConstraints(string? json)
        {
            var alternatives = CanonicalSetJson.Deserialize(json);
            return alternatives.Count == 0 ? null : CanonicalSetJson.Serialize(alternatives);
        }

        static object EvidencePayload(EdgeRecord edge)
        {
            return new
            {
                provenance = edge.Provenance,
                type_arguments_json = edge.TypeArgumentsJson,
                receiver_type_constraints_json = edge.ReceiverTypeConstraintsJson,
                is_cross_generated = edge.IsCrossGenerated
            };
        }

        static bool LocationEquals(EdgeRecord left, EdgeRecord right)
        {
            return string.Equals(left.SourceDocumentPath, right.SourceDocumentPath, StringComparison.Ordinal)
                   && left.SourceStartLine == right.SourceStartLine
                   && left.SourceStartColumn == right.SourceStartColumn
                   && left.SourceEndLine == right.SourceEndLine
                   && left.SourceEndColumn == right.SourceEndColumn;
        }

        static object LocationPayload(EdgeRecord edge)
        {
            return new
            {
                document_path = edge.SourceDocumentPath,
                // Edges persist Roslyn-native 0-based lines; convert at the emit
                // boundary through the LineNumbers choke point so the detail a
                // consumer reads is 1-based (matching --line=).
                start_line = LineNumbers.ToOneBased(edge.SourceStartLine),
                start_column = edge.SourceStartColumn,
                end_line = LineNumbers.ToOneBased(edge.SourceEndLine),
                end_column = edge.SourceEndColumn
            };
        }
    }

    private List<string> GetSymbolIdsInSnapshot(string snapshotId, CancellationToken cancellationToken)
    {
        return _store.GetSymbolIdsInSnapshot(snapshotId, cancellationToken);
    }

    private SymbolDiffInfo? ReadSymbolDiffInfo(string symbolId, string snapshotId)
    {
        var info = _declarationStore.GetSymbolInfo(symbolId, snapshotId);
        return info == null ? null : new SymbolDiffInfo(info.SymbolId.DocCommentId, info.FullyQualifiedName, info.MetadataJson, info.Kind);
    }

    private static List<SemanticChange> CompareMetadata(string symbolId, string? fromJson, string? toJson, string fromSnapshotId, string toSnapshotId)
    {
        var changes = new List<SemanticChange>();

        // Equal strings parse to equal dictionaries, so every comparison below reports no change.
        if (string.Equals(fromJson, toJson, StringComparison.Ordinal))
            return changes;

        var fromMeta = ToMetadataDictionary(SymbolMetadata.Parse(fromJson, symbolId));
        var toMeta = ToMetadataDictionary(SymbolMetadata.Parse(toJson, symbolId));

        foreach (var entry in MetadataComparisons)
            // All MetadataComparisonKind values (String, Array, Scalar) handled — exhaustive
            switch (entry.Kind)
            {
                case MetadataComparisonKind.String:
                    CompareStringMetadata(entry.Key, entry.ChangeType);
                    break;
                case MetadataComparisonKind.Array:
                    CompareArrayMetadata(entry.Key, entry.ChangeType, entry.AbsentMeansEmpty);
                    break;
                case MetadataComparisonKind.Scalar:
                    CompareScalarMetadata(entry.Key, entry.ChangeType);
                    break;
            }

        return changes;

        void CompareStringMetadata(string key, string changeType)
        {
            var from = GetMetaString(fromMeta, key);
            var to = GetMetaString(toMeta, key);
            if (from != null && to != null && from != to) changes.Add(MakeChange(fromSnapshotId, toSnapshotId, changeType, symbolId, new { before = from, after = to }));
        }

        void CompareArrayMetadata(string key, string changeType, bool absentMeansEmpty)
        {
            var from = GetMetaArray(fromMeta, key, absentMeansEmpty);
            var to = GetMetaArray(toMeta, key, absentMeansEmpty);
            if (from != null && to != null && !from.SequenceEqual(to)) changes.Add(MakeChange(fromSnapshotId, toSnapshotId, changeType, symbolId, new { before = from, after = to }));
        }

        void CompareScalarMetadata(string key, string changeType)
        {
            if (!fromMeta.TryGetValue(key, out var before) || !toMeta.TryGetValue(key, out var after) ||
                before.GetRawText() == after.GetRawText())
                return;

            changes.Add(MakeChange(fromSnapshotId, toSnapshotId, changeType, symbolId,
                new { field = key, before, after }));
        }
    }

    private static Dictionary<string, JsonElement> ToMetadataDictionary(JsonElement? metadata)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (metadata is null)
            return dictionary;
        foreach (var property in metadata.Value.EnumerateObject())
            dictionary[property.Name] = property.Value;
        return dictionary;
    }

    private (List<SemanticChange> Changes, int Skipped) CompareSource(string symbolId, string fromSnapshotId, string toSnapshotId,
        IndexedSymbolKind fromKind, IndexedSymbolKind toKind, bool signatureChanged, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changes = new List<SemanticChange>();

        var fromSig = _declarationStore.GetSymbolSource(symbolId, fromSnapshotId, ViewKind.Signature);
        cancellationToken.ThrowIfCancellationRequested();
        var toSig = _declarationStore.GetSymbolSource(symbolId, toSnapshotId, ViewKind.Signature);
        cancellationToken.ThrowIfCancellationRequested();

        if (fromSig == null || toSig == null)
        {
            if (fromSig == null && toSig == null)
                return (changes, 0);

            changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.ComparisonUnavailable, symbolId,
                new { reason = $"Source comparison unavailable: from_signature={(fromSig == null ? "missing" : "present")}, to_signature={(toSig == null ? "missing" : "present")}" }));
            return (changes, 1);
        }

        if (signatureChanged)
            return (changes, 0);

        var fromBody = _declarationStore.GetSymbolSource(symbolId, fromSnapshotId, ViewKind.Body);
        cancellationToken.ThrowIfCancellationRequested();
        var toBody = _declarationStore.GetSymbolSource(symbolId, toSnapshotId, ViewKind.Body);
        cancellationToken.ThrowIfCancellationRequested();

        if ((fromSig != toSig || fromBody != toBody) &&
            (!TryNormalizeBody(fromKind, fromSig, ref fromBody) || !TryNormalizeBody(toKind, toSig, ref toBody)))
        {
            changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.ComparisonUnavailable, symbolId,
                new { reason = "Cannot separate the stored member body from its signature." }));
            return (changes, 1);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (fromBody != toBody)
            changes.Add(MakeChange(fromSnapshotId, toSnapshotId, ChangeType.BodyOnlyChanged, symbolId, new { note = "signature unchanged, body differs" }));

        return (changes, 0);
    }

    private static bool TryNormalizeBody(IndexedSymbolKind kind, string source, ref string? body)
    {
        if (body != null || kind is not (IndexedSymbolKind.Field or IndexedSymbolKind.Event or
            IndexedSymbolKind.Method or IndexedSymbolKind.Property))
            return true;

        if (kind == IndexedSymbolKind.Method && source.StartsWith('('))
            return !SyntaxFactory.ParseParameterList(source).ContainsDiagnostics;

        var member = ParseStoredMember(kind, source);
        if (member == null)
            return false;

        if (DeclarationSpanComputer.BodyRange(member) is { } range)
            body = member.SyntaxTree.GetText().ToString(range);
        return true;
    }

    private static Microsoft.CodeAnalysis.SyntaxNode? ParseStoredMember(IndexedSymbolKind kind, string source)
    {
        if (SyntaxFactory.ParseMemberDeclaration(source) is { ContainsDiagnostics: false } member)
            return member;

        if (kind is IndexedSymbolKind.Field or IndexedSymbolKind.Event)
        {
            if (SyntaxFactory.ParseMemberDeclaration("int " + source + ";") is
                FieldDeclarationSyntax { ContainsDiagnostics: false, Declaration.Variables.Count: 1 } field)
                return field.Declaration.Variables[0];

            if (kind == IndexedSymbolKind.Field && SyntaxFactory.ParseMemberDeclaration("enum E { " + source + " }") is
                EnumDeclarationSyntax { ContainsDiagnostics: false, Members.Count: 1 } enumeration)
                return enumeration.Members[0];
        }

        if (kind == IndexedSymbolKind.Method)
        {
            if (source.StartsWith("=>", StringComparison.Ordinal) &&
                SyntaxFactory.ParseMemberDeclaration("int P " + source + ";") is
                    PropertyDeclarationSyntax { ContainsDiagnostics: false, ExpressionBody: not null } property)
                return property;

            foreach (var header in new[] { "int P", "event Action E" })
            {
                if (SyntaxFactory.ParseMemberDeclaration(header + " { " + source + " }") is
                    BasePropertyDeclarationSyntax { ContainsDiagnostics: false, AccessorList.Accessors.Count: 1 } owner)
                    return owner.AccessorList.Accessors[0];
            }
        }

        return null;
    }

    private static string? GetMetaString(Dictionary<string, JsonElement> meta, string key)
    {
        if (meta.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    private static List<string>? GetMetaArray(Dictionary<string, JsonElement> meta, string key, bool absentMeansEmpty = false)
    {
        if (meta.TryGetValue(key, out var el))
            return el.ValueKind == JsonValueKind.Array
                ? [.. el.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)]
                : null;
        return absentMeansEmpty && meta.Count > 0 ? [] : null;
    }

    private static SemanticChange MakeChange(string? fromSnapshotId, string? toSnapshotId, string changeType, string symbolId, object? detail)
    {
        return new SemanticChange
        {
            ChangeId = string.Empty,
            FromSnapshotId = fromSnapshotId ?? string.Empty,
            ToSnapshotId = toSnapshotId ?? string.Empty,
            ChangeType = changeType,
            SymbolId = symbolId,
            DetailJson = detail != null ? JsonSerializer.Serialize(detail) : null,
            CreatedAtUtc = DateTime.UtcNow
        };
    }

    private enum MetadataComparisonKind
    {
        String,
        Array,
        Scalar
    }

    private readonly record struct MetadataComparisonEntry(
        string Key,
        string ChangeType,
        MetadataComparisonKind Kind,
        bool AbsentMeansEmpty = false);
}
