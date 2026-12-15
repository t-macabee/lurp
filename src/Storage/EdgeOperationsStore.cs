using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace Lurp.Storage;

internal sealed class EdgeOperationsStore
{
    private const string SiteOrderSql =
        "document_path COLLATE lurp_ordinal, start_line, start_column, end_line, end_column";

    private const int BatchChunkSize = 2000;

    internal const string ProjectEvidenceSql = $"""
        UPDATE edges
        SET provenance = winner.provenance,
            extractor_version = winner.extractor_version,
            is_cross_generated = winner.is_cross_generated,
            source_document_path = winner.document_path,
            source_start_line = winner.start_line,
            source_start_column = winner.start_column,
            source_end_line = winner.end_line,
            source_end_column = winner.end_column
        FROM edge_sites AS winner
        WHERE edges.edge_id IN (SELECT value FROM json_each(@edgeIds))
          AND (@locatedOnly = 0 OR edges.source_document_path IS NOT NULL)
          AND winner.rowid = (
              SELECT rowid
              FROM edge_sites
              WHERE edge_id = edges.edge_id
              ORDER BY lurp_provenance_rank(provenance) DESC, {SiteOrderSql}, provenance COLLATE lurp_ordinal
              LIMIT 1
          )
          AND (@keepUnlocated = 0 OR edges.source_document_path IS NOT NULL
               OR lurp_provenance_rank(winner.provenance) >= lurp_provenance_rank(edges.provenance));
        """;

    private readonly SqliteConnection _connection;

    public EdgeOperationsStore(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        // Use the same UTF-16 path order as EdgeMerge.CompareSites.
        _connection.CreateCollation("lurp_ordinal", string.CompareOrdinal);
        _connection.CreateFunction<string?, int>("lurp_provenance_rank", EdgeMerge.ProvenanceRank, isDeterministic: true);
    }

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

    /// <summary>
    ///     Collapses a full-index batch (D6) and drops its orphan relations before any row is
    ///     written. The declared symbols are read from the snapshot, so call this after every
    ///     declaration of the run is saved.
    /// </summary>
    public FilteredEdgeBatch FilterFullIndexEdges(
        string snapshotId, IEnumerable<EdgeRecord> edges, IReadOnlySet<string> excludedSymbolIds)
    {
        ArgumentNullException.ThrowIfNull(excludedSymbolIds);
        var collapsed = EdgeMerge.CollapseBatch(edges);
        return OrphanEdgeClassifier.Filter(collapsed, ReadDeclaredSymbolIds(snapshotId), excludedSymbolIds);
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

    private HashSet<string> ReadDeclaredSymbolIds(string snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private void WriteCollapsed(string snapshotId, IReadOnlyList<EdgeRecord> collapsed, IEnumerable<string> graphNodeIds)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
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
                if (existing.TryGetValue(key, out var edgeId))
                {
                    if (edge.TypeArgumentsJson != null || edge.ReceiverTypeConstraintsJson != null)
                        mergeSession.MergePayloads(edgeId, edge);
                    if (edge.SourceDocumentPath == null)
                        mergeSession.PromoteUnlocatedWinner(edgeId, edge);
                    mergedEdges.Add(edgeId);
                }
                else
                {
                    edgeId = insertSession.Insert(edge);
                }

                siteSession.WriteSites(edgeId, edge.Evidence);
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

    private Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), long>
        FetchExistingEdges(string snapshotId, IReadOnlyList<EdgeRecord> edges, SqliteTransaction transaction)
    {
        var existing = new Dictionary<(string, string, string), long>();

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
            SELECT e.source_symbol_id, e.target_symbol_id, e.kind, e.edge_id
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
                existing[key] = reader.GetInt64(3);
            }
        }

        return existing;
    }

    private void ProjectEvidence(SqliteTransaction transaction, IReadOnlyCollection<long> edgeIds,
        bool keepUnlocated, bool locatedOnly = false)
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
        private readonly SqliteCommand _readCmd;
        private readonly SqliteCommand _updateCmd;
        private readonly SqliteCommand _promoteCmd;
        private readonly SqliteParameter _readEdgeId;
        private readonly SqliteParameter _updateEdgeId;
        private readonly SqliteParameter _updateTypeArguments;
        private readonly SqliteParameter _updateConstraints;
        private readonly SqliteParameter _promoteEdgeId;
        private readonly SqliteParameter _promoteProvenance;
        private readonly SqliteParameter _promoteVersion;
        private readonly SqliteParameter _promoteCrossGenerated;
        private readonly SqliteParameter _promoteRank;
        private bool _readPrepared;
        private bool _updatePrepared;
        private bool _promotePrepared;

        public ExistingEdgeMergeSession(SqliteConnection connection, SqliteTransaction transaction)
        {
            _readCmd = connection.CreateCommand();
            _readCmd.Transaction = transaction;
            _readCmd.CommandText = """
                SELECT type_arguments_json, receiver_type_constraints_json FROM edges WHERE edge_id = @edgeId;
                """;
            _readEdgeId = _readCmd.Parameters.Add("@edgeId", SqliteType.Integer);

            _updateCmd = connection.CreateCommand();
            _updateCmd.Transaction = transaction;
            _updateCmd.CommandText = """
                UPDATE edges
                SET type_arguments_json = @typeArguments, receiver_type_constraints_json = @constraints
                WHERE edge_id = @edgeId;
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

        public void MergePayloads(long edgeId, EdgeRecord edge)
        {
            if (!_readPrepared)
            {
                _readCmd.Prepare();
                _readPrepared = true;
            }

            _readEdgeId.Value = edgeId;
            string? typeArguments;
            string? constraints;
            using (var reader = _readCmd.ExecuteReader())
            {
                reader.Read();
                typeArguments = reader.IsDBNull(0) ? null : reader.GetString(0);
                constraints = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            var mergedTypeArguments = EdgeMerge.MergeTypeArguments(typeArguments, edge.TypeArgumentsJson);
            var mergedConstraints = EdgeMerge.MergeReceiverTypeConstraints(constraints, edge.ReceiverTypeConstraintsJson);
            if (mergedTypeArguments == typeArguments && mergedConstraints == constraints)
                return;

            if (!_updatePrepared)
            {
                _updateCmd.Prepare();
                _updatePrepared = true;
            }

            _updateEdgeId.Value = edgeId;
            _updateTypeArguments.Value = (object?)mergedTypeArguments ?? DBNull.Value;
            _updateConstraints.Value = (object?)mergedConstraints ?? DBNull.Value;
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
            _readCmd.Dispose();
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

        public SiteWriteSession(SqliteConnection connection, SqliteTransaction transaction)
        {
            _insertCmd = connection.CreateCommand();
            _insertCmd.Transaction = transaction;
            _insertCmd.CommandText = """
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column,
                                        extractor_version, is_cross_generated)
                VALUES (@edgeId, @provenance, @doc, @sl, @sc, @el, @ec, @version, @crossGenerated)
                ON CONFLICT (edge_id, provenance, document_path, start_line, start_column, end_line, end_column)
                DO UPDATE SET extractor_version = excluded.extractor_version, is_cross_generated = excluded.is_cross_generated
                WHERE (excluded.extractor_version COLLATE lurp_ordinal, excluded.is_cross_generated)
                    < (edge_sites.extractor_version COLLATE lurp_ordinal, edge_sites.is_cross_generated);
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

    public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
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
    internal const string IncomingEdgeSourcesSql = """
        SELECT source_symbol_id, source_document_path
        FROM edges INDEXED BY idx_edges_snapshot_target
        WHERE snapshot_id = @snapshotId
          AND target_symbol_id IN (SELECT value FROM json_each(@symbolIds))
        UNION
        SELECT e.source_symbol_id, es.document_path
        FROM edges e INDEXED BY idx_edges_snapshot_target
        CROSS JOIN edge_sites es
        WHERE e.snapshot_id = @snapshotId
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

    public List<EdgeRecord> GetIncomingEdges(string snapshotId, string symbolId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EdgeRecordColumns}
            FROM edges
            WHERE snapshot_id = @snapshotId AND target_symbol_id = @symbolId
            ORDER BY edge_id;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@symbolId", symbolId);

        return ReadEdgeRecords(command);
    }

    public List<EdgeRecord> GetOutgoingEdges(string snapshotId, string symbolId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EdgeRecordColumns}
            FROM edges
            WHERE snapshot_id = @snapshotId AND source_symbol_id = @symbolId
            ORDER BY edge_id;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@symbolId", symbolId);

        return ReadEdgeRecords(command);
    }

    // Read the path list first so SQLite seeks by document even on a small database.
    internal const string DeleteSitesByDocumentPathsSql = """
        DELETE FROM edge_sites
        WHERE rowid IN (
            SELECT edge_sites.rowid
            FROM json_each(@documentPaths) AS paths
            CROSS JOIN edge_sites INDEXED BY idx_edge_sites_document
            WHERE edge_sites.document_path = paths.value
              AND EXISTS (
                  SELECT 1 FROM edges
                  WHERE edge_id = edge_sites.edge_id AND snapshot_id = @snapshotId
              )
        )
        RETURNING edge_id;
        """;

    internal const string DeleteAffectedEdgesWithoutSitesSql = """
        DELETE FROM edges
        WHERE edge_id IN (SELECT value FROM json_each(@edgeIds))
          AND source_document_path IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM edge_sites WHERE edge_id = edges.edge_id);
        """;

    internal void RetireSitesByDocumentPaths(
        SqliteTransaction transaction, string snapshotId, IReadOnlyCollection<string> documentPaths)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = DeleteSitesByDocumentPathsSql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@documentPaths", documentPaths);

        var affectedEdges = new HashSet<long>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                affectedEdges.Add(reader.GetInt64(0));
        }

        if (affectedEdges.Count == 0)
            return;

        command.Parameters.Clear();
        command.Parameters.AddWithValue("@edgeIds", JsonSerializer.Serialize(affectedEdges));
        command.CommandText = DeleteAffectedEdgesWithoutSitesSql;
        command.ExecuteNonQuery();

        ProjectEvidence(transaction, affectedEdges, keepUnlocated: false, locatedOnly: true);
    }

    public void DeleteEdgesWithNullDocumentPathForSymbols(string snapshotId, IEnumerable<string> symbolIds)
    {
        var idList = symbolIds as IReadOnlyCollection<string> ?? [.. symbolIds];
        if (idList.Count == 0)
            return;

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT edge_id FROM edges
            WHERE snapshot_id = @snapshotId
              AND source_document_path IS NULL
              AND source_symbol_id IN (SELECT value FROM json_each(@symbolIds));
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        SqlIdList.Bind(command, "@symbolIds", idList);

        var affectedEdges = new List<long>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                affectedEdges.Add(reader.GetInt64(0));
        }

        ProjectEvidence(transaction, affectedEdges, keepUnlocated: false);

        command.CommandText = """
            DELETE FROM edges
            WHERE edge_id IN (SELECT value FROM json_each(@edgeIds))
              AND source_document_path IS NULL;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("@edgeIds", JsonSerializer.Serialize(affectedEdges));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void CopyEdgesToSnapshot(string fromSnapshotId, string toSnapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance,extractor_version, source_document_path,source_start_line, source_start_column,source_end_line, source_end_column, is_cross_generated, type_arguments_json, receiver_type_constraints_json)
            SELECT @toSnapshotId, source_symbol_id, target_symbol_id, kind, provenance,
                   extractor_version, source_document_path,
                   source_start_line, source_start_column,
                   source_end_line, source_end_column,
                   is_cross_generated, type_arguments_json, receiver_type_constraints_json
            FROM edges
            WHERE snapshot_id = @fromSnapshotId;
            """;
        command.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        command.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        command.ExecuteNonQuery();

        using var siteCmd = _connection.CreateCommand();
        siteCmd.CommandText = """
            INSERT OR IGNORE INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column,
                                             extractor_version, is_cross_generated)
            SELECT new_e.edge_id, es.provenance, es.document_path, es.start_line, es.start_column, es.end_line, es.end_column,
                   es.extractor_version, es.is_cross_generated
            FROM edge_sites es
            JOIN edges old_e ON old_e.edge_id = es.edge_id
            JOIN edges new_e ON new_e.snapshot_id = @toSnapshotId
                AND new_e.source_symbol_id = old_e.source_symbol_id
                AND new_e.target_symbol_id = old_e.target_symbol_id
                AND new_e.kind = old_e.kind
            WHERE old_e.snapshot_id = @fromSnapshotId;
            """;
        siteCmd.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        siteCmd.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        siteCmd.ExecuteNonQuery();

        using var memberCmd = _connection.CreateCommand();
        memberCmd.CommandText = """
            INSERT OR IGNORE INTO snapshot_graph_nodes (snapshot_id, node_id)
            SELECT @toSnapshotId, node_id
            FROM snapshot_graph_nodes
            WHERE snapshot_id = @fromSnapshotId;
            """;
        memberCmd.Parameters.AddWithValue("@fromSnapshotId", fromSnapshotId);
        memberCmd.Parameters.AddWithValue("@toSnapshotId", toSnapshotId);
        memberCmd.ExecuteNonQuery();
    }

    /// <summary>
    ///     Deletes the relations of the snapshot with an endpoint that is neither a declared
    ///     symbol nor a graph node, and sorts them with <see cref="OrphanEdgeClassifier" />.
    ///     The incremental index needs this net for copied-forward relations; a full index
    ///     filters its batch before it writes (<see cref="FilterFullIndexEdges" />).
    /// </summary>
    public OrphanEdgeDropSummary DeleteOrphanEdges(string snapshotId, IEnumerable<string> excludedSymbolIds)
    {
        ArgumentNullException.ThrowIfNull(excludedSymbolIds);
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH valid_ids(id) AS (
                SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @snapshotId
                UNION
                SELECT node_id FROM snapshot_graph_nodes WHERE snapshot_id = @snapshotId
            )
            DELETE FROM edges
            WHERE snapshot_id = @snapshotId
              AND (
                  source_symbol_id NOT IN (SELECT id FROM valid_ids)
                  OR target_symbol_id NOT IN (SELECT id FROM valid_ids)
              )
            RETURNING
                source_symbol_id,
                target_symbol_id,
                source_symbol_id NOT IN (SELECT id FROM valid_ids),
                target_symbol_id NOT IN (SELECT id FROM valid_ids);
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        var deleted = new List<(string Source, bool SourceInvalid, string Target, bool TargetInvalid)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                deleted.Add((reader.GetString(0), reader.GetBoolean(2), reader.GetString(1), reader.GetBoolean(3)));
        }

        if (deleted.Count == 0)
            return OrphanEdgeDropSummary.Empty;

        var inScopeAssemblies = OrphanEdgeClassifier.InScopeAssemblies(ReadDeclaredSymbolIds(snapshotId));
        var excluded = excludedSymbolIds.ToHashSet(StringComparer.Ordinal);
        return OrphanEdgeClassifier.Summarize(deleted.Select(row => OrphanEdgeClassifier.Classify(
            row.Source, row.SourceInvalid, row.Target, row.TargetInvalid, inScopeAssemblies, excluded)));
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

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetNonGeneratedEdgesAtSites(
        string snapshotId,
        IEnumerable<EdgeRecord> edges)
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
                   es.provenance, es.extractor_version, es.is_cross_generated
            FROM json_each(@triples) j
            CROSS JOIN edges e
              ON e.snapshot_id = @snapshotId
             AND e.source_symbol_id = json_extract(j.value, '$[0]')
             AND e.target_symbol_id = json_extract(j.value, '$[1]')
             AND e.kind = json_extract(j.value, '$[2]')
            JOIN edge_sites es ON es.edge_id = e.edge_id AND COALESCE(es.is_cross_generated, 0) = 0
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
            var evidence = new EdgeSiteEvidence(
                site,
                reader.IsDBNull(19) ? string.Empty : reader.GetString(19),
                reader.IsDBNull(20) ? string.Empty : reader.GetString(20),
                false);
            var record = relation.WithSites([site], relation.TypeArgumentsJson,
                relation.ReceiverTypeConstraintsJson, [evidence], evidence);
            var key = (record.SourceSymbolId, record.TargetSymbolId, record.Kind);
            if (!result.TryGetValue(key, out var list))
            {
                list = [];
                result[key] = list;
            }

            list.Add(record);
        });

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
        Action<SqliteDataReader> onRow)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add("@snapshotId", SqliteType.Text).Value = snapshotId;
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
