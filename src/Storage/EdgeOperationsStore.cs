using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace Lurp.Storage;

internal sealed record CarriedEdgeRow(
    long EdgeId,
    string SourceSymbolId,
    string TargetSymbolId,
    string Kind,
    string? SourceDocumentPath,
    int TotalSites,
    int RetainedSites);

internal sealed class CarriedEdgeSelection
{
    internal HashSet<string> AffectedSources { get; } = new(StringComparer.Ordinal);
    internal List<CarriedEdgeRow> Eligible { get; } = [];
    internal Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), CarriedEdgeRow> ByKey { get; } = new();
    internal List<long> ProjectLocatedEdgeIds { get; } = [];
    internal List<long> ProjectUnlocatedEdgeIds { get; } = [];
    internal List<long> ProjectUnlocatedShrinkEdgeIds { get; } = [];
    internal List<long> ProjectRetiredZeroEdgeIds { get; } = [];
}

internal sealed class EdgeOperationsStore
{
    internal static readonly AsyncLocal<Action?> EdgeSaveTestFault = new();
    private const string SiteOrderSql =
        "document_path COLLATE lurp_ordinal, start_line, start_column, end_line, end_column";

    private const int BatchChunkSize = 2000;

    internal const int SitePayloadSchemaVersion = 61;

    private static readonly string WinnerGuard =
        $"(@keepUnlocated = 0 OR edges.source_document_path IS NOT NULL OR lurp_provenance_rank(winner.provenance) >= lurp_provenance_rank(edges.provenance))";

    internal static readonly string ProjectEvidenceSql = $"""
        UPDATE edges
        SET provenance = CASE WHEN {WinnerGuard} THEN winner.provenance ELSE edges.provenance END,
            extractor_version = CASE WHEN {WinnerGuard} THEN winner.extractor_version ELSE edges.extractor_version END,
            is_cross_generated = CASE WHEN {WinnerGuard} THEN winner.is_cross_generated ELSE edges.is_cross_generated END,
            source_document_path = CASE WHEN {WinnerGuard} THEN winner.document_path ELSE edges.source_document_path END,
            source_start_line = CASE WHEN {WinnerGuard} THEN winner.start_line ELSE edges.source_start_line END,
            source_start_column = CASE WHEN {WinnerGuard} THEN winner.start_column ELSE edges.source_start_column END,
            source_end_line = CASE WHEN {WinnerGuard} THEN winner.end_line ELSE edges.source_end_line END,
            source_end_column = CASE WHEN {WinnerGuard} THEN winner.end_column ELSE edges.source_end_column END,
            type_arguments_json = projected.type_arguments_json,
            receiver_type_constraints_json = projected.receiver_type_constraints_json
        FROM edge_sites AS winner
        JOIN (
            SELECT edge_id,
                   lurp_finalize_type_arguments(lurp_collect_type_arguments(type_arguments_json)) AS type_arguments_json,
                   lurp_finalize_receiver_constraints(lurp_collect_receiver_constraints(receiver_type_constraints_json)) AS receiver_type_constraints_json
            FROM edge_sites
            WHERE edge_id IN (SELECT value FROM json_each(@edgeIds))
            GROUP BY edge_id
        ) AS projected
        JOIN (
            SELECT edge_id, rowid AS winner_rowid
            FROM (
                SELECT edge_id, rowid,
                       ROW_NUMBER() OVER (
                           PARTITION BY edge_id
                           ORDER BY lurp_provenance_rank(provenance) DESC, {SiteOrderSql}, provenance COLLATE lurp_ordinal
                       ) AS rank
                FROM edge_sites
                WHERE edge_id IN (SELECT value FROM json_each(@edgeIds))
            )
            WHERE rank = 1
        ) AS selected
        WHERE edges.edge_id IN (SELECT value FROM json_each(@edgeIds))
          AND projected.edge_id = edges.edge_id
          AND selected.edge_id = edges.edge_id
          AND selected.winner_rowid = winner.rowid
          AND (@locatedOnly = 0 OR edges.source_document_path IS NOT NULL)
          AND (
              (CASE WHEN {WinnerGuard} THEN winner.provenance ELSE edges.provenance END) IS NOT edges.provenance
              OR (CASE WHEN {WinnerGuard} THEN winner.extractor_version ELSE edges.extractor_version END) IS NOT edges.extractor_version
              OR (CASE WHEN {WinnerGuard} THEN winner.is_cross_generated ELSE edges.is_cross_generated END) IS NOT edges.is_cross_generated
              OR (CASE WHEN {WinnerGuard} THEN winner.document_path ELSE edges.source_document_path END) IS NOT edges.source_document_path
              OR (CASE WHEN {WinnerGuard} THEN winner.start_line ELSE edges.source_start_line END) IS NOT edges.source_start_line
              OR (CASE WHEN {WinnerGuard} THEN winner.start_column ELSE edges.source_start_column END) IS NOT edges.source_start_column
              OR (CASE WHEN {WinnerGuard} THEN winner.end_line ELSE edges.source_end_line END) IS NOT edges.source_end_line
              OR (CASE WHEN {WinnerGuard} THEN winner.end_column ELSE edges.source_end_column END) IS NOT edges.source_end_column
              OR projected.type_arguments_json IS NOT edges.type_arguments_json
              OR projected.receiver_type_constraints_json IS NOT edges.receiver_type_constraints_json
          );
        """;

    private const string ClearRetiredPayloadSql = """
        UPDATE edges
        SET type_arguments_json = NULL,
            receiver_type_constraints_json = NULL
        WHERE edge_id IN (SELECT value FROM json_each(@edgeIds))
          AND NOT EXISTS (SELECT 1 FROM edge_sites WHERE edge_id = edges.edge_id)
          AND (type_arguments_json IS NOT NULL OR receiver_type_constraints_json IS NOT NULL);
        """;

    private readonly SqliteConnection _connection;

    public EdgeOperationsStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        // Use the same UTF-16 path order as EdgeMerge.CompareSites.
        _connection.CreateFunction<string?, string?, string?>("lurp_merge_registration", RegistrationFacts.Merge, isDeterministic: true);
        _connection.CreateFunction<string?, string?, string?>("lurp_merge_type_arguments", EdgeMerge.MergeTypeArguments, isDeterministic: true);
        _connection.CreateFunction<string?, string?, string?>("lurp_merge_receiver_constraints", CanonicalSetJson.Merge, isDeterministic: true);
        _connection.CreateFunction<string?, string?, string?>("lurp_merge_identity_set", CanonicalSetJson.MergeFlat, isDeterministic: true);
        _connection.CreateAggregate<string?, string?>("lurp_collect_type_arguments", CollectPayload, isDeterministic: true);
        _connection.CreateAggregate<string?, string?>("lurp_collect_receiver_constraints", CollectPayload, isDeterministic: true);
        _connection.CreateFunction<string?, string?>("lurp_finalize_type_arguments", FinalizeTypeArguments, isDeterministic: true);
        _connection.CreateFunction<string?, string?>("lurp_finalize_receiver_constraints", FinalizeReceiverConstraints, isDeterministic: true);
        _connection.CreateCollation("lurp_ordinal", string.CompareOrdinal);
        _connection.CreateFunction<string?, int>("lurp_provenance_rank", EdgeMerge.ProvenanceRank, isDeterministic: true);
    }

    private static string? CollectPayload(string? accumulated, string? value)
    {
        if (value == null)
            return accumulated;
        return accumulated == null ? value : accumulated + "\u001f" + value;
    }

    private static string? FinalizeTypeArguments(string? collected) =>
        EdgeMerge.MergeTypeArgumentsMany(SplitCollected(collected));

    private static string? FinalizeReceiverConstraints(string? collected) =>
        CanonicalSetJson.MergeMany(SplitCollected(collected));

    private static string?[] SplitCollected(string? collected) =>
        collected == null ? [] : collected.Split('\u001f');

    /// <summary>
    ///     Collapses the batch by (source, target, kind) (D6), then merges it into the rows
    ///     of the snapshot. Every boundary endpoint of the batch becomes a graph node.
    /// </summary>
    /// <returns>The number of relations in the collapsed batch.</returns>
    public int SaveEdges(string snapshotId, IEnumerable<EdgeRecord> edges)
    {
        var collapsed = EdgeMerge.CollapseBatch(edges);
        WriteCollapsed(snapshotId, collapsed, BoundaryNodeIds(collapsed));
        return collapsed.Count;
    }

    internal FilteredEdgeBatch FilterIndexEdges(
        SqliteTransaction? transaction,
        string snapshotId,
        IEnumerable<EdgeRecord> edges,
        IReadOnlySet<string> excludedSymbolIds,
        IReadOnlySet<string>? declaredSymbolIds,
        IReadOnlyList<CarriedEdgeKey>? carriedEdges,
        IReadOnlySet<string>? carriedBoundaryIds,
        IReadOnlySet<string>? generalCarriedBoundaryIds = null)
    {
        ArgumentNullException.ThrowIfNull(excludedSymbolIds);
        var collapsed = EdgeMerge.CollapseBatch(edges);
        var declared = declaredSymbolIds ?? ReadDeclaredSymbolIds(transaction, snapshotId);
        return OrphanEdgeClassifier.Filter(collapsed, declared, excludedSymbolIds,
            carriedEdges ?? [], carriedBoundaryIds, generalCarriedBoundaryIds);
    }

    /// <summary>Writes the surviving relations, their sites and their graph nodes in one transaction.</summary>
    public void SaveFilteredEdges(string snapshotId, FilteredEdgeBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        WriteCollapsed(snapshotId, batch.Survivors, batch.GraphNodeIds);
    }

    private static IEnumerable<string> BoundaryNodeIds(IEnumerable<EdgeRecord> collapsed)
    {
        foreach (var edge in collapsed)
        {
            if (edge.SourceIsBoundary) yield return edge.SourceSymbolId;
            if (edge.TargetIsBoundary) yield return edge.TargetSymbolId;
        }
    }

    internal HashSet<string> ReadDeclaredSymbolIds(SqliteTransaction? transaction, string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT symbol_id
            FROM snapshot_symbols
            WHERE snapshot_id = @snapshotId
            ORDER BY symbol_id;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private readonly record struct ExistingEdgeInfo(long EdgeId, string? TypeArgumentsJson, string? ReceiverTypeConstraintsJson);

    private void WriteCollapsed(string snapshotId, IReadOnlyList<EdgeRecord> collapsed, IEnumerable<string> graphNodeIds)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            EdgeSaveTestFault.Value?.Invoke();
            using var memberCmd = _connection.CreateCommand();
            memberCmd.Transaction = transaction;
            memberCmd.CommandText = """
                INSERT OR IGNORE INTO snapshot_graph_nodes (snapshot_id, node_id)
                VALUES (@snapshotId, @nodeId);
                """;
            memberCmd.Parameters.Add(new SqliteParameter("@snapshotId", snapshotId));
            var memberNodeParam = memberCmd.Parameters.Add(new SqliteParameter("@nodeId", null));

            foreach (var nodeId in graphNodeIds)
            {
                memberNodeParam.Value = nodeId;
                memberCmd.ExecuteNonQuery();
            }

            using var insertSession = new EdgeInsertSession(_connection, transaction, snapshotId);
            using var siteSession = new SiteWriteSession(_connection, transaction);
            using var mergeSession = new ExistingEdgeMergeSession(_connection, transaction);

            var existing = FetchExistingEdges(snapshotId, collapsed, transaction);
            var mergedEdges = new List<long>(existing.Count);
            foreach (var edge in collapsed)
            {
                var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
                var wroteSites = edge.Evidence.Count > 0;
                if (existing.TryGetValue(key, out var existingEdge))
                {
                    var edgeId = existingEdge.EdgeId;
                    if (wroteSites)
                    {
                        mergedEdges.Add(edgeId);
                    }
                    else
                    {
                        var mergedTypeArguments = EdgeMerge.MergeTypeArguments(existingEdge.TypeArgumentsJson, edge.TypeArgumentsJson);
                        var mergedConstraints = CanonicalSetJson.Merge(existingEdge.ReceiverTypeConstraintsJson, edge.ReceiverTypeConstraintsJson);
                        mergeSession.UpdatePayloads(edgeId, mergedTypeArguments, mergedConstraints);
                    }
                    if (edge.SourceDocumentPath == null)
                        mergeSession.PromoteUnlocatedWinner(edgeId, edge);
                    siteSession.WriteSites(edgeId, edge.Evidence);
                }
                else
                {
                    var edgeId = insertSession.Insert(edge);
                    siteSession.WriteSites(edgeId, edge.Evidence);
                }
            }

            ProjectEvidence(transaction, mergedEdges, keepUnlocated: true);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), ExistingEdgeInfo>
        FetchExistingEdges(string snapshotId, IReadOnlyList<EdgeRecord> edges, SqliteTransaction transaction)
    {
        var existing = new Dictionary<(string, string, string), ExistingEdgeInfo>();

        using (var anyCmd = _connection.CreateCommand())
        {
            anyCmd.Transaction = transaction;
            anyCmd.CommandText = "SELECT 1 FROM edges WHERE snapshot_id = @snapshotId LIMIT 1;";
            anyCmd.Parameters.Add(new SqliteParameter("@snapshotId", snapshotId));
            if (anyCmd.ExecuteScalar() == null)
                return existing;
        }

        using var lookupCmd = _connection.CreateCommand();
        lookupCmd.Transaction = transaction;
        lookupCmd.CommandText = """
            SELECT e.source_symbol_id, e.target_symbol_id, e.kind, e.edge_id,
                   e.type_arguments_json, e.receiver_type_constraints_json
            FROM json_each(@triples) j
            CROSS JOIN edges e
              ON e.snapshot_id = @snapshotId
             AND e.source_symbol_id = json_extract(j.value, '$[0]')
             AND e.target_symbol_id = json_extract(j.value, '$[1]')
             AND e.kind = json_extract(j.value, '$[2]');
            """;
        lookupCmd.Parameters.Add(new SqliteParameter("@snapshotId", snapshotId));
        var triplesParam = lookupCmd.Parameters.Add(new SqliteParameter("@triples", string.Empty));

        for (var offset = 0; offset < edges.Count; offset += BatchChunkSize)
        {
            triplesParam.Value = JsonSerializer.Serialize(
                edges.Skip(offset).Take(BatchChunkSize).Select(static e => new[] { e.SourceSymbolId, e.TargetSymbolId, e.Kind }));

            using var reader = lookupCmd.ExecuteReader();
            while (reader.Read())
            {
                var key = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                existing[key] = new ExistingEdgeInfo(
                    reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5));
            }
        }

        return existing;
    }

    private void ProjectEvidence(SqliteTransaction transaction, List<long> edgeIds,
        bool keepUnlocated, bool locatedOnly = false, bool clearZeroSurvivor = false)
    {
        if (edgeIds.Count == 0)
            return;

        var distinctIds = new List<long>(edgeIds.Count);
        var seen = new HashSet<long>();
        foreach (var edgeId in edgeIds)
        {
            if (seen.Add(edgeId))
                distinctIds.Add(edgeId);
        }

        distinctIds.Sort();

        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ProjectEvidenceSql;
        var idsParam = command.Parameters.Add("@edgeIds", SqliteType.Text);
        command.Parameters.AddWithValue("@locatedOnly", locatedOnly);
        command.Parameters.AddWithValue("@keepUnlocated", keepUnlocated);
        command.Prepare();

        for (var offset = 0; offset < distinctIds.Count; offset += BatchChunkSize)
        {
            idsParam.Value = JsonSerializer.Serialize(distinctIds.Skip(offset).Take(BatchChunkSize));
            command.ExecuteNonQuery();
        }

        if (!clearZeroSurvivor)
            return;

        using var clear = _connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = ClearRetiredPayloadSql;
        var clearIdsParam = clear.Parameters.Add("@edgeIds", SqliteType.Text);
        clear.Prepare();
        for (var offset = 0; offset < distinctIds.Count; offset += BatchChunkSize)
        {
            clearIdsParam.Value = JsonSerializer.Serialize(distinctIds.Skip(offset).Take(BatchChunkSize));
            clear.ExecuteNonQuery();
        }
    }

    private sealed class EdgeInsertSession : IDisposable
    {
        private readonly SqliteCommand _insertCmd;
        private readonly SqliteParameter _src;
        private readonly SqliteParameter _tgt;
        private readonly SqliteParameter _kind;
        private readonly SqliteParameter _prov;
        private readonly SqliteParameter _ver;
        private readonly SqliteParameter _doc;
        private readonly SqliteParameter _sl;
        private readonly SqliteParameter _sc;
        private readonly SqliteParameter _el;
        private readonly SqliteParameter _ec;
        private readonly SqliteParameter _cg;
        private readonly SqliteParameter _ta;
        private readonly SqliteParameter _rc;

        public EdgeInsertSession(SqliteConnection connection, SqliteTransaction transaction, string snapshotId)
        {
            _insertCmd = connection.CreateCommand();
            _insertCmd.Transaction = transaction;
            _insertCmd.CommandText = """
                INSERT INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version, source_document_path, source_start_line, source_start_column, source_end_line, source_end_column, is_cross_generated, type_arguments_json, receiver_type_constraints_json)
                VALUES (@snapshotId, @sourceSymbolId, @targetSymbolId, @kind, @provenance, @extractorVersion, @sourceDocumentPath, @sourceStartLine, @sourceStartColumn, @sourceEndLine, @sourceEndColumn, @isCrossGenerated, @typeArgumentsJson, @receiverTypeConstraintsJson)
                RETURNING edge_id;
                """;
            _insertCmd.Parameters.Add(new SqliteParameter("@snapshotId", snapshotId));
            _src = _insertCmd.Parameters.Add(new SqliteParameter("@sourceSymbolId", null));
            _tgt = _insertCmd.Parameters.Add(new SqliteParameter("@targetSymbolId", null));
            _kind = _insertCmd.Parameters.Add(new SqliteParameter("@kind", null));
            _prov = _insertCmd.Parameters.Add(new SqliteParameter("@provenance", null));
            _ver = _insertCmd.Parameters.Add(new SqliteParameter("@extractorVersion", null));
            _doc = _insertCmd.Parameters.Add(new SqliteParameter("@sourceDocumentPath", null));
            _sl = _insertCmd.Parameters.Add(new SqliteParameter("@sourceStartLine", null));
            _sc = _insertCmd.Parameters.Add(new SqliteParameter("@sourceStartColumn", null));
            _el = _insertCmd.Parameters.Add(new SqliteParameter("@sourceEndLine", null));
            _ec = _insertCmd.Parameters.Add(new SqliteParameter("@sourceEndColumn", null));
            _cg = _insertCmd.Parameters.Add(new SqliteParameter("@isCrossGenerated", null));
            _ta = _insertCmd.Parameters.Add(new SqliteParameter("@typeArgumentsJson", null));
            _rc = _insertCmd.Parameters.Add(new SqliteParameter("@receiverTypeConstraintsJson", null));
        }

        public long Insert(EdgeRecord edge)
        {
            _src.Value = edge.SourceSymbolId;
            _tgt.Value = edge.TargetSymbolId;
            _kind.Value = edge.Kind;
            _prov.Value = (object?)edge.Provenance ?? DBNull.Value;
            _ver.Value = (object?)edge.ExtractorVersion ?? DBNull.Value;
            _doc.Value = (object?)edge.SourceDocumentPath ?? DBNull.Value;
            _sl.Value = (object?)edge.SourceStartLine ?? DBNull.Value;
            _sc.Value = (object?)edge.SourceStartColumn ?? DBNull.Value;
            _el.Value = (object?)edge.SourceEndLine ?? DBNull.Value;
            _ec.Value = (object?)edge.SourceEndColumn ?? DBNull.Value;
            _cg.Value = edge.IsCrossGenerated;
            _ta.Value = (object?)edge.TypeArgumentsJson ?? DBNull.Value;
            _rc.Value = (object?)edge.ReceiverTypeConstraintsJson ?? DBNull.Value;
            return Convert.ToInt64(_insertCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        public void Dispose() => _insertCmd.Dispose();
    }

    private sealed class ExistingEdgeMergeSession : IDisposable
    {
        private readonly SqliteCommand _updateCmd;
        private readonly SqliteCommand _promoteCmd;
        private readonly SqliteParameter _updateEdgeId;
        private readonly SqliteParameter _updateTypeArguments;
        private readonly SqliteParameter _updateConstraints;
        private readonly SqliteParameter _promoteEdgeId;
        private readonly SqliteParameter _promoteProvenance;
        private readonly SqliteParameter _promoteVersion;
        private readonly SqliteParameter _promoteCrossGenerated;
        private readonly SqliteParameter _promoteRank;
        private bool _updatePrepared;
        private bool _promotePrepared;

        public ExistingEdgeMergeSession(SqliteConnection connection, SqliteTransaction transaction)
        {
            _updateCmd = connection.CreateCommand();
            _updateCmd.Transaction = transaction;
            _updateCmd.CommandText = """
                UPDATE edges
                SET type_arguments_json = @typeArguments, receiver_type_constraints_json = @constraints
                WHERE edge_id = @edgeId
                  AND (type_arguments_json IS NOT @typeArguments OR receiver_type_constraints_json IS NOT @constraints);
                """;
            _updateTypeArguments = _updateCmd.Parameters.Add("@typeArguments", SqliteType.Text);
            _updateConstraints = _updateCmd.Parameters.Add("@constraints", SqliteType.Text);
            _updateEdgeId = _updateCmd.Parameters.Add("@edgeId", SqliteType.Integer);

            _promoteCmd = connection.CreateCommand();
            _promoteCmd.Transaction = transaction;
            _promoteCmd.CommandText = """
                UPDATE edges
                SET provenance = @provenance, extractor_version = @version, is_cross_generated = @crossGenerated,
                    source_document_path = NULL, source_start_line = NULL, source_start_column = NULL,
                    source_end_line = NULL, source_end_column = NULL
                WHERE edge_id = @edgeId AND @rank > lurp_provenance_rank(provenance);
                """;
            _promoteProvenance = _promoteCmd.Parameters.Add("@provenance", SqliteType.Text);
            _promoteVersion = _promoteCmd.Parameters.Add("@version", SqliteType.Text);
            _promoteCrossGenerated = _promoteCmd.Parameters.Add("@crossGenerated", SqliteType.Integer);
            _promoteEdgeId = _promoteCmd.Parameters.Add("@edgeId", SqliteType.Integer);
            _promoteRank = _promoteCmd.Parameters.Add("@rank", SqliteType.Integer);
        }

        public void UpdatePayloads(long edgeId, string? typeArguments, string? constraints)
        {
            if (!_updatePrepared)
            {
                _updateCmd.Prepare();
                _updatePrepared = true;
            }

            _updateEdgeId.Value = edgeId;
            _updateTypeArguments.Value = (object?)typeArguments ?? DBNull.Value;
            _updateConstraints.Value = (object?)constraints ?? DBNull.Value;
            _updateCmd.ExecuteNonQuery();
        }

        public void PromoteUnlocatedWinner(long edgeId, EdgeRecord edge)
        {
            if (!_promotePrepared)
            {
                _promoteCmd.Prepare();
                _promotePrepared = true;
            }

            _promoteEdgeId.Value = edgeId;
            _promoteProvenance.Value = (object?)edge.Provenance ?? DBNull.Value;
            _promoteVersion.Value = (object?)edge.ExtractorVersion ?? DBNull.Value;
            _promoteCrossGenerated.Value = edge.IsCrossGenerated ? 1 : 0;
            _promoteRank.Value = EdgeMerge.ProvenanceRank(edge.Provenance);
            _promoteCmd.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _updateCmd.Dispose();
            _promoteCmd.Dispose();
        }
    }

    private sealed class SiteWriteSession : IDisposable
    {
        private readonly SqliteCommand _insertCmd;
        private readonly SqliteParameter _edgeId;
        private readonly SqliteParameter _doc;
        private readonly SqliteParameter _sl;
        private readonly SqliteParameter _sc;
        private readonly SqliteParameter _el;
        private readonly SqliteParameter _ec;
        private readonly SqliteParameter _provenance;
        private readonly SqliteParameter _version;
        private readonly SqliteParameter _crossGenerated;
        private readonly SqliteParameter _catchFilter;
        private readonly SqliteParameter _registration;
        private readonly SqliteParameter _typeArguments;
        private readonly SqliteParameter _receiverConstraints;
        private readonly SqliteParameter _targetIdentities;
        private readonly SqliteParameter _inAttributeArgument;

        public SiteWriteSession(SqliteConnection connection, SqliteTransaction transaction)
        {
            _insertCmd = connection.CreateCommand();
            _insertCmd.Transaction = transaction;
            _insertCmd.CommandText = """
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column,
                                        extractor_version, is_cross_generated,
                                        catch_filter_json, registration_json, type_arguments_json, receiver_type_constraints_json,
                                        target_assembly_identities_json, in_attribute_argument)
                VALUES (@edgeId, @provenance, @doc, @sl, @sc, @el, @ec, @version, @crossGenerated,
                        @catchFilter, @registration, @typeArguments, @receiverConstraints, @targetIdentities, @inAttributeArgument)
                ON CONFLICT (edge_id, provenance, document_path, start_line, start_column, end_line, end_column)
                DO UPDATE SET
                    extractor_version = CASE
                        WHEN (excluded.extractor_version COLLATE lurp_ordinal, excluded.is_cross_generated)
                             < (edge_sites.extractor_version COLLATE lurp_ordinal, edge_sites.is_cross_generated)
                        THEN excluded.extractor_version ELSE edge_sites.extractor_version END,
                    is_cross_generated = CASE
                        WHEN (excluded.extractor_version COLLATE lurp_ordinal, excluded.is_cross_generated)
                             < (edge_sites.extractor_version COLLATE lurp_ordinal, edge_sites.is_cross_generated)
                        THEN excluded.is_cross_generated ELSE edge_sites.is_cross_generated END,
                    catch_filter_json = CASE
                        WHEN edge_sites.catch_filter_json IS NULL THEN excluded.catch_filter_json
                        WHEN excluded.catch_filter_json IS NULL THEN edge_sites.catch_filter_json
                        WHEN excluded.catch_filter_json COLLATE lurp_ordinal < edge_sites.catch_filter_json COLLATE lurp_ordinal
                        THEN excluded.catch_filter_json ELSE edge_sites.catch_filter_json END,
                    registration_json = lurp_merge_registration(edge_sites.registration_json, excluded.registration_json),
                    type_arguments_json = lurp_merge_type_arguments(edge_sites.type_arguments_json, excluded.type_arguments_json),
                    receiver_type_constraints_json = lurp_merge_receiver_constraints(edge_sites.receiver_type_constraints_json, excluded.receiver_type_constraints_json),
                    target_assembly_identities_json = lurp_merge_identity_set(edge_sites.target_assembly_identities_json, excluded.target_assembly_identities_json),
                    in_attribute_argument = CASE
                        WHEN excluded.in_attribute_argument = 1 THEN 1
                        ELSE edge_sites.in_attribute_argument END
                WHERE (excluded.extractor_version COLLATE lurp_ordinal, excluded.is_cross_generated)
                        < (edge_sites.extractor_version COLLATE lurp_ordinal, edge_sites.is_cross_generated)
                   OR (CASE
                        WHEN edge_sites.catch_filter_json IS NULL THEN excluded.catch_filter_json
                        WHEN excluded.catch_filter_json IS NULL THEN edge_sites.catch_filter_json
                        WHEN excluded.catch_filter_json COLLATE lurp_ordinal < edge_sites.catch_filter_json COLLATE lurp_ordinal
                        THEN excluded.catch_filter_json ELSE edge_sites.catch_filter_json END) IS NOT edge_sites.catch_filter_json
                   OR lurp_merge_registration(edge_sites.registration_json, excluded.registration_json) IS NOT edge_sites.registration_json
                   OR lurp_merge_type_arguments(edge_sites.type_arguments_json, excluded.type_arguments_json) IS NOT edge_sites.type_arguments_json
                   OR lurp_merge_receiver_constraints(edge_sites.receiver_type_constraints_json, excluded.receiver_type_constraints_json) IS NOT edge_sites.receiver_type_constraints_json
                   OR lurp_merge_identity_set(edge_sites.target_assembly_identities_json, excluded.target_assembly_identities_json) IS NOT edge_sites.target_assembly_identities_json
                   OR (excluded.in_attribute_argument = 1 AND edge_sites.in_attribute_argument IS NOT 1);
                """;
            _edgeId = _insertCmd.Parameters.Add(new SqliteParameter("@edgeId", 0L));
            _doc = _insertCmd.Parameters.Add(new SqliteParameter("@doc", null));
            _sl = _insertCmd.Parameters.Add(new SqliteParameter("@sl", 0));
            _sc = _insertCmd.Parameters.Add(new SqliteParameter("@sc", 0));
            _el = _insertCmd.Parameters.Add(new SqliteParameter("@el", 0));
            _ec = _insertCmd.Parameters.Add(new SqliteParameter("@ec", 0));
            _provenance = _insertCmd.Parameters.Add(new SqliteParameter("@provenance", null));
            _version = _insertCmd.Parameters.Add(new SqliteParameter("@version", null));
            _crossGenerated = _insertCmd.Parameters.Add(new SqliteParameter("@crossGenerated", false));
            _catchFilter = _insertCmd.Parameters.Add(new SqliteParameter("@catchFilter", null));
            _registration = _insertCmd.Parameters.Add(new SqliteParameter("@registration", null));
            _typeArguments = _insertCmd.Parameters.Add(new SqliteParameter("@typeArguments", null));
            _receiverConstraints = _insertCmd.Parameters.Add(new SqliteParameter("@receiverConstraints", null));
            _targetIdentities = _insertCmd.Parameters.Add(new SqliteParameter("@targetIdentities", null));
            _inAttributeArgument = _insertCmd.Parameters.Add(new SqliteParameter("@inAttributeArgument", null));
        }

        public void WriteSites(long edgeId, IReadOnlyList<EdgeSiteEvidence> evidence)
        {
            _edgeId.Value = edgeId;
            foreach (var row in evidence)
            {
                _doc.Value = row.Site.DocumentPath;
                _sl.Value = row.Site.StartLine;
                _sc.Value = row.Site.StartColumn;
                _el.Value = row.Site.EndLine;
                _ec.Value = row.Site.EndColumn;
                _provenance.Value = row.Provenance;
                _version.Value = row.ExtractorVersion;
                _crossGenerated.Value = row.IsCrossGenerated;
                _catchFilter.Value = (object?)row.CatchFilterJson ?? DBNull.Value;
                _registration.Value = (object?)row.RegistrationJson ?? DBNull.Value;
                _typeArguments.Value = (object?)row.TypeArgumentsJson ?? DBNull.Value;
                _receiverConstraints.Value = (object?)row.ReceiverTypeConstraintsJson ?? DBNull.Value;
                _targetIdentities.Value = (object?)row.TargetAssemblyIdentitiesJson ?? DBNull.Value;
                _inAttributeArgument.Value = row.InAttributeArgument ? 1 : DBNull.Value;
                _insertCmd.ExecuteNonQuery();
            }
        }

        public void Dispose() => _insertCmd.Dispose();
    }

    private const string EdgeRecordColumns =
        "source_symbol_id, target_symbol_id, kind, provenance, snapshot_id, extractor_version, " +
        "source_document_path, source_start_line, source_start_column, source_end_line, " +
        "source_end_column, is_cross_generated, type_arguments_json, receiver_type_constraints_json";

    public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default)
    {
        using var command = _connection.CreateCommand();
        if (symbolId != null)
        {
            command.CommandText = $"""
                SELECT {EdgeRecordColumns}
                FROM edges
                WHERE snapshot_id = @snapshotId
                  AND (source_symbol_id = @symbolId OR target_symbol_id = @symbolId)
                ORDER BY edge_id;
                """;
            command.Parameters.AddWithValue("@symbolId", symbolId);
        }
        else
        {
            command.CommandText = $"""
                SELECT {EdgeRecordColumns}
                FROM edges
                WHERE snapshot_id = @snapshotId
                ORDER BY edge_id;
                """;
        }

        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        return ReadEdgeRecords(command, cancellationToken);
    }

    /// <summary>
    ///     Returns the snapshot's edges whose source or target is in the list, in
    ///     <c>edge_id</c> order. It returns the same rows as a full <see cref="GetEdges(string)" />
    ///     filtered in memory; the <c>CROSS JOIN</c> keeps the list as the outer loop (B47).
    /// </summary>
    internal static string EdgesTouchingSymbolsSql() => $"""
        SELECT {EdgeRecordColumns}
        FROM edges
        WHERE edge_id IN (
            SELECT e.edge_id FROM json_each(@symbolIds) j CROSS JOIN edges e
            WHERE e.snapshot_id = @snapshotId AND e.source_symbol_id = j.value
            UNION
            SELECT e.edge_id FROM json_each(@symbolIds) j CROSS JOIN edges e
            WHERE e.snapshot_id = @snapshotId AND e.target_symbol_id = j.value)
        ORDER BY edge_id;
        """;

    public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
        GetEdgesTouchingSymbols(null, snapshotId, symbolIds, cancellationToken);

    internal List<EdgeRecord> GetEdgesTouchingSymbols(SqliteTransaction? transaction, string snapshotId,
        IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = EdgesTouchingSymbolsSql();
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", symbolIds);
        return ReadEdgeRecords(command, cancellationToken);
    }

    public int CountEdges(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // INDEXED BY: see DeadCandidateStore.ContainsChildrenSql.
    internal static string EdgesByKindSql => $"""
        SELECT {EdgeRecordColumns}
        FROM edges INDEXED BY idx_edges_snapshot_kind
        WHERE snapshot_id = @snapshotId AND kind = @kind
        ORDER BY edge_id;
        """;

    public List<EdgeRecord> GetEdgesByKind(string snapshotId, string kind)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = EdgesByKindSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@kind", kind);

        return ReadEdgeRecords(command);
    }

    /// <summary>
    ///     The distinct source symbol ID and document path of every incoming edge evidence of the
    ///     target IDs: the projected edge path and each site path of every grade. One query for a
    ///     whole reverse-closure wave; the caller reads the rows as a set, so the query has no order.
    ///     INDEXED BY: without planner statistics, SQLite prefers <c>ux_edges_relation
    ///     (snapshot_id=?)</c> with a bloom filter on the target list, which reads every edge of the
    ///     snapshot.
    /// </summary>
    internal static string IncomingEdgeSourcesSql => $"""
        SELECT source_symbol_id, source_document_path
        FROM edges INDEXED BY idx_edges_target_kind_source
        WHERE snapshot_id = @snapshotId
          AND {RegistrationFacts.NeighborSql()}
          AND target_symbol_id IN (SELECT value FROM json_each(@symbolIds))
        UNION
        SELECT e.source_symbol_id, es.document_path
        FROM edges e INDEXED BY idx_edges_target_kind_source
        CROSS JOIN edge_sites es
        WHERE e.snapshot_id = @snapshotId
          AND {RegistrationFacts.NeighborSql("e.")}
          AND e.target_symbol_id IN (SELECT value FROM json_each(@symbolIds))
          AND es.edge_id = e.edge_id;
        """;

    internal List<(string SourceSymbolId, string? SourceDocumentPath)> GetIncomingEdgeSources(
        string snapshotId, IReadOnlyCollection<string> targetSymbolIds)
    {
        var results = new List<(string SourceSymbolId, string? SourceDocumentPath)>();
        if (targetSymbolIds.Count == 0)
            return results;

        using var command = _connection.CreateCommand();
        command.CommandText = IncomingEdgeSourcesSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", targetSymbolIds);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            results.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return results;
    }

    internal const int EdgePageSize = 256;

    internal static string IncomingPageOwnersSql(bool filterKinds) => $"""
        SELECT {EdgeRecordColumns}
        FROM edges
        WHERE snapshot_id = @snapshotId
          AND target_symbol_id IN (SELECT value FROM json_each(@owners))
          {(filterKinds ? "AND kind IN (SELECT value FROM json_each(@kinds))" : "")}
        ORDER BY target_symbol_id, kind, source_symbol_id
        LIMIT @limit;
        """;

    internal static string IncomingPageSameKindSql(bool filterKinds) => $"""
        SELECT {EdgeRecordColumns}
        FROM edges
        WHERE snapshot_id = @snapshotId
          AND target_symbol_id = @owner
          AND kind = @kind
          AND source_symbol_id > @source
          {(filterKinds ? "AND kind IN (SELECT value FROM json_each(@kinds))" : "")}
        ORDER BY target_symbol_id, kind, source_symbol_id
        LIMIT @limit;
        """;

    internal static string IncomingPageLaterKindsSql(bool filterKinds) => $"""
        SELECT {EdgeRecordColumns}
        FROM edges
        WHERE snapshot_id = @snapshotId
          AND target_symbol_id = @owner
          {(filterKinds ? "AND kind IN (SELECT value FROM json_each(@kinds))" : "AND kind > @kind")}
        ORDER BY target_symbol_id, kind, source_symbol_id
        LIMIT @limit;
        """;

    internal static string OutgoingPageOwnersSql(bool filterKinds) => $"""
        SELECT {EdgeRecordColumns}, {RegistrationFacts.VisibilitySql("edges.")}
        FROM edges
        WHERE snapshot_id = @snapshotId
          AND source_symbol_id IN (SELECT value FROM json_each(@owners))
          {(filterKinds ? "AND kind IN (SELECT value FROM json_each(@kinds))" : "")}
        ORDER BY source_symbol_id, target_symbol_id, kind
        LIMIT @limit;
        """;

    internal static string OutgoingPageSameOwnerSql(bool filterKinds) => $"""
        SELECT {EdgeRecordColumns}, {RegistrationFacts.VisibilitySql("edges.")}
        FROM edges
        WHERE snapshot_id = @snapshotId
          AND source_symbol_id = @owner
          AND (target_symbol_id > @target OR (target_symbol_id = @target AND kind > @kind))
          {(filterKinds ? "AND kind IN (SELECT value FROM json_each(@kinds))" : "")}
        ORDER BY source_symbol_id, target_symbol_id, kind
        LIMIT @limit;
        """;

    public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, SqliteBinaryComparer.Instance).ToList();
        if (owners.Count == 0 || kinds is { Count: 0 })
            return new IncomingEdgePage([], null);

        var kindList = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, SqliteBinaryComparer.Instance).ToList();
        var filterKinds = kindList != null;
        var records = new List<EdgeRecord>();

        void RunOwners(string sql, IEnumerable<string> boundOwners, IReadOnlyCollection<string>? boundKinds)
        {
            if (records.Count >= EdgePageSize + 1)
                return;
            cancellationToken.ThrowIfCancellationRequested();
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            SqlIdList.Bind(command, "@owners", boundOwners);
            if (filterKinds)
                SqlIdList.Bind(command, "@kinds", boundKinds ?? kindList!);
            command.Parameters.AddWithValue("@limit", EdgePageSize + 1 - records.Count);
            ReadPageRows(command, records, cancellationToken);
        }

        if (after is not { } continuation)
        {
            RunOwners(IncomingPageOwnersSql(filterKinds), owners, kindList);
        }
        else
        {
            if (owners.Contains(continuation.TargetSymbolId, StringComparer.Ordinal))
            {
                RunSameKind(IncomingPageSameKindSql(filterKinds), continuation, kindList, records, snapshotId, filterKinds, cancellationToken);
                if (records.Count < EdgePageSize + 1 && kindList == null)
                    RunLaterKinds(IncomingPageLaterKindsSql(false), continuation, null, records, snapshotId, false, cancellationToken);
                else if (records.Count < EdgePageSize + 1 && kindList != null)
                {
                    var laterKinds = kindList
                        .Where(kind => SqliteBinaryComparer.Instance.Compare(kind, continuation.Kind) > 0)
                        .ToList();
                    if (laterKinds.Count > 0)
                        RunLaterKinds(IncomingPageLaterKindsSql(true), continuation, laterKinds, records, snapshotId, true, cancellationToken);
                }
            }

            var laterOwners = owners
                .Where(owner => SqliteBinaryComparer.Instance.Compare(owner, continuation.TargetSymbolId) > 0)
                .ToList();
            if (laterOwners.Count > 0)
                RunOwners(IncomingPageOwnersSql(filterKinds), laterOwners, kindList);
        }

        var next = records.Count > EdgePageSize && records[EdgePageSize - 1] is { } last
            ? new IncomingEdgeContinuation(last.TargetSymbolId, last.Kind, last.SourceSymbolId)
            : (IncomingEdgeContinuation?)null;
        if (records.Count > EdgePageSize)
            records.RemoveRange(EdgePageSize, records.Count - EdgePageSize);
        return new IncomingEdgePage(GroupRecords(records, static edge => edge.TargetSymbolId), next);
    }

    private void RunSameKind(string sql, IncomingEdgeContinuation continuation, IReadOnlyCollection<string>? kindList,
        List<EdgeRecord> records, string snapshotId, bool filterKinds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@owner", continuation.TargetSymbolId);
        command.Parameters.AddWithValue("@kind", continuation.Kind);
        command.Parameters.AddWithValue("@source", continuation.SourceSymbolId);
        if (filterKinds)
            SqlIdList.Bind(command, "@kinds", kindList!);
        command.Parameters.AddWithValue("@limit", EdgePageSize + 1 - records.Count);
        ReadPageRows(command, records, cancellationToken);
    }

    private void RunLaterKinds(string sql, IncomingEdgeContinuation continuation, IReadOnlyCollection<string>? kindList,
        List<EdgeRecord> records, string snapshotId, bool filterKinds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@owner", continuation.TargetSymbolId);
        if (filterKinds)
            SqlIdList.Bind(command, "@kinds", kindList!);
        else
            command.Parameters.AddWithValue("@kind", continuation.Kind);
        command.Parameters.AddWithValue("@limit", EdgePageSize + 1 - records.Count);
        ReadPageRows(command, records, cancellationToken);
    }

    public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, SqliteBinaryComparer.Instance).ToList();
        if (owners.Count == 0 || kinds is { Count: 0 })
            return new OutgoingEdgePage([], null);

        var kindList = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, SqliteBinaryComparer.Instance).ToList();
        var filterKinds = kindList != null;
        var records = new List<EdgeRecord>();

        void RunOwners(string sql, IEnumerable<string> boundOwners)
        {
            if (records.Count >= EdgePageSize + 1)
                return;
            cancellationToken.ThrowIfCancellationRequested();
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            SqlIdList.Bind(command, "@owners", boundOwners);
            if (filterKinds)
                SqlIdList.Bind(command, "@kinds", kindList!);
            command.Parameters.AddWithValue("@limit", EdgePageSize + 1 - records.Count);
            ReadPageRows(command, records, cancellationToken, outgoing: true);
        }

        if (after is not { } continuation)
        {
            RunOwners(OutgoingPageOwnersSql(filterKinds), owners);
        }
        else
        {
            if (owners.Contains(continuation.SourceSymbolId, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var command = _connection.CreateCommand();
                command.CommandText = OutgoingPageSameOwnerSql(filterKinds);
                command.Parameters.AddWithValue("@snapshotId", snapshotId);
                command.Parameters.AddWithValue("@owner", continuation.SourceSymbolId);
                command.Parameters.AddWithValue("@target", continuation.TargetSymbolId);
                command.Parameters.AddWithValue("@kind", continuation.Kind);
                if (filterKinds)
                    SqlIdList.Bind(command, "@kinds", kindList!);
                command.Parameters.AddWithValue("@limit", EdgePageSize + 1 - records.Count);
                ReadPageRows(command, records, cancellationToken, outgoing: true);
            }

            var laterOwners = owners
                .Where(owner => SqliteBinaryComparer.Instance.Compare(owner, continuation.SourceSymbolId) > 0)
                .ToList();
            if (laterOwners.Count > 0)
                RunOwners(OutgoingPageOwnersSql(filterKinds), laterOwners);
        }

        var next = records.Count > EdgePageSize && records[EdgePageSize - 1] is { } last
            ? new OutgoingEdgeContinuation(last.SourceSymbolId, last.TargetSymbolId, last.Kind)
            : (OutgoingEdgeContinuation?)null;
        if (records.Count > EdgePageSize)
            records.RemoveRange(EdgePageSize, records.Count - EdgePageSize);
        return new OutgoingEdgePage(GroupRecords(records, static edge => edge.SourceSymbolId), next);
    }

    internal static string CountIncomingEdgesSql(bool filterKinds) => filterKinds
        ? """
          SELECT COUNT(*)
          FROM json_each(@owners) o
          CROSS JOIN json_each(@kinds) k
          CROSS JOIN edges e INDEXED BY idx_edges_target_kind_source
            ON e.snapshot_id = @snapshotId AND e.target_symbol_id = o.value AND e.kind = k.value;
          """
        : """
          SELECT COUNT(*)
          FROM json_each(@owners) o
          CROSS JOIN edges e INDEXED BY idx_edges_target_kind_source
            ON e.snapshot_id = @snapshotId AND e.target_symbol_id = o.value;
          """;

    internal static string CountOutgoingEdgesSql(bool filterKinds) => $"""
        SELECT COUNT(*)
        FROM json_each(@owners) o
        CROSS JOIN edges e INDEXED BY ux_edges_relation
          ON e.snapshot_id = @snapshotId AND e.source_symbol_id = o.value
        {(filterKinds ? "WHERE e.kind IN (SELECT value FROM json_each(@kinds))" : "")};
        """;

    public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        CancellationToken cancellationToken = default) =>
        CountIncidentEdges(CountIncomingEdgesSql(kinds != null), snapshotId, ownerIds, kinds, cancellationToken);

    public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        CancellationToken cancellationToken = default) =>
        CountIncidentEdges(CountOutgoingEdgesSql(kinds != null), snapshotId, ownerIds, kinds, cancellationToken);

    private long CountIncidentEdges(string sql, string snapshotId, IEnumerable<string> ownerIds,
        IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken)
    {
        var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
        if (owners.Count == 0 || kinds is { Count: 0 })
            return 0;

        var kindList = kinds?.Distinct(StringComparer.Ordinal).ToList();
        long total = 0;
        for (var offset = 0; offset < owners.Count; offset += BatchChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            SqlIdList.Bind(command, "@owners", owners.Skip(offset).Take(BatchChunkSize));
            if (kindList != null)
                SqlIdList.Bind(command, "@kinds", kindList);
            total += Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        return total;
    }

    internal static string ScopedEvidenceSql => $"""
        WITH roots(scope_id) AS (
            SELECT value FROM json_each(@rootSymbolIds)
            UNION ALL
            SELECT @anchorSymbolId
        ),
        anchor_neighbors(scope_id) AS (
            SELECT source_symbol_id
            FROM edges INDEXED BY idx_edges_target_kind_source
            WHERE {RegistrationFacts.NeighborSql()} AND snapshot_id = @snapshotId AND target_symbol_id = @anchorSymbolId
            UNION
            SELECT target_symbol_id
            FROM edges INDEXED BY ux_edges_relation
            WHERE {RegistrationFacts.NeighborSql()} AND snapshot_id = @snapshotId AND source_symbol_id = @anchorSymbolId
        ),
        scope(scope_id, is_root, is_anchor_neighbor) AS (
            SELECT roots.scope_id, 1, CASE WHEN anchor_neighbors.scope_id IS NULL THEN 0 ELSE 1 END
            FROM roots
            LEFT JOIN anchor_neighbors ON anchor_neighbors.scope_id = roots.scope_id
            UNION ALL
            SELECT anchor_neighbors.scope_id, 0, 1
            FROM anchor_neighbors
            WHERE anchor_neighbors.scope_id NOT IN (SELECT scope_id FROM roots)
        ),
        markers AS MATERIALIZED (
            SELECT e.source_symbol_id, {RegistrationFacts.VisibilitySql("e.")} AS visibility
            FROM edges e INDEXED BY ux_edges_relation
            WHERE e.snapshot_id = @snapshotId AND e.source_symbol_id IN (SELECT scope_id FROM scope)
              AND NOT {RegistrationFacts.NeighborSql("e.")}
        ),
        evidence AS (
            SELECT source_symbol_id, source_symbol_id AS target_symbol_id, 'Registers' AS kind,
                   'runtime_unknown' AS provenance, NULL AS receiver_type_constraints_json,
                   2 - visibility AS is_cross_generated, 0 AS has_visible_dispatch_target
            FROM markers WHERE visibility >= 2 - @includeGenerated
            UNION ALL
            SELECT e.source_symbol_id, e.target_symbol_id, e.kind, COALESCE(e.provenance, '') AS provenance,
                   CASE WHEN e.kind = '{nameof(EdgeKind.Calls)}' THEN
                       CASE WHEN COALESCE((SELECT database_schema_version FROM snapshots WHERE snapshot_id = @snapshotId), 0) >= {SitePayloadSchemaVersion} THEN
                           lurp_finalize_receiver_constraints(
                               (SELECT lurp_collect_receiver_constraints(s.receiver_type_constraints_json)
                                FROM edge_sites s
                                WHERE s.edge_id = e.edge_id
                                  AND (@includeGenerated = 1 OR COALESCE(s.is_cross_generated, 0) = 0)))
                           ELSE e.receiver_type_constraints_json END
                   ELSE e.receiver_type_constraints_json END AS receiver_type_constraints_json,
                   e.is_cross_generated,
                   CASE WHEN e.kind = '{nameof(EdgeKind.Calls)}' THEN 1 ELSE 0 END AS has_visible_dispatch_target
            FROM edges e INDEXED BY ux_edges_relation
            WHERE e.snapshot_id = @snapshotId
              AND e.source_symbol_id IN (SELECT scope_id FROM scope)
              AND {RegistrationFacts.NeighborSql("e.")}
              AND (@includeGenerated = 1 OR e.is_cross_generated = 0)
              AND (
                  e.kind IN ('{nameof(EdgeKind.ReflectionNameCandidate)}', '{nameof(EdgeKind.ReflectionTargetUnknown)}')
                  OR (e.kind IN ('{nameof(EdgeKind.RoutesTo)}', '{nameof(EdgeKind.Handles)}', '{nameof(EdgeKind.Registers)}')
                      AND COALESCE(e.provenance, '') = '{Provenance.Convention}')
                  OR (e.kind = '{nameof(EdgeKind.Registers)}' AND COALESCE(e.provenance, '') = '{Provenance.RuntimeUnknown}')
                  OR (e.kind = '{nameof(EdgeKind.MayDispatchTo)}' AND COALESCE(e.provenance, '') <> '{Provenance.CompilerProved}')
                  OR (e.kind = '{nameof(EdgeKind.Calls)}' AND EXISTS (
                      SELECT 1 FROM edges d INDEXED BY ux_edges_relation
                      WHERE d.snapshot_id = @snapshotId
                        AND d.source_symbol_id = e.target_symbol_id
                        AND d.kind = '{nameof(EdgeKind.MayDispatchTo)}'
                        AND (@includeGenerated = 1 OR d.is_cross_generated = 0)))
              )
            UNION ALL
            SELECT e.source_symbol_id, e.target_symbol_id, e.kind, COALESCE(e.provenance, '') AS provenance,
                   e.receiver_type_constraints_json, e.is_cross_generated, 0 AS has_visible_dispatch_target
            FROM edges e INDEXED BY idx_edges_target_kind_source
            WHERE e.snapshot_id = @snapshotId
              AND e.target_symbol_id IN (SELECT scope_id FROM scope)
              AND {RegistrationFacts.NeighborSql("e.")}
              AND (@includeGenerated = 1 OR e.is_cross_generated = 0)
              AND (
                  e.kind IN ('{nameof(EdgeKind.ReflectionNameCandidate)}', '{nameof(EdgeKind.ReflectionTargetUnknown)}')
                  OR (e.kind IN ('{nameof(EdgeKind.RoutesTo)}', '{nameof(EdgeKind.Handles)}', '{nameof(EdgeKind.Registers)}')
                      AND COALESCE(e.provenance, '') = '{Provenance.Convention}')
                  OR (e.kind = '{nameof(EdgeKind.Registers)}' AND COALESCE(e.provenance, '') = '{Provenance.RuntimeUnknown}')
              )
        )
        SELECT 0 AS row_kind, scope_id, is_root, is_anchor_neighbor,
               NULL AS source_symbol_id, NULL AS target_symbol_id, NULL AS kind, NULL AS provenance,
               NULL AS receiver_type_constraints_json, 0 AS is_cross_generated, 0 AS has_visible_dispatch_target
        FROM scope
        UNION ALL
        SELECT 1 AS row_kind, NULL AS scope_id, 0 AS is_root, 0 AS is_anchor_neighbor,
               source_symbol_id, target_symbol_id, kind, provenance,
               receiver_type_constraints_json, is_cross_generated, has_visible_dispatch_target
        FROM evidence;
        """;

    public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
        bool includeGenerated, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var suppliedRoots = rootSymbolIds
            .Where(id => id != anchorSymbolId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var rootSet = new HashSet<string>(suppliedRoots, StringComparer.Ordinal) { anchorSymbolId };
        var scope = new List<ScopedEvidenceSymbol>();
        var edges = new List<ScopedEvidenceEdge>();

        using var command = _connection.CreateCommand();
        command.CommandText = ScopedEvidenceSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@anchorSymbolId", anchorSymbolId);
        SqlIdList.Bind(command, "@rootSymbolIds", suppliedRoots);
        command.Parameters.AddWithValue("@includeGenerated", includeGenerated ? 1 : 0);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.GetInt32(0) == 0)
            {
                scope.Add(new ScopedEvidenceSymbol(
                    reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3)));
                continue;
            }

            var source = reader.GetString(4);
            var target = reader.GetString(5);
            edges.Add(new ScopedEvidenceEdge(
                source,
                target,
                reader.GetString(6),
                reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetBoolean(9),
                rootSet.Contains(source),
                rootSet.Contains(target),
                reader.GetBoolean(10)));
        }
        cancellationToken.ThrowIfCancellationRequested();
        var distinctScope = scope
            .GroupBy(static entry => entry.SymbolId, StringComparer.Ordinal)
            .Select(static group => group.First())
            .OrderBy(static entry => entry.SymbolId, StringComparer.Ordinal)
            .ToList();
        var distinctEdges = edges
            .GroupBy(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))
            .Select(static group => group.First())
            .OrderBy(static edge => edge.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(static edge => edge.TargetSymbolId, StringComparer.Ordinal)
            .ThenBy(static edge => edge.Kind, StringComparer.Ordinal)
            .ToList();
        return new ScopedEvidence(distinctScope, distinctEdges);
    }

    private static List<EdgePageGroup> GroupRecords(List<EdgeRecord> records, Func<EdgeRecord, string> ownerOf)
    {
        var groups = new List<EdgePageGroup>();
        for (var index = 0; index < records.Count;)
        {
            var owner = ownerOf(records[index]);
            var start = index;
            while (index < records.Count && ownerOf(records[index]) == owner)
                index++;
            groups.Add(new EdgePageGroup(owner, records.GetRange(start, index - start)));
        }
        return groups;
    }

    private static void ReadPageRows(SqliteCommand command, List<EdgeRecord> records, CancellationToken cancellationToken, bool outgoing = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            records.Add(EdgeRecordReader.Read(reader, 0, outgoing));
        }
    }

    internal static string CarriedEdgeCandidatesSql => """
        SELECT e.edge_id, e.source_symbol_id, e.target_symbol_id, e.kind, e.source_document_path,
               COUNT(es.edge_id) AS total_sites,
               COALESCE(SUM(CASE WHEN es.edge_id IS NOT NULL
                                  AND es.document_path NOT IN (SELECT value FROM json_each(@scopeDocumentPaths))
                                 THEN 1 ELSE 0 END), 0) AS retained_sites
        FROM edges e
        LEFT JOIN edge_sites es ON es.edge_id = e.edge_id
        WHERE e.snapshot_id = @fromSnapshotId
        GROUP BY e.edge_id
        ORDER BY e.edge_id;
        """;

    internal static string ReadGraphNodeIdsSql => """
        SELECT node_id
        FROM snapshot_graph_nodes
        WHERE snapshot_id = @snapshotId
        ORDER BY rowid;
        """;

    internal const string CopyCarriedEdgesSql = """
        INSERT INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version,
                           source_document_path, source_start_line, source_start_column, source_end_line,
                           source_end_column, is_cross_generated, type_arguments_json, receiver_type_constraints_json)
        SELECT @toSnapshotId, e.source_symbol_id, e.target_symbol_id, e.kind, e.provenance, e.extractor_version,
               e.source_document_path, e.source_start_line, e.source_start_column, e.source_end_line,
               e.source_end_column, e.is_cross_generated, e.type_arguments_json, e.receiver_type_constraints_json
        FROM json_each(@oldEdgeIds) j
        CROSS JOIN edges e ON e.edge_id = j.value
        WHERE e.snapshot_id = @fromSnapshotId
        ORDER BY e.edge_id;
        """;

    internal const string CopyCarriedEdgeSitesSql = """
        INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column,
                                          end_line, end_column, extractor_version, is_cross_generated,
                                          catch_filter_json, registration_json, type_arguments_json, receiver_type_constraints_json,
                                          target_assembly_identities_json, in_attribute_argument)
        SELECT new_e.edge_id, es.provenance, es.document_path, es.start_line, es.start_column,
               es.end_line, es.end_column, es.extractor_version, es.is_cross_generated,
               es.catch_filter_json, es.registration_json, es.type_arguments_json, es.receiver_type_constraints_json,
               es.target_assembly_identities_json, es.in_attribute_argument
        FROM edges old_e
        JOIN edge_sites es ON es.edge_id = old_e.edge_id
        JOIN edges new_e ON new_e.snapshot_id = @toSnapshotId
            AND new_e.source_symbol_id = old_e.source_symbol_id
            AND new_e.target_symbol_id = old_e.target_symbol_id
            AND new_e.kind = old_e.kind
        WHERE old_e.snapshot_id = @fromSnapshotId
          AND old_e.edge_id IN (SELECT value FROM json_each(@oldEdgeIds))
          AND es.document_path NOT IN (SELECT value FROM json_each(@scopeDocumentPaths));
        """;

    internal static string CarriedEdgeIdMapSql => """
        SELECT old_e.edge_id, new_e.edge_id
        FROM json_each(@oldEdgeIds) j
        CROSS JOIN edges old_e ON old_e.edge_id = j.value
        JOIN edges new_e ON new_e.snapshot_id = @toSnapshotId
            AND new_e.source_symbol_id = old_e.source_symbol_id
            AND new_e.target_symbol_id = old_e.target_symbol_id
            AND new_e.kind = old_e.kind
        WHERE old_e.snapshot_id = @fromSnapshotId;
        """;

    internal const string CopyCarriedGraphNodesSql = """
        INSERT OR IGNORE INTO snapshot_graph_nodes (snapshot_id, node_id)
        SELECT @toSnapshotId, value
        FROM json_each(@nodeIds);
        """;

    internal CarriedEdgeSelection ReadEligibleCarriedEdges(SqliteTransaction transaction, string fromSnapshotId,
        IReadOnlyCollection<string> scopeDocumentPaths, IReadOnlySet<string> changedOldSymbolIds,
        CancellationToken cancellationToken)
    {
        var selection = new CarriedEdgeSelection();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CarriedEdgeCandidatesSql;
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        SqlIdList.Bind(command, "@scopeDocumentPaths", scopeDocumentPaths);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new CarriedEdgeRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                Convert.ToInt32(reader.GetInt64(5), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetInt64(6), CultureInfo.InvariantCulture));
            if (row.TotalSites > row.RetainedSites)
                selection.AffectedSources.Add(row.SourceSymbolId);
            var unlocated = row.SourceDocumentPath == null;
            var hasRetained = row.RetainedSites > 0;
            var changedSource = changedOldSymbolIds.Contains(row.SourceSymbolId);
            if (unlocated)
            {
                if (!hasRetained && changedSource)
                    continue;
            }
            else if (!hasRetained)
            {
                continue;
            }

            selection.Eligible.Add(row);
            selection.ByKey[(row.SourceSymbolId, row.TargetSymbolId, row.Kind)] = row;
            if (!unlocated && row.TotalSites > row.RetainedSites)
                selection.ProjectLocatedEdgeIds.Add(row.EdgeId);
            else if (unlocated && hasRetained && changedSource)
                selection.ProjectUnlocatedEdgeIds.Add(row.EdgeId);
            else if (unlocated && hasRetained && row.TotalSites > row.RetainedSites)
                selection.ProjectUnlocatedShrinkEdgeIds.Add(row.EdgeId);
            else if (unlocated && !hasRetained && row.TotalSites > row.RetainedSites)
                selection.ProjectRetiredZeroEdgeIds.Add(row.EdgeId);
        }

        return selection;
    }

    internal List<string> ReadGraphNodeIds(SqliteTransaction transaction, string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ReadGraphNodeIdsSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var nodes = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            nodes.Add(reader.GetString(0));
        return nodes;
    }

    internal List<CarriedEdgeKey> ReadAtRiskCarriedEdges(SqliteTransaction transaction, string fromSnapshotId,
        CarriedEdgeSelection selection, IReadOnlyCollection<string> prunedSymbolIds, CancellationToken cancellationToken)
    {
        if (prunedSymbolIds.Count == 0)
            return [];

        var touching = GetEdgesTouchingSymbols(transaction, fromSnapshotId, prunedSymbolIds, cancellationToken);
        var seen = new HashSet<(string SourceSymbolId, string TargetSymbolId, string Kind)>();
        var result = new List<CarriedEdgeKey>();
        foreach (var edge in touching)
        {
            var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
            if (selection.ByKey.TryGetValue(key, out var row) && seen.Add(key))
                result.Add(new CarriedEdgeKey(row.EdgeId, row.SourceSymbolId, row.TargetSymbolId, row.Kind));
        }

        return result;
    }

    internal void CopyCarriedEdges(SqliteTransaction transaction, string fromSnapshotId, string toSnapshotId,
        IReadOnlyCollection<string> scopeDocumentPaths, CarriedEdgeSelection selection,
        IReadOnlySet<long> survivedOldEdgeIds, IReadOnlyCollection<string> oldGraphNodeIds,
        IReadOnlySet<string> declaredSymbolIds, CancellationToken cancellationToken)
    {
        if (survivedOldEdgeIds.Count == 0)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        var survivedSorted = selection.Eligible
            .Where(row => survivedOldEdgeIds.Contains(row.EdgeId))
            .Select(row => row.EdgeId)
            .ToList();

        using (var copy = _connection.CreateCommand())
        {
            copy.Transaction = transaction;
            copy.CommandText = CopyCarriedEdgesSql;
            copy.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
            copy.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
            copy.Parameters.AddWithValue("@oldEdgeIds", JsonSerializer.Serialize(survivedSorted));
            copy.ExecuteNonQuery();
        }

        using (var sites = _connection.CreateCommand())
        {
            sites.Transaction = transaction;
            sites.CommandText = CopyCarriedEdgeSitesSql;
            sites.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
            sites.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
            sites.Parameters.AddWithValue("@oldEdgeIds", JsonSerializer.Serialize(survivedSorted));
            SqlIdList.Bind(sites, "@scopeDocumentPaths", scopeDocumentPaths);
            sites.ExecuteNonQuery();
        }

        var projectLocated = selection.ProjectLocatedEdgeIds.Where(survivedOldEdgeIds.Contains).ToList();
        var projectUnlocated = selection.ProjectUnlocatedEdgeIds.Where(survivedOldEdgeIds.Contains).ToList();
        var projectShrink = selection.ProjectUnlocatedShrinkEdgeIds.Where(survivedOldEdgeIds.Contains).ToList();
        var projectRetired = selection.ProjectRetiredZeroEdgeIds.Where(survivedOldEdgeIds.Contains).ToList();
        if (projectLocated.Count > 0 || projectUnlocated.Count > 0 || projectShrink.Count > 0 || projectRetired.Count > 0)
        {
            var mapping = ReadNewEdgeIdMap(transaction, fromSnapshotId, toSnapshotId,
                projectLocated.Concat(projectUnlocated).Concat(projectShrink).Concat(projectRetired).Distinct().ToList(), cancellationToken);
            var locatedNewIds = projectLocated.Where(mapping.ContainsKey).Select(id => mapping[id]).ToList();
            var unlocatedNewIds = projectUnlocated.Where(mapping.ContainsKey).Select(id => mapping[id]).ToList();
            var shrinkNewIds = projectShrink.Concat(projectRetired).Where(mapping.ContainsKey).Select(id => mapping[id]).ToList();
            ProjectEvidence(transaction, locatedNewIds, keepUnlocated: false, locatedOnly: true);
            ProjectEvidence(transaction, unlocatedNewIds, keepUnlocated: false, locatedOnly: false);
            ProjectEvidence(transaction, shrinkNewIds, keepUnlocated: true, locatedOnly: false, clearZeroSurvivor: true);
        }

        var endpoints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in selection.Eligible)
        {
            if (!survivedOldEdgeIds.Contains(row.EdgeId))
                continue;
            endpoints.Add(row.SourceSymbolId);
            endpoints.Add(row.TargetSymbolId);
        }

        var nodeIds = oldGraphNodeIds
            .Where(node => endpoints.Contains(node) && !declaredSymbolIds.Contains(node))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (nodeIds.Count > 0)
        {
            using var nodes = _connection.CreateCommand();
            nodes.Transaction = transaction;
            nodes.CommandText = CopyCarriedGraphNodesSql;
            nodes.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
            SqlIdList.Bind(nodes, "@nodeIds", nodeIds);
            nodes.ExecuteNonQuery();
        }
    }

    private Dictionary<long, long> ReadNewEdgeIdMap(SqliteTransaction transaction, string fromSnapshotId,
        string toSnapshotId, List<long> oldEdgeIds, CancellationToken cancellationToken)
    {
        var map = new Dictionary<long, long>();
        if (oldEdgeIds.Count == 0)
            return map;

        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CarriedEdgeIdMapSql;
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        command.Parameters.AddWithValue("@oldEdgeIds", JsonSerializer.Serialize(oldEdgeIds));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            map[reader.GetInt64(0)] = reader.GetInt64(1);
        }
        return map;
    }

    public void PruneSnapshotGraphNodes(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            DELETE FROM snapshot_graph_nodes
            WHERE snapshot_id = @snapshotId
              AND (
                  node_id NOT IN (
                      SELECT source_symbol_id FROM edges WHERE snapshot_id = @snapshotId
                      UNION
                      SELECT target_symbol_id FROM edges WHERE snapshot_id = @snapshotId
                  )
                  OR node_id IN (
                      SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @snapshotId
                  )
              );
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.ExecuteNonQuery();
    }

    private static List<EdgeRecord> ReadEdgeRecords(SqliteCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<EdgeRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(EdgeRecordReader.Read(reader, 0));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
        string snapshotId,
        IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges)
    {
        var result = new Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>>();
        var distinctTriples = SortedDistinctTriples(edges);
        if (distinctTriples.Count == 0)
            return result;

        ForEachSiteRow(snapshotId, distinctTriples, $"""
            SELECT e.source_symbol_id, e.target_symbol_id, e.kind,
                   es.document_path, es.start_line, es.start_column, es.end_line, es.end_column
            FROM json_each(@triples) j
            CROSS JOIN edges e
              ON e.snapshot_id = @snapshotId
             AND e.source_symbol_id = json_extract(j.value, '$[0]')
             AND e.target_symbol_id = json_extract(j.value, '$[1]')
             AND e.kind = json_extract(j.value, '$[2]')
            JOIN edge_sites es ON es.edge_id = e.edge_id AND es.provenance = COALESCE(e.provenance, '')
            WHERE e.source_document_path IS NOT NULL
            ORDER BY e.source_symbol_id, e.target_symbol_id, e.kind, {SiteOrderSql};
            """, reader =>
        {
            var key = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
            if (!result.TryGetValue(key, out var list))
            {
                list = [];
                result[key] = list;
            }

            list.Add(new EdgeSite(
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7)));
        });

        return result;
    }

    public bool IsGraphNodeEdgeTarget(string snapshotId, string nodeId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM snapshot_graph_nodes n
                JOIN edges e ON e.snapshot_id = n.snapshot_id AND e.target_symbol_id = n.node_id
                WHERE n.snapshot_id = @snapshotId AND n.node_id = @nodeId);
            """;
        command.Parameters.Add(new SqliteParameter("@snapshotId", snapshotId));
        command.Parameters.Add(new SqliteParameter("@nodeId", nodeId));
        return command.ExecuteScalar() is 1L;
    }

    public IReadOnlyList<string> ReadBoundaryIdentities(string snapshotId, string nodeId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT identity.value
            FROM edges e
            JOIN edge_sites es ON es.edge_id = e.edge_id
            CROSS JOIN json_each(es.target_assembly_identities_json) identity
            WHERE e.snapshot_id = @snapshotId
              AND e.target_symbol_id = @nodeId
              AND es.target_assembly_identities_json IS NOT NULL;
            """;
        command.Parameters.Add(new SqliteParameter("@snapshotId", snapshotId));
        command.Parameters.Add(new SqliteParameter("@nodeId", nodeId));
        var identities = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            identities.Add(reader.GetString(0));
        identities.Sort(StringComparer.Ordinal);
        return identities;
    }

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
        string snapshotId,
        IEnumerable<EdgeRecord> edges,
        bool includeGenerated)
    {
        var result = new Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>>();
        var distinctTriples = SortedDistinctTriples(
            edges.Select(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)));
        if (distinctTriples.Count == 0)
            return result;

        ForEachSiteRow(snapshotId, distinctTriples, $"""
            SELECT e.source_symbol_id, e.target_symbol_id, e.kind, e.provenance, e.snapshot_id, e.extractor_version,
                   e.source_document_path, e.source_start_line, e.source_start_column, e.source_end_line, e.source_end_column,
                   e.is_cross_generated, e.type_arguments_json, e.receiver_type_constraints_json,
                   es.document_path, es.start_line, es.start_column, es.end_line, es.end_column,
                   es.provenance, es.extractor_version, es.is_cross_generated,
                   es.type_arguments_json, es.receiver_type_constraints_json,
                   es.registration_json,
                   (SELECT database_schema_version FROM snapshots WHERE snapshot_id = @snapshotId) AS snapshot_generation
            FROM json_each(@triples) j
            CROSS JOIN edges e
              ON e.snapshot_id = @snapshotId
             AND e.source_symbol_id = json_extract(j.value, '$[0]')
             AND e.target_symbol_id = json_extract(j.value, '$[1]')
             AND e.kind = json_extract(j.value, '$[2]')
            JOIN edge_sites es ON es.edge_id = e.edge_id
             AND (@includeGenerated = 1 OR COALESCE(es.is_cross_generated, 0) = 0)
            ORDER BY e.source_symbol_id, e.target_symbol_id, e.kind, {SiteOrderSql}, es.provenance COLLATE lurp_ordinal;
            """, reader =>
        {
            var relation = EdgeRecordReader.Read(reader, 0);
            var site = new EdgeSite(
                reader.GetString(14),
                reader.GetInt32(15),
                reader.GetInt32(16),
                reader.GetInt32(17),
                reader.GetInt32(18));
            var siteRegistration = reader.IsDBNull(24) ? null : reader.GetString(24);
            var generation = reader.IsDBNull(25) ? 0 : reader.GetInt32(25);
            var siteTypeArguments = reader.IsDBNull(22) ? null : reader.GetString(22);
            var siteConstraints = reader.IsDBNull(23) ? null : reader.GetString(23);
            var typeArguments = generation < SitePayloadSchemaVersion ? relation.TypeArgumentsJson : siteTypeArguments;
            var constraints = generation < SitePayloadSchemaVersion ? relation.ReceiverTypeConstraintsJson : siteConstraints;
            var evidence = new EdgeSiteEvidence(
                site,
                reader.IsDBNull(19) ? string.Empty : reader.GetString(19),
                reader.IsDBNull(20) ? string.Empty : reader.GetString(20),
                reader.GetBoolean(21),
                null,
                siteRegistration,
                typeArguments,
                constraints);
            var record = relation.WithSites([site], typeArguments,
                constraints, [evidence], evidence, null);
            var key = (record.SourceSymbolId, record.TargetSymbolId, record.Kind);
            if (!result.TryGetValue(key, out var list))
            {
                list = [];
                result[key] = list;
            }

            list.Add(record);
        }, includeGenerated);

        return result;
    }

    private static List<(string SourceSymbolId, string TargetSymbolId, string Kind)> SortedDistinctTriples(
        IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges)
    {
        var distinctTriples = edges.Distinct().ToList();
        distinctTriples.Sort(CompareTriplesSqliteBinary);
        return distinctTriples;
    }

    private void ForEachSiteRow(
        string snapshotId,
        List<(string SourceSymbolId, string TargetSymbolId, string Kind)> distinctTriples,
        string sql,
        Action<SqliteDataReader> onRow,
        bool includeGenerated = true)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add("@snapshotId", SqliteType.Text).Value = snapshotId;
        if (sql.Contains("@includeGenerated", StringComparison.Ordinal))
            command.Parameters.Add("@includeGenerated", SqliteType.Integer).Value = includeGenerated ? 1 : 0;
        var triplesParam = command.Parameters.Add("@triples", SqliteType.Text);
        command.Prepare();

        for (var offset = 0; offset < distinctTriples.Count; offset += BatchChunkSize)
        {
            triplesParam.Value = JsonSerializer.Serialize(
                distinctTriples.Skip(offset).Take(BatchChunkSize)
                    .Select(static t => new[] { t.SourceSymbolId, t.TargetSymbolId, t.Kind }));

            using var reader = command.ExecuteReader();
            while (reader.Read())
                onRow(reader);
        }
    }

    private static int CompareTriplesSqliteBinary(
        (string SourceSymbolId, string TargetSymbolId, string Kind) left,
        (string SourceSymbolId, string TargetSymbolId, string Kind) right)
    {
        var cmp = CompareSqliteBinary(left.SourceSymbolId, right.SourceSymbolId);
        if (cmp != 0)
            return cmp;
        cmp = CompareSqliteBinary(left.TargetSymbolId, right.TargetSymbolId);
        return cmp != 0 ? cmp : CompareSqliteBinary(left.Kind, right.Kind);
    }

    private static int CompareSqliteBinary(string left, string right)
    {
        var leftRunes = left.EnumerateRunes();
        var rightRunes = right.EnumerateRunes();
        while (true)
        {
            var hasLeft = leftRunes.MoveNext();
            var hasRight = rightRunes.MoveNext();
            if (!hasLeft && !hasRight)
                return 0;
            if (!hasLeft)
                return -1;
            if (!hasRight)
                return 1;
            var cmp = leftRunes.Current.Value.CompareTo(rightRunes.Current.Value);
            if (cmp != 0)
                return cmp;
        }
    }
}
