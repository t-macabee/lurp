using System.ComponentModel;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Mcp.Tools;

[McpServerToolType]
internal sealed class IndexTool
{
    private readonly McpSessionContext _session;
    private readonly McpIndexSessionState _indexState;
    private readonly Func<string, SqliteIndexStore> _storeFactory;

    public IndexTool(McpSessionContext session, McpIndexSessionState indexState, Func<string, SqliteIndexStore>? storeFactory = null)
    {
        _session = session;
        _indexState = indexState;
        _storeFactory = storeFactory ?? (static path => new SqliteIndexStore(path));
    }

    [McpServerTool(Name = "lurp_index", Title = "Lurp Index", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(IndexOperationResponse))]
    [Description("Index or re-index the solution the serve session was started with (`--solution=`), including bootstrapping an unindexed workspace. Starts a background run (`strategy` full|incremental, default full on the first run and incremental on subsequent runs; `force` with strategy full to re-extract an identical snapshot; `with_analyzers` to run third-party Roslyn analyzer diagnostics, off by default while compiler diagnostics always run). Returns at once with {operation_id,status:running}. Progress keeps the last 500 lines; poll with {operation_id,progress_offset} set to next_progress_offset from the previous reply to read only new lines (progress_omitted counts lines already dropped). Cancel by calling lurp_index with {operation_id,cancel:true} (sets cancel_requested:true on a running operation). Cancellation requires an operation_id; an empty operation_id is rejected. If cancellation stops the run, later polls report cancelled. Reports the snapshot id the run built or reused, whatever database pin is set. While running, read tools keep answering from the previous complete snapshot; once complete, read tools automatically advance to the new snapshot (unless a persistent database pin is set via --mode=pin-snapshot) and report snapshot_updated on the next read.")]
    public CallToolResult LurpIndex(
        [Description("Index strategy: full or incremental. Default: full on the first run, incremental on subsequent runs.")] string? strategy = null,
        [Description("With strategy full, re-extract even when the deterministic snapshot id already exists as a completed snapshot. With incremental, an unchanged workspace reports no changes and skips the run.")] bool? force = null,
        [Description("Operation id returned by a start call; required for polling or cancelling.")] string? operation_id = null,
        [Description("Cancel the running operation named by operation_id.")] bool? cancel = null,
        [Description("Run third-party Roslyn analyzer diagnostics during indexing (default false; compiler diagnostics always run).")] bool? with_analyzers = null,
        [Description("Skip third-party Roslyn analyzer diagnostics (default true; kept for compatibility, cannot be combined with with_analyzers).")] bool? skip_analyzers = null,
        [Description("Return progress lines from this position onward; requires operation_id.")] long? progress_offset = null,
        CancellationToken cancellationToken = default) =>
        _session.RunTool(() =>
        {
            if (operation_id == "")
                throw new McpProtocolException("operation_id must not be empty.", McpErrorCode.InvalidParams);
            if (cancel == true && operation_id == null)
                throw new McpProtocolException("cancel requires an operation_id.", McpErrorCode.InvalidParams);
            if (progress_offset != null && string.IsNullOrEmpty(operation_id))
                throw new McpProtocolException("progress_offset requires an operation_id.", McpErrorCode.InvalidParams);
            if (with_analyzers.HasValue && skip_analyzers.HasValue)
                throw new McpProtocolException("with_analyzers and skip_analyzers cannot be combined.", McpErrorCode.InvalidParams);
            var skipAnalyzers = with_analyzers.HasValue
                ? !with_analyzers.Value
                : skip_analyzers ?? true;

            // Poll / cancel path when operation_id is supplied.
            if (!string.IsNullOrEmpty(operation_id))
            {
                var snapshot = cancel == true ? _indexState.TryCancel(operation_id, progress_offset) : _indexState.Snapshot(operation_id, progress_offset);
                if (snapshot == null)
                    throw new McpProtocolException($"unknown operation_id '{operation_id}'.", McpErrorCode.InvalidParams);

                return ToResult(snapshot);
            }

            // Start new run — validate single-flight.
            var runningOperationId = _indexState.RunningOperationId;
            if (runningOperationId != null)
                throw new McpProtocolException($"an index is already running (operation_id={runningOperationId}); wait or cancel it before starting another.", McpErrorCode.InvalidParams);

            if (strategy != null)
            {
                var s = strategy.ToLowerInvariant();
                if (!IndexRunner.Strategies.Contains(s, StringComparer.Ordinal))
                    throw new McpProtocolException("strategy must be 'full' or 'incremental'.", McpErrorCode.InvalidParams);
            }

            var solutionPath = _session.SolutionPath;

            if (string.IsNullOrEmpty(solutionPath) || !File.Exists(solutionPath))
                throw new McpProtocolException("no solution configured. Start --mode=serve with --solution=path (or set LURP_SOLUTION_PATH), then index.", McpErrorCode.InvalidParams);

            var dbPath = Path.GetFullPath(_session.DbPath);

            // Acquire locks before starting the operation.
            var solutionLockKey = IndexRunLock.NormalizeKey(solutionPath);
            var solutionLock = IndexRunLock.TryAcquire(solutionLockKey);
            if (solutionLock == null)
                throw new McpProtocolException($"another Lurp index run is using solution {solutionPath}", McpErrorCode.InvalidParams);

            FileStream databaseLock;
            try
            {
                databaseLock = IndexRunLock.TryAcquireDatabase(dbPath)
                    ?? throw new McpProtocolException($"another Lurp index run is using database {dbPath}", McpErrorCode.InvalidParams);
            }
            catch
            {
                solutionLock.Dispose();
                throw;
            }

            var operationId = Guid.NewGuid().ToString("N");
            IndexOperationSnapshot startSnapshot;
            CancellationTokenSource? cts = null;
            IndexOperation? op = null;
            Task? task = null;
            try
            {
                cts = new CancellationTokenSource();
                op = _indexState.TryStart(operationId, cts, _session.ActiveSnapshotId);
                if (op == null)
                    throw new McpProtocolException("an index is already running; wait or cancel it before starting another.", McpErrorCode.InvalidParams);

                startSnapshot = op.ToSnapshot();

                // The background task uses its own token and owns the locks once started.
                var opCts = cts;
                var opRef = op;
                var opSink = new McpIndexOutputSink(op);
                task = Task.Run(async () =>
                {
                    Action publish;
                    using (solutionLock)
                    using (databaseLock)
                    using (opCts)
                    {
                        try
                        {
                            // Writer store — separate from the session's query_only connection so readers
                            // keep answering from the old pin while the run is active.
                            using var store = _storeFactory(dbPath);
                            store.Open();
                            store.RunMigrations();

                            var skipAdapters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                            var selectedSnapshotId = await IndexRunner.RunAsync(store, solutionPath, skipAdapters, strategy, verbose: false, output: opSink, skipDiff: false, force: force ?? false, skipAnalyzers: skipAnalyzers, cancellationToken: opCts.Token);
                            opSink.WriteLine($"index operation {operationId} completed. snapshot: {selectedSnapshotId}");
                            publish = () => opRef.Complete(selectedSnapshotId);
                        }
                        catch (OperationCanceledException)
                        {
                            opSink.WriteLine($"index operation {operationId} cancelled.");
                            publish = opRef.Cancel;
                        }
                        catch (WorkspaceUnreadableException wue)
                        {
                            opSink.WriteErrorLine($"ERROR: workspace unreadable: {wue.Message}");
                            publish = () => opRef.Fail(wue.Message, "workspace_unreadable", McpErrorMapper.WorkspaceUnreadable(wue));
                        }
                        catch (Exception ex)
                        {
                            var message = IndexDatabaseErrors.Describe(ex, dbPath);
                            opSink.WriteErrorLine($"ERROR: index failed: {message}");
                            publish = () => opRef.Fail(message, "index_failed", new { message });
                        }
                    }

                    // Publish the final status only after the store, the locks and the token source
                    // are released: a client that sees it can delete the database or start the next run.
                    _session.InvalidateFreshnessCache();
                    publish();
                }, CancellationToken.None);

                op.BackgroundTask = task;
            }
            catch (Exception ex)
            {
                // The task did not start: this method still owns the locks and the CTS.
                // Release them, and mark the operation failed so a later call does not see a
                // stuck "Running".
                if (task == null)
                {
                    solutionLock.Dispose();
                    databaseLock.Dispose();

                    cts?.Dispose();

                    op?.Fail(ex.Message, "index_failed", new { message = ex.Message });
                }

                throw;
            }

            return ToResult(startSnapshot);
        }, cancellationToken);

    private static CallToolResult ToResult(IndexOperationSnapshot snapshot) =>
        McpToolResult.Success(new IndexOperationResponse(
            snapshot.OperationId, snapshot.Status, snapshot.StartedAtUtc, snapshot.FinishedAtUtc,
            snapshot.Progress, snapshot.ErrorMessage, snapshot.ErrorCode, snapshot.ErrorData,
            snapshot.ResultSnapshotId, snapshot.PreviousSnapshotId, snapshot.CancelRequested,
            snapshot.ProgressOffset, snapshot.NextProgressOffset, snapshot.ProgressOmitted));

    private sealed class McpIndexOutputSink : IOutputSink
    {
        private readonly IndexOperation _op;

        public McpIndexOutputSink(IndexOperation op)
        {
            _op = op;
        }

        public void Write(string message)
        {
            _op.AppendProgress(message);
        }

        public void WriteLine(string message = "")
        {
            _op.AppendProgress(message);
        }

        public void WriteErrorLine(string message = "")
        {
            _op.AppendProgress(message);
        }
    }
}

internal sealed record IndexOperationResponse(
    string operation_id,
    string status,
    DateTime started_at_utc,
    DateTime? finished_at_utc,
    IReadOnlyList<string> progress,
    string? error,
    string? error_code,
    object? error_data,
    string? result_snapshot_id,
    string? previous_snapshot_id,
    bool cancel_requested,
    long progress_offset,
    long next_progress_offset,
    long progress_omitted);
