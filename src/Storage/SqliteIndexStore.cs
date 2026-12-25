using Lurp.Shared;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

namespace Lurp.Storage;

internal sealed record PreparedIncrementalSnapshot(
    IReadOnlyList<string> PrunedSymbolIds,
    HashSet<string> DiffAndSearchSymbolIds,
    FilteredEdgeBatch ReplacementBatch,
    HashSet<string> AffectedSources,
    long CopyElapsedMs,
    long ScopeElapsedMs,
    long OrphanCleanupElapsedMs);

public class SqliteIndexStore : IEdgeStore, IDeclarationStore, IBindingIncompletenessStore, ISemanticDiffStore, IDisposable
{
    private readonly string _dbPath;
    private AnnotationStore? _annotations;
    private BindingIncompletenessStore? _bindingIncompletenessStore;
    private SqliteConnection? _connection;
    private bool _openedReadOnly;

    private DeclarationMaintenanceStore? _declMaintenance;
    private DeclarationReadStore? _declReader;
    private DeclarationWriteStore? _declWriter;
    private DiagnosticStore? _diagnostics;
    private SnapshotDocumentStore? _documents;
    private EdgeOperationsStore? _edgeOps;
    private ExtractorRegistryStore? _extractors;

    private SnapshotLifecycleStore? _lifecycle;
    private SnapshotPinStore? _pinStore;
    private SnapshotPruner? _pruner;
    private SearchIndexMaintenance? _searchMaintenance;
    private SearchSourceStore? _searchSource;
    private SearchSymbolStore? _searchSymbols;
    private TextSearchStore? _textSearch;
    private SemanticDiffStore? _semanticDiffStore;
    private SnapshotSymbolStore? _symbols;
    private SnapshotTimingStore? _timings;
    private SnapshotMetricStore? _metrics;
    private DeadCandidateStore? _deadCandidates;

    public SqliteIndexStore(string dbPath)
    {
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
    }

    public string DbPath => _dbPath;

    internal bool IsReadOnlyOpen => _connection != null && _openedReadOnly;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
            Close();
    }

    // ── Connection lifecycle ────────────────────────────────────────────

    public void Open()
    {
        if (_connection != null)
            return;

        _connection = CreateConnection(SqliteOpenMode.ReadWriteCreate);
        AttachStores();
    }

    public void OpenExisting()
    {
        if (_connection != null)
            return;

        _connection = CreateConnection(SqliteOpenMode.ReadWrite);
        AttachStores();
    }

    /// <summary>
    ///     Opens the database for reads only: the connection is opened with SQLite
    ///     <c>ReadOnly</c> mode and pinned with <c>query_only=ON</c>, so a read path
    ///     can neither write nor migrate, even if the file permissions would allow
    ///     it. Lurp registers a search function for direct queries.
    ///     <c>trusted_schema=OFF</c> prevents database schema objects from calling it.
    /// </summary>
    public void OpenReadOnly()
    {
        if (_connection != null)
            return;

        _connection = CreateConnection(SqliteOpenMode.ReadOnly);
        ExecutePragma("PRAGMA query_only=ON;");
        ExecutePragma("PRAGMA trusted_schema=OFF;");
        AttachStores();
    }

    private SqliteConnection CreateConnection(SqliteOpenMode mode)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = mode,
            // Foreign keys are enforced on every connection; the setting is explicit so it
            // does not depend on the SQLite build's default.
            ForeignKeys = true,
            // The Microsoft.Data.Sqlite 10.0.10 pool can give the same native handle
            // to two readers during parallel opens. Closing one can remove the
            // search function from the other.
            Pooling = false
        };

        var connection = new SqliteConnection(builder.ConnectionString);
        TextCaseMatching.Register(connection);
        connection.Open();
        _openedReadOnly = mode == SqliteOpenMode.ReadOnly;

        // Explicit busy handling for every connection: WAL lets readers proceed
        // while a writer commits, but writer-vs-writer still has to wait its turn
        // instead of failing with SQLITE_BUSY.
        // temp_store=MEMORY keeps the sorter and temporary B-trees off the disk.
        using (var command = connection.CreateCommand())
        {
            command.CommandText = mode == SqliteOpenMode.ReadOnly
                ? "PRAGMA busy_timeout=30000; PRAGMA temp_store=MEMORY;"
                : "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;";
            command.ExecuteNonQuery();
        }

        return connection;
    }

    private void AttachStores()
    {
        _lifecycle = new SnapshotLifecycleStore(_connection!);
        _pinStore = new SnapshotPinStore(_connection!);
        _documents = new SnapshotDocumentStore(_connection!);
        _symbols = new SnapshotSymbolStore(_connection!);
        _pruner = new SnapshotPruner(_connection!);
        _timings = new SnapshotTimingStore(_connection!);
        _metrics = new SnapshotMetricStore(_connection!);
        _declWriter = new DeclarationWriteStore(_connection!);
        _declReader = new DeclarationReadStore(_connection!);
        _declMaintenance = new DeclarationMaintenanceStore(_connection!);
        _edgeOps = new EdgeOperationsStore(_connection!);
        _diagnostics = new DiagnosticStore(_connection!);
        _annotations = new AnnotationStore(_connection!);
        _extractors = new ExtractorRegistryStore(_connection!);
        _searchSource = new SearchSourceStore(_connection!);
        _searchSymbols = new SearchSymbolStore(_connection!);
        _searchMaintenance = new SearchIndexMaintenance(_connection!);
        _textSearch = new TextSearchStore(_connection!);
        _semanticDiffStore = new SemanticDiffStore(_connection!);
        _bindingIncompletenessStore = new BindingIncompletenessStore(_connection!);
        _deadCandidates = new DeadCandidateStore(_connection!);
    }

    public void RefreshPlannerStatistics()
    {
        EnsureOpen();
        // analysis_limit caps the rows sampled per index, so the cost stays bounded at any size.
        ExecutePragma("PRAGMA analysis_limit=1000; ANALYZE;");
    }

    private void ExecutePragma(string sql)
    {
        using var command = _connection!.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Close()
    {
        if (_connection == null)
            return;

        _connection.Close();
        _connection.Dispose();
        _connection = null;
        _openedReadOnly = false;

        _lifecycle = null;
        _pinStore = null;
        _documents = null;
        _symbols = null;
        _pruner = null;
        _timings = null;
        _metrics = null;
        _declWriter = null;
        _declReader = null;
        _declMaintenance = null;
        _edgeOps = null;
        _diagnostics = null;
        _annotations = null;
        _extractors = null;
        _searchSource = null;
        _searchSymbols = null;
        _searchMaintenance = null;
        _textSearch = null;
        _semanticDiffStore = null;
        _bindingIncompletenessStore = null;
        _deadCandidates = null;
    }

    // ── Migrations (use their own connection) ──────────────────────────

    public void RunMigrations()
    {
        new MigrationRunner(_dbPath).RunMigrations();
    }

    public int GetCurrentSchemaVersion()
    {
        if (_connection != null)
            return MigrationRunner.GetCurrentSchemaVersion(_connection);

        return new MigrationRunner(_dbPath).GetCurrentSchemaVersion();
    }

    // ── Snapshot lifecycle, pins, documents and metrics ─────────────────

    public void SaveWorkspace(string id, string gitRoot, string solutionPath)
    {
        EnsureOpen();
        _lifecycle!.SaveWorkspace(id, gitRoot, solutionPath);
    }

    public void SaveSnapshot(SnapshotRow manifest) => SaveSnapshot(manifest, replaceExisting: false);

    internal void SaveSnapshot(SnapshotRow manifest, bool replaceExisting,
        IReadOnlyDictionary<string, string>? buildInputs = null)
    {
        EnsureOpen();
        _lifecycle!.SaveSnapshot(manifest, replaceExisting, _pruner!, buildInputs);
    }

    internal void CompleteIndex(string snapshotId)
    {
        EnsureOpen();
        using var transaction = _connection!.BeginTransaction();
        CompleteIndex(snapshotId, transaction);
        transaction.Commit();
    }

    internal void PromoteAndCompleteIndex(string stagingId, string targetId,
        CancellationToken cancellationToken, (string FromSnapshotId, IReadOnlyList<SemanticChange> Changes)? pendingChanges = null)
    {
        EnsureOpen();
        using var transaction = _connection!.BeginTransaction();
        _pruner!.PromoteSnapshot(stagingId, targetId, transaction);
        if (pendingChanges is { } pending)
            _semanticDiffStore!.SaveSemanticChanges(pending.FromSnapshotId, targetId, pending.Changes, transaction);
        _searchMaintenance!.InsertSearchIndex(targetId, transaction);
        cancellationToken.ThrowIfCancellationRequested();
        CompleteIndex(targetId, transaction);
        transaction.Commit();
    }

    private void CompleteIndex(string snapshotId, SqliteTransaction transaction)
    {
        _annotations!.PruneOrphanAnnotations(snapshotId, transaction);
        _lifecycle!.MarkSnapshotComplete(snapshotId, transaction);
    }

    public void MarkSnapshotComplete(string snapshotId)
    {
        EnsureOpen();
        _lifecycle!.MarkSnapshotComplete(snapshotId);
    }

    public void MarkSnapshotSelected(string snapshotId, DateTime selectedAtUtc) =>
        MarkSnapshotSelected(snapshotId, selectedAtUtc, buildInputs: null);

    internal void MarkSnapshotSelected(string snapshotId, DateTime selectedAtUtc,
        IReadOnlyDictionary<string, string>? buildInputs)
    {
        EnsureOpen();
        _lifecycle!.MarkSnapshotSelected(snapshotId, selectedAtUtc, buildInputs);
    }

    internal Dictionary<string, string> LoadBuildInputs(string snapshotId)
    {
        EnsureOpen();
        return _lifecycle!.LoadBuildInputs(snapshotId);
    }

    public void SaveExcludedSymbols(string snapshotId, IReadOnlyDictionary<string, HashSet<string>> excludedByProject)
    {
        EnsureOpen();
        _lifecycle!.SaveExcludedSymbols(snapshotId, excludedByProject);
    }

    public Dictionary<string, HashSet<string>> LoadExcludedSymbolsByProject(string snapshotId)
    {
        EnsureOpen();
        return _lifecycle!.LoadExcludedSymbolsByProject(snapshotId);
    }

    public void MarkSnapshotFailed(string snapshotId, string reasonCode, string? message) =>
        TryMarkSnapshotFailed(snapshotId, reasonCode, message);

    internal bool TryMarkSnapshotFailed(string snapshotId, string reasonCode, string? message)
    {
        EnsureOpen();
        return _lifecycle!.TryMarkSnapshotFailed(snapshotId, reasonCode, message);
    }

    public SnapshotFailureRow? GetLatestSnapshotFailure(string? workspaceId = null)
    {
        EnsureOpen();
        return _lifecycle!.GetLatestSnapshotFailure(workspaceId);
    }

    public SnapshotRow? LoadLatestSnapshot(string? workspaceId = null)
    {
        EnsureOpen();
        var pinned = _pinStore!.GetPinnedSnapshot(workspaceId);
        if (pinned != null)
        {
            var snap = _lifecycle!.LoadSnapshot(pinned.PinnedSnapshotId);
            if (snap != null)
                return snap;
        }
        return _lifecycle!.LoadLatestSnapshot(workspaceId);
    }

    public SnapshotRow? LoadSelectedLatestSnapshot(string? workspaceId = null, string? excludedSnapshotId = null)
    {
        EnsureOpen();
        return _lifecycle!.LoadLatestSnapshot(workspaceId, excludedSnapshotId);
    }

    public bool IsSnapshotReadable(string snapshotId, out string? status)
    {
        EnsureOpen();
        using var command = _connection!.CreateCommand();
        command.CommandText = "SELECT status FROM snapshots WHERE snapshot_id = @snapshotId;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        status = command.ExecuteScalar() as string;
        return string.Equals(status, SnapshotStatusValues.Complete, StringComparison.Ordinal);
    }

    public SnapshotRow? LoadSnapshotMetadata(string snapshotId)
    {
        EnsureOpen();
        return _lifecycle!.LoadSnapshotMetadata(snapshotId);
    }

    public SnapshotRow? LoadSnapshot(string snapshotId)
    {
        EnsureOpen();
        return _lifecycle!.LoadSnapshot(snapshotId);
    }

    public string? GetLatestSnapshotId(string? workspaceId = null)
    {
        EnsureOpen();
        var pinned = _pinStore!.GetPinnedSnapshotId(workspaceId);
        if (pinned != null)
            return pinned;
        return _lifecycle!.GetLatestSnapshotId(workspaceId);
    }

    public string? GetSelectedLatestSnapshotId(string? workspaceId = null)
    {
        EnsureOpen();
        return _lifecycle!.GetLatestSnapshotId(workspaceId);
    }

    public PinnedSnapshotRow? GetPinnedSnapshot(string? workspaceId = null)
    {
        EnsureOpen();
        return _pinStore!.GetPinnedSnapshot(workspaceId);
    }

    public string? GetStalePinnedSnapshotId(string? workspaceId = null)
    {
        EnsureOpen();
        return _pinStore!.GetStalePinnedSnapshotId(workspaceId);
    }

    public string? ClearStalePin(string? workspaceId = null)
    {
        EnsureOpen();
        return _pinStore!.ClearStalePin(workspaceId);
    }

    public SetPinnedSnapshotResult SetPinnedSnapshot(string snapshotId)
    {
        EnsureOpen();
        return _pinStore!.SetPinnedSnapshot(snapshotId);
    }

    public bool ClearPinnedSnapshot(string? workspaceId = null)
    {
        EnsureOpen();
        return _pinStore!.ClearPinnedSnapshot(workspaceId);
    }

    public string? GetSnapshotStatus(string snapshotId, string workspaceId)
    {
        EnsureOpen();
        return _lifecycle!.GetSnapshotStatus(snapshotId, workspaceId);
    }

    public List<string> GetSnapshotIds(string workspaceId)
    {
        EnsureOpen();
        return _lifecycle!.GetSnapshotIds(workspaceId);
    }

    public (string Status, string BuildStrategy)? GetExistingSnapshotState(string snapshotId, string workspaceId)
    {
        EnsureOpen();
        return _lifecycle!.GetExistingSnapshotState(snapshotId, workspaceId);
    }

    public bool IsPinnedSnapshot(string snapshotId)
    {
        EnsureOpen();
        return _pinStore!.IsPinnedSnapshot(snapshotId);
    }

    public bool DocumentExists(string relativePath, string snapshotId)
    {
        EnsureOpen();
        return _documents!.DocumentExists(relativePath, snapshotId);
    }

    public string? GetSource(string relativePath, string snapshotId)
    {
        EnsureOpen();
        return _documents!.GetSource(relativePath, snapshotId);
    }

    public SourceSlice? GetSourceSlice(string relativePath, string snapshotId, int? startLine, int? endLine, int? contextLines)
    {
        EnsureOpen();
        return _documents!.GetSourceSlice(relativePath, snapshotId, startLine, endLine, contextLines);
    }

    public Dictionary<string, string> GetDocumentVersionIdsByPath(string snapshotId)
    {
        EnsureOpen();
        return _documents!.GetDocumentVersionIdsByPath(snapshotId);
    }

    internal Dictionary<string, string> GetSourceDocumentVersionIdsByPath(string snapshotId)
    {
        EnsureOpen();
        return _documents!.GetDocumentVersionIdsByPath(snapshotId, sourceOnly: true);
    }

    public List<string> GetDocumentVersionIdsForDocuments(string snapshotId, IEnumerable<string> documentPaths)
    {
        EnsureOpen();
        return _documents!.GetDocumentVersionIdsForDocuments(snapshotId, documentPaths);
    }

    public List<string> GetSymbolIdsInSnapshot(string snapshotId, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _symbols!.GetSymbolIdsInSnapshot(snapshotId, cancellationToken);
    }

    internal SnapshotBuildStamp? GetSnapshotBuildStamp(string snapshotId)
    {
        EnsureOpen();
        return _lifecycle!.GetSnapshotBuildStamp(snapshotId);
    }

    internal IDisposable BeginCancellationInterrupt(CancellationToken cancellationToken)
    {
        EnsureOpen();
        return new SqliteInterruptScope(_connection!, cancellationToken);
    }

    public int CountSymbolsInSnapshot(string snapshotId)
    {
        EnsureOpen();
        return _symbols!.CountSymbolsInSnapshot(snapshotId);
    }

    public void DeleteIncompleteSnapshots()
    {
        EnsureOpen();
        _pruner!.DeleteIncompleteSnapshots();
    }

    public void PruneOldSnapshots(int keep = 3)
    {
        EnsureOpen();
        _pruner!.PruneOldSnapshots(keep);
    }

    public void DeleteSnapshotData(string snapshotId)
    {
        EnsureOpen();
        _pruner!.DeleteSnapshotData(snapshotId);
    }

    public void SaveTimings(string snapshotId, IEnumerable<SnapshotTimingRow> timings)
    {
        EnsureOpen();
        _timings!.SaveTimings(snapshotId, timings);
    }

    public List<SnapshotTimingRow> GetTimings(string snapshotId)
    {
        EnsureOpen();
        return _timings!.GetTimings(snapshotId);
    }

    public void SaveMetrics(string snapshotId, IReadOnlyDictionary<string, long> metrics)
    {
        EnsureOpen();
        _metrics!.SaveMetrics(snapshotId, metrics);
    }

    public Dictionary<string, long> GetMetrics(string snapshotId)
    {
        EnsureOpen();
        return _metrics!.GetMetrics(snapshotId);
    }

    public void SaveBindingIncompleteness(string snapshotId, IEnumerable<BindingIncompletenessRecord> records)
    {
        EnsureOpen();
        _bindingIncompletenessStore!.SaveBindingIncompleteness(snapshotId, records);
    }

    public List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName = null)
    {
        EnsureOpen();
        return _bindingIncompletenessStore!.GetBindingIncompleteness(snapshotId, projectName);
    }

    // ── IDeclarationStore ──────────────────────────────────────────────

    public void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations)
    {
        EnsureOpen();
        _declWriter!.SaveDeclarations(snapshotId, declarations);
    }

    public IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId)
    {
        EnsureOpen();
        return _declReader!.GetSymbolInfo(symbolId, snapshotId);
    }

    public Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetSymbolInfos(snapshotId, symbolIds, cancellationToken);
    }

    public Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId, IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetAccessorsBySymbol(snapshotId, associatedSymbolIds, cancellationToken);
    }

    public string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false)
    {
        EnsureOpen();
        return _declReader!.GetSymbolSource(symbolId, snapshotId, viewKind, includeGenerated);
    }

    public Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetDeclarationParts(snapshotId, symbolIds, includeGenerated, view, includeContent, cancellationToken);
    }

    public Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId, IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetDeclarationDocuments(snapshotId, documentVersionIds, cancellationToken);
    }

    public Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths)
    {
        EnsureOpen();
        return _documents!.LookupSnapshotDocuments(snapshotId, documentPaths);
    }

    public IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds)
    {
        EnsureOpen();
        return _declReader!.GetGeneratedOnlySourceSymbolIds(snapshotId, symbolIds);
    }

    public string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated)
    {
        EnsureOpen();
        return _declReader!.GetContainingTypeSource(symbolId, snapshotId, includeGenerated);
    }

    public string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated)
    {
        EnsureOpen();
        return _declReader!.GetSurroundingLines(symbolId, snapshotId, contextLines, includeGenerated);
    }

    internal Dictionary<string, List<string>> GetDeclarationDocumentPaths(string snapshotId, IReadOnlyCollection<string> symbolIds)
    {
        EnsureOpen();
        return _declReader!.GetDeclarationDocumentPaths(snapshotId, symbolIds);
    }

    public List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false)
    {
        EnsureOpen();
        return _declReader!.GetDeclarationLocations(symbolId, snapshotId, includeGenerated);
    }

    public Dictionary<string, DeclarationLocation> GetFirstDeclarationLocations(string snapshotId, IReadOnlyCollection<string> symbolIds)
    {
        EnsureOpen();
        return _declReader!.GetFirstDeclarationLocations(snapshotId, symbolIds);
    }

    public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetDocumentVersionIdsBySymbol(snapshotId, cancellationToken);
    }

    public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetDocumentVersionIdsBySymbol(snapshotId, symbolIds, cancellationToken);
    }

    public Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.GetSymbolDiffInfoBySymbol(snapshotId, cancellationToken);
    }

    public List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds)
    {
        EnsureOpen();
        return _declMaintenance!.GetSymbolIdsByDocumentVersionIds(snapshotId, documentVersionIds);
    }

    public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false)
    {
        EnsureOpen();
        return _declMaintenance!.NavigateToLocation(relativePath, line, snapshotId, includeGenerated, null);
    }

    public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated, int? column)
    {
        EnsureOpen();
        return _declMaintenance!.NavigateToLocation(relativePath, line, snapshotId, includeGenerated, column);
    }

    public DeclarationOutlinePage? GetDeclarationsOutline(string relativePath, string snapshotId, bool includeGenerated, int limit, OutlineCursor? cursor)
    {
        EnsureOpen();
        return _declReader!.GetDeclarationsOutline(relativePath, snapshotId, includeGenerated, limit, cursor);
    }

    // ── IEdgeStore ─────────────────────────────────────────────────────

    public int SaveEdges(string snapshotId, IEnumerable<EdgeRecord> edges)
    {
        EnsureOpen();
        return _edgeOps!.SaveEdges(snapshotId, edges);
    }

    public FilteredEdgeBatch FilterIndexEdges(string snapshotId, IEnumerable<EdgeRecord> edges, IReadOnlySet<string> excludedSymbolIds)
    {
        EnsureOpen();
        return _edgeOps!.FilterIndexEdges(null, snapshotId, edges, excludedSymbolIds, null, null, null);
    }

    public void SaveFilteredEdges(string snapshotId, FilteredEdgeBatch batch)
    {
        EnsureOpen();
        _edgeOps!.SaveFilteredEdges(snapshotId, batch);
    }

    public void SaveDiagnostics(string snapshotId, IEnumerable<DiagnosticRecord> diagnostics)
    {
        EnsureOpen();
        _diagnostics!.SaveDiagnostics(snapshotId, diagnostics);
    }

    public void SaveAnnotations(string snapshotId, IEnumerable<AnnotationRecord> annotations)
    {
        EnsureOpen();
        _annotations!.SaveAnnotations(snapshotId, annotations);
    }

    public long SaveUserAnnotation(string snapshotId, string symbolId, string kind, string value)
    {
        EnsureOpen();
        return _annotations!.SaveUserAnnotation(snapshotId, symbolId, kind, value);
    }

    public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.GetEdges(snapshotId, symbolId, cancellationToken);
    }

    public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);
    }

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
        string snapshotId,
        IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges)
    {
        EnsureOpen();
        return _edgeOps!.GetEdgeSites(snapshotId, edges);
    }

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
        string snapshotId,
        IEnumerable<EdgeRecord> edges,
        bool includeGenerated)
    {
        EnsureOpen();
        return _edgeOps!.GetEdgesAtSites(snapshotId, edges, includeGenerated);
    }

    public bool IsGraphNodeEdgeTarget(string snapshotId, string nodeId)
    {
        EnsureOpen();
        return _edgeOps!.IsGraphNodeEdgeTarget(snapshotId, nodeId);
    }

    public IReadOnlyList<string> ReadBoundaryIdentities(string snapshotId, string nodeId)
    {
        EnsureOpen();
        return _edgeOps!.ReadBoundaryIdentities(snapshotId, nodeId);
    }

    public List<DiagnosticRecord> GetDiagnostics(string snapshotId, string? projectName = null)
    {
        EnsureOpen();
        return _diagnostics!.GetDiagnostics(snapshotId, projectName);
    }

    public DiagnosticsPage GetDiagnosticsPage(
        string snapshotId,
        string? projectName,
        string? documentPath,
        string? severity,
        bool excludeHidden,
        string? id,
        int limit,
        DiagnosticsCursor? cursor,
        bool includeGenerated = false)
    {
        EnsureOpen();
        var gitRoot = _lifecycle!.GetSnapshotGitRoot(snapshotId);
        return _diagnostics!.GetDiagnosticsPage(snapshotId, projectName, documentPath, severity, excludeHidden, includeGenerated, id, limit, cursor, gitRoot);
    }

    public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null)
    {
        EnsureOpen();
        return _annotations!.GetAnnotations(snapshotId, symbolId);
    }

    public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds)
    {
        EnsureOpen();
        return _annotations!.GetAnnotations(snapshotId, symbolIds);
    }

    public AnnotationPage GetAnnotationsPage(string snapshotId, string? symbolId, string? documentPath, string? kind, int limit, AnnotationCursor? cursor)
    {
        EnsureOpen();
        return _annotations!.GetAnnotationsPage(snapshotId, symbolId, documentPath, kind, limit, cursor);
    }

    public int CountEdges(string snapshotId)
    {
        EnsureOpen();
        return _edgeOps!.CountEdges(snapshotId);
    }

    public int CountDiagnostics(string snapshotId)
    {
        EnsureOpen();
        return _diagnostics!.CountDiagnostics(snapshotId);
    }

    public int CountDocumentsInSnapshot(string snapshotId)
    {
        EnsureOpen();
        return _documents!.CountDocumentsInSnapshot(snapshotId);
    }

    public int CountProjectsInSnapshot(string snapshotId)
    {
        EnsureOpen();
        return _lifecycle!.CountProjectsInSnapshot(snapshotId);
    }

    public List<EdgeRecord> GetEdgesByKind(string snapshotId, string kind)
    {
        EnsureOpen();
        return _edgeOps!.GetEdgesByKind(snapshotId, kind);
    }

    internal List<(string SourceSymbolId, string? SourceDocumentPath)> GetIncomingEdgeSources(
        string snapshotId, IReadOnlyCollection<string> targetSymbolIds)
    {
        EnsureOpen();
        return _edgeOps!.GetIncomingEdgeSources(snapshotId, targetSymbolIds);
    }

    public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.ReadIncomingPage(snapshotId, ownerIds, kinds, after, cancellationToken);
    }

    public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.ReadOutgoingPage(snapshotId, ownerIds, kinds, after, cancellationToken);
    }

    public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);
    }

    public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);
    }

    public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
        bool includeGenerated, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _edgeOps!.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
    }

    public bool TryRetractAnnotation(string snapshotId, long annotationId)
    {
        EnsureOpen();
        return _annotations!.TryRetractAnnotation(snapshotId, annotationId);
    }

    public void PruneSnapshotGraphNodes(string snapshotId)
    {
        EnsureOpen();
        _edgeOps!.PruneSnapshotGraphNodes(snapshotId);
    }

    public void UpsertExtractors(IEnumerable<(string Name, string Version, string Description)> extractors)
    {
        EnsureOpen();
        _extractors!.UpsertExtractors(extractors);
    }

    public bool HasStaleExtractorVersions(string snapshotId, IReadOnlyCollection<string> currentVersions)
    {
        EnsureOpen();
        return _extractors!.HasStaleExtractorVersions(snapshotId, currentVersions);
    }

    // ── Full-text and symbol search ────────────────────────────────────

    /// <summary>
    ///     Full FTS rebuild. Runs after all documents, symbol membership, semantic diff,
    ///     and orphan cleanup are persisted for the snapshot, and must finish before
    ///     <see cref="SqliteIndexStore.MarkSnapshotComplete" />.
    /// </summary>
    public void BuildSearchIndex(string snapshotId)
    {
        EnsureOpen();
        _searchMaintenance!.BuildSearchIndex(snapshotId);
    }

    public void BuildSearchIndex(string snapshotId, HashSet<string> changedDocumentPaths, HashSet<string> changedSymbolIds)
    {
        EnsureOpen();
        _searchMaintenance!.BuildSearchIndex(snapshotId, changedDocumentPaths, changedSymbolIds);
    }

    public List<SourceSearchResult> SearchSource(string query, string snapshotId, int limit = 20, bool includeGenerated = false, int snippetTokens = 64)
    {
        EnsureOpen();
        return _searchSource!.SearchSource(query, snapshotId, limit, includeGenerated, snippetTokens);
    }

    /// <summary>
    ///     Keyset-paginated symbol search. Fetches one extra row beyond <paramref name="limit" />
    ///     to determine whether a next page exists, then returns an opaque cursor for it rather
    ///     than an offset : offsets shift under duplicate-free re-ordering, cursors do not.
    /// </summary>
    public SymbolSearchPage SearchSymbolsPage(string query, string snapshotId, int limit, bool includeGenerated, string? kind, SearchCursor? cursor)
    {
        EnsureOpen();
        return _searchSymbols!.SearchSymbolsPage(query, snapshotId, limit, includeGenerated, kind, cursor);
    }

    public List<IndexedSymbolInfo> FindSymbols(SymbolKey key, string value, string snapshotId, bool includeGenerated = false)
    {
        EnsureOpen();
        return _searchSymbols!.FindSymbols(key, value, snapshotId, includeGenerated);
    }

    /// <summary>
    ///     Keyset-paginated literal search. Fetches one extra row beyond <paramref name="limit"/>
    ///     to determine whether a next page exists, then returns an opaque cursor.
    /// </summary>
    public TextSearchPage SearchTextPage(string query, string snapshotId, int limit, bool includeGenerated, bool ignoreCase, TextSearchCursor? cursor)
    {
        EnsureOpen();
        return _textSearch!.SearchTextPage(query, snapshotId, limit, includeGenerated, ignoreCase, cursor);
    }

    internal IReadOnlySet<string> GetCollidingDocCommentIds(string snapshotId)
    {
        EnsureOpen();
        var result = new HashSet<string>(StringComparer.Ordinal);
        using var command = _connection!.CreateCommand();
        command.CommandText = """
            SELECT s.doc_comment_id
            FROM snapshot_symbols ss
            JOIN symbols s ON s.symbol_id = ss.symbol_id
            WHERE ss.snapshot_id = @snapshotId
            GROUP BY s.doc_comment_id
            HAVING COUNT(*) > 1;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }

    public DeadCandidatePage GetDeadCandidatesPage(string snapshotId, string? project, string? document, string? kind, bool includePublic, bool includeGenerated, bool includeTests, int limit, DeadCandidateCursor? cursor, string? status = null)
    {
        EnsureOpen();
        return _deadCandidates!.GetDeadCandidatesPage(snapshotId, project, document, kind, includePublic, includeGenerated, includeTests, limit, cursor, status);
    }

    // ── Semantic diff reads ────────────────────────────────────────────

    public IReadOnlyList<SymbolTransitionCandidate> LoadTransitionCandidates(string snapshotId, IReadOnlyCollection<string> symbolIds, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        return _declReader!.LoadTransitionCandidates(snapshotId, symbolIds, cancellationToken);
    }

    // ── ISemanticDiffStore ─────────────────────────────────────────────

    public void SaveSemanticChanges(string fromSnapshotId, string toSnapshotId, IEnumerable<SemanticChange> changes)
    {
        EnsureOpen();
        _semanticDiffStore!.SaveSemanticChanges(fromSnapshotId, toSnapshotId, changes);
    }

    public List<SemanticChange> GetSemanticChanges(string fromSnapshotId, string toSnapshotId)
    {
        EnsureOpen();
        return _semanticDiffStore!.GetSemanticChanges(fromSnapshotId, toSnapshotId);
    }

    public List<SemanticChange> GetSemanticChangesForSymbol(string toSnapshotId, string symbolId)
    {
        EnsureOpen();
        return _semanticDiffStore!.GetSemanticChangesForSymbol(toSnapshotId, symbolId);
    }

    internal PreparedIncrementalSnapshot PrepareIncrementalSnapshot(
        string previousSnapshotId,
        string newSnapshotId,
        IReadOnlyCollection<string> affectedProjects,
        IReadOnlyCollection<string> extractionScopePaths,
        IReadOnlyCollection<string> changedPaths,
        IReadOnlyList<EdgeRecord> replacementEdges,
        IReadOnlySet<string> excludedSymbolIds,
        bool copySearchIndex,
        CancellationToken cancellationToken)
    {
        EnsureOpen();
        var scopePaths = extractionScopePaths
            .Select(PathNormalizer.ToForwardSlash)
            .Distinct(PathNormalizer.PathComparer)
            .ToArray();
        var changed = changedPaths
            .Select(PathNormalizer.ToForwardSlash)
            .Distinct(PathNormalizer.PathComparer)
            .ToArray();
        var affected = affectedProjects.Distinct(StringComparer.Ordinal).ToArray();
        var copySw = new Stopwatch();
        var scopeSw = new Stopwatch();
        var orphanSw = new Stopwatch();
        using var transaction = _connection!.BeginTransaction();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            scopeSw.Start();
            var invalidatedVersionIds = _documents!.GetDocumentVersionIdsForDocuments(
                transaction, previousSnapshotId, scopePaths);
            var oldScopeSymbolIds = invalidatedVersionIds.Count > 0
                ? _declMaintenance!.GetSymbolIdsByDocumentVersionIds(transaction, previousSnapshotId, invalidatedVersionIds)
                : [];
            var oldScopeSymbolSet = oldScopeSymbolIds.ToHashSet(StringComparer.Ordinal);
            scopeSw.Stop();

            copySw.Start();
            _declMaintenance!.CopySurvivingDeclarations(transaction, previousSnapshotId, newSnapshotId, invalidatedVersionIds);
            _symbols!.CopyLinkedSnapshotSymbols(transaction, previousSnapshotId, newSnapshotId);
            copySw.Stop();

            scopeSw.Start();
            var prunedSymbolIds = _symbols!.PruneUnlinkedSnapshotSymbols(transaction, newSnapshotId, oldScopeSymbolIds);
            var currentScopeVersionIds = _documents!.GetDocumentVersionIdsForDocuments(
                transaction, newSnapshotId, scopePaths);
            var currentScopeSymbolIds = currentScopeVersionIds.Count > 0
                ? _declMaintenance!.GetSymbolIdsByDocumentVersionIds(transaction, newSnapshotId, currentScopeVersionIds)
                : [];
            var diffAndSearchSymbolIds = new HashSet<string>(currentScopeSymbolIds, StringComparer.Ordinal);
            foreach (var id in prunedSymbolIds)
                diffAndSearchSymbolIds.Add(id);
            scopeSw.Stop();

            copySw.Start();
            _diagnostics!.CopyUnaffectedDiagnostics(transaction, previousSnapshotId, newSnapshotId, affected);
            _annotations!.CopySurvivingAnnotations(transaction, previousSnapshotId, newSnapshotId, scopePaths);
            _bindingIncompletenessStore!.CopyBindingIncompletenessExcludingDocuments(
                transaction, previousSnapshotId, newSnapshotId, scopePaths);
            if (copySearchIndex)
            {
                _searchMaintenance!.CopyUnchangedSourceFts(transaction, previousSnapshotId, newSnapshotId, changed);
                _searchMaintenance!.CopySurvivingSymbolFts(transaction, previousSnapshotId, newSnapshotId, diffAndSearchSymbolIds);
            }
            var selection = _edgeOps!.ReadEligibleCarriedEdges(
                transaction, previousSnapshotId, scopePaths, oldScopeSymbolSet, cancellationToken);
            var oldGraphNodes = _edgeOps!.ReadGraphNodeIds(transaction, previousSnapshotId);
            copySw.Stop();

            orphanSw.Start();
            var eligibleEndpoints = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in selection.Eligible)
            {
                eligibleEndpoints.Add(row.SourceSymbolId);
                eligibleEndpoints.Add(row.TargetSymbolId);
            }
            var carriedBoundaryIds = oldGraphNodes.Where(eligibleEndpoints.Contains).ToHashSet(StringComparer.Ordinal);
            var generalCarriedBoundaryIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in selection.Eligible)
            {
                if (row.Kind is nameof(EdgeKind.Throws) or nameof(EdgeKind.Catches))
                    continue;
                if (carriedBoundaryIds.Contains(row.SourceSymbolId))
                    generalCarriedBoundaryIds.Add(row.SourceSymbolId);
                if (carriedBoundaryIds.Contains(row.TargetSymbolId))
                    generalCarriedBoundaryIds.Add(row.TargetSymbolId);
            }
            var declaredSymbolIds = _edgeOps.ReadDeclaredSymbolIds(transaction, newSnapshotId);
            var atRiskCarried = _edgeOps.ReadAtRiskCarriedEdges(
                transaction, previousSnapshotId, selection, prunedSymbolIds, cancellationToken);
            var replacementBatch = _edgeOps.FilterIndexEdges(
                transaction, newSnapshotId, replacementEdges, excludedSymbolIds, declaredSymbolIds,
                atRiskCarried, carriedBoundaryIds, generalCarriedBoundaryIds);
            orphanSw.Stop();

            copySw.Start();
            var rejected = replacementBatch.RejectedCarriedEdgeIds;
            var survivedOldEdgeIds = selection.Eligible
                .Where(row => !rejected.Contains(row.EdgeId))
                .Select(row => row.EdgeId)
                .ToHashSet();
            _edgeOps.CopyCarriedEdges(transaction, previousSnapshotId, newSnapshotId, scopePaths, selection,
                survivedOldEdgeIds, oldGraphNodes, declaredSymbolIds, cancellationToken);
            copySw.Stop();

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            selection.AffectedSources.UnionWith(replacementBatch.Survivors.Select(edge => edge.SourceSymbolId));
            return new PreparedIncrementalSnapshot(
                prunedSymbolIds,
                diffAndSearchSymbolIds,
                replacementBatch,
                selection.AffectedSources,
                copySw.ElapsedMilliseconds,
                scopeSw.ElapsedMilliseconds,
                orphanSw.ElapsedMilliseconds);
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private void EnsureOpen()
    {
        if (_connection == null)
            throw new InvalidOperationException("Store is not open. Call Open() first.");
    }
}
