using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class IncrementalWriteTests : IntegrationTestBase
{
    private sealed record SyntheticRun(
        List<WriteEvent> Events,
        List<ObservedStatement> Statements,
        List<ObservedTransaction> Transactions,
        PreparedIncrementalSnapshot Prepared,
        string OldSnapshotId,
        string NewSnapshotId);

    private sealed record ObservedSnapshotRow(string SnapshotId, string Status, string? FailureReasonCode, string? BuildStrategy);

    private sealed class ObservedRun
    {
        public string? SnapshotId { get; init; }
        public Exception? Failure { get; init; }
        public CapturingOutputSink Sink { get; init; } = null!;
        public List<WriteEvent> Events { get; init; } = [];
        public List<ObservedStatement> Statements { get; init; } = [];
        public List<ObservedTransaction> Transactions { get; init; } = [];
        public List<ObserverMarker> Markers { get; init; } = [];
        public List<ObservedSnapshotRow> Snapshots { get; init; } = [];
        public Dictionary<string, long> FinalCounts { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed class MarkerSink(IOutputSink inner, WriteObserver observer) : IOutputSink
    {
        private bool _started;
        private bool _ended;

        public void Write(string message)
        {
            if (!_started && message.Contains("Preparing snapshot data", StringComparison.Ordinal))
            {
                observer.Mark("preparation_start");
                _started = true;
            }
            inner.Write(message);
        }

        public void WriteLine(string message = "")
        {
            inner.WriteLine(message);
            if (_started && !_ended && message.Contains("done.", StringComparison.Ordinal))
            {
                observer.Mark("preparation_end");
                _ended = true;
            }
        }

        public void WriteErrorLine(string message = "")
        {
            inner.WriteErrorLine(message);
        }
    }

    private string CleanDbPath => Path.Combine(TestDir, "clean.db");
    private string Workspace => WorkspaceId.Create(TestDir, Path.GetFullPath(SolutionPath)).Value;

    private async Task<(string SnapshotId, CapturingOutputSink Sink)> RunFullAtAsync(string dbPath)
    {
        if (File.Exists(dbPath))
            File.Delete(dbPath);
        using var store = OpenStore(dbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, CancellationToken.None);
        var snapshotId = store.GetSelectedLatestSnapshotId(Workspace)
                         ?? throw new InvalidOperationException("No snapshot after full index.");
        return (snapshotId, sink);
    }

    private async Task<ObservedRun> RunObservedAsync(
        string strategy = "incremental",
        bool force = false,
        Func<IOutputSink, WriteObserver, IOutputSink>? wrapSink = null,
        Action<SqliteConnection>? beforeAttach = null,
        bool throwOnFailure = true)
    {
        using var store = OpenStore(DbPath);
        var connection = WriteObserver.GetStoreConnection(store);
        beforeAttach?.Invoke(connection);
        using var observer = WriteObserver.Attach(store);
        observer.VerifySameConnection(store);
        var sink = new CapturingOutputSink();
        var actualSink = wrapSink?.Invoke(sink, observer) ?? sink;
        Exception? failure = null;
        try
        {
            await IndexRunner.RunAsync(store, SolutionPath, [], strategy, false, actualSink, false, force, CancellationToken.None);
        }
        catch (Exception ex)
        {
            failure = ex;
            if (throwOnFailure)
                throw;
        }
        observer.VerifySameConnection(store);
        var snapshotId = store.GetSelectedLatestSnapshotId(Workspace) ?? store.GetLatestSnapshotId();
        var snapshots = ReadSnapshots(connection);
        var finalCounts = observer.ReadFinalCounts();
        return new ObservedRun
        {
            SnapshotId = snapshotId,
            Failure = failure,
            Sink = sink,
            Events = [.. observer.Events],
            Statements = [.. observer.Statements],
            Transactions = [.. observer.Transactions],
            Markers = [.. observer.Markers],
            Snapshots = snapshots,
            FinalCounts = finalCounts
        };
    }

    private static List<ObservedSnapshotRow> ReadSnapshots(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT snapshot_id, status, failure_reason_code, build_strategy
            FROM snapshots ORDER BY built_at_utc;
            """;
        var rows = new List<ObservedSnapshotRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new ObservedSnapshotRow(
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    private static List<WriteEvent> DestinationEvents(IEnumerable<WriteEvent> events, string snapshotId) =>
        [.. events.Where(evt => WriteObserver.SnapshotOf(evt) == snapshotId)];

    private static string StripSnapshot(string key)
    {
        var parts = WriteObserver.SplitKey(key);
        return WriteObserver.JoinKey(parts.Skip(1).ToArray());
    }

    private static string EdgeNormalized(string key) => StripSnapshot(key);

    private static string SiteNormalized(string key) => StripSnapshot(key);

    private static Dictionary<string, int> CountByKey(IEnumerable<string> keys)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in keys)
            counts[key] = counts.GetValueOrDefault(key) + 1;
        return counts;
    }

    private static void AssertEdgeAndSiteInsertEquality(
        IReadOnlyList<WriteEvent> destinationEvents,
        SqliteIndexStore oracleStore,
        string oracleSnapshotId)
    {
        var expectedEdges = Step3ScaleFixture.EdgeKeysInSnapshot(oracleStore, oracleSnapshotId)
            .Select(EdgeNormalized).ToHashSet(StringComparer.Ordinal);
        var observedEdgeInserts = destinationEvents
            .Where(evt => evt.Table == "edges" && evt.Operation == "INSERT" && !evt.IsFts)
            .Select(evt => EdgeNormalized(WriteObserver.PrimaryKey(evt)))
            .ToList();
        var edgeCounts = CountByKey(observedEdgeInserts);
        Assert.True(edgeCounts.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expectedEdges),
            $"Edge insert keys differ from the final oracle. Missing: [{string.Join(", ", expectedEdges.Except(edgeCounts.Keys).Take(10))}] Extra: [{string.Join(", ", edgeCounts.Keys.Except(expectedEdges).Take(10))}]");
        Assert.All(edgeCounts, pair =>
            Assert.True(pair.Value == 1, $"Edge key inserted {pair.Value} times: {pair.Key}"));

        var expectedSites = Step3ScaleFixture.SiteKeysInSnapshot(oracleStore, oracleSnapshotId)
            .Select(SiteNormalized).ToHashSet(StringComparer.Ordinal);
        var observedSiteInserts = destinationEvents
            .Where(evt => evt.Table == "edge_sites" && evt.Operation == "INSERT" && !evt.IsFts)
            .Select(evt => SiteNormalized(WriteObserver.PrimaryKey(evt)))
            .ToList();
        var siteCounts = CountByKey(observedSiteInserts);
        Assert.True(siteCounts.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expectedSites),
            $"Site insert keys differ from the final oracle. Missing: [{string.Join(", ", expectedSites.Except(siteCounts.Keys).Take(10))}] Extra: [{string.Join(", ", siteCounts.Keys.Except(expectedSites).Take(10))}]");
        Assert.All(siteCounts, pair =>
            Assert.True(pair.Value == 1, $"Site key inserted {pair.Value} times: {pair.Key}"));
    }

    [Fact]
    public async Task WriteObserverAccountsForAllTables()
    {
        using (var seed = OpenStore(DbPath))
        {
            seed.SaveWorkspace("w1", TestDir, SolutionPath);
            seed.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = "s1",
                WorkspaceId = "w1",
                GitRoot = TestDir,
                SolutionPath = SolutionPath,
                CreatedAtUtc = DateTime.UtcNow
            });
            using var connection = WriteObserver.GetStoreConnection(seed);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO snapshot_timings (snapshot_id, step_name, elapsed_ms, created_at_utc)
                VALUES ('s1', 'seed', 1, '2026-01-01T00:00:00.0000000Z');
                INSERT INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind) VALUES ('s1', 'src', 'tgt', 'Calls');
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column, extractor_version, is_cross_generated)
                SELECT edge_id, 'compiler_proved', 'src/Test.cs', 1, 1, 1, 10, '1.0.0', 0 FROM edges WHERE snapshot_id = 's1';
                """;
            command.ExecuteNonQuery();
        }

        using var store = OpenStore(DbPath);
        using var observer = WriteObserver.Attach(store);
        var connection2 = observer.Connection;
        using (var insert = connection2.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO snapshot_timings (snapshot_id, step_name, elapsed_ms, created_at_utc)
                VALUES ('s1', 'inserted', 5, '2026-01-01T00:00:00.0000000Z');
                """;
            insert.ExecuteNonQuery();
        }
        using (var update = connection2.CreateCommand())
        {
            update.CommandText = "UPDATE snapshot_timings SET elapsed_ms = 9 WHERE step_name = 'inserted';";
            update.ExecuteNonQuery();
        }
        using (var delete = connection2.CreateCommand())
        {
            delete.CommandText = "DELETE FROM snapshot_timings WHERE step_name = 'inserted';";
            delete.ExecuteNonQuery();
        }
        using (var cascade = connection2.CreateCommand())
        {
            cascade.CommandText = "DELETE FROM edges WHERE snapshot_id = 's1';";
            cascade.ExecuteNonQuery();
        }
        using (var fts = connection2.CreateCommand())
        {
            fts.CommandText = """
                INSERT INTO source_fts (document_path, content, snapshot_id, document_version_id)
                VALUES ('src/Test.cs', 'hello world', 's1', 'dv1');
                INSERT INTO symbol_fts (simple_name, name_tokens, container_tokens, fqn, doc_comment_id, kind, kind_rank, is_test, symbol_id, snapshot_id)
                VALUES ('Test', 'Test', 'Ns', 'global::Ns.Test', 'T:Ns.Test', 'NamedType', 0, 0, 'T:Ns.Test|asm', 's1');
                DELETE FROM source_fts WHERE snapshot_id = 's1' AND document_path = 'src/Test.cs';
                DELETE FROM symbol_fts WHERE snapshot_id = 's1' AND symbol_id = 'T:Ns.Test|asm';
                """;
            fts.ExecuteNonQuery();
        }
        using (var rollback = connection2.CreateCommand())
        {
            rollback.CommandText = """
                BEGIN;
                INSERT INTO snapshot_metrics (snapshot_id, metric_name, value) VALUES ('s1', 'rolled_back_metric', 1);
                ROLLBACK;
                """;
            rollback.ExecuteNonQuery();
        }

        Assert.Contains(observer.Events, evt => evt.Table == "snapshot_timings" && evt.Operation == "INSERT");
        Assert.Contains(observer.Events, evt => evt.Table == "snapshot_timings" && evt.Operation == "UPDATE"
            && evt.OldKey != null && evt.NewKey != null);
        Assert.Contains(observer.Events, evt => evt.Table == "snapshot_timings" && evt.Operation == "DELETE");
        var siteDelete = Assert.Single(observer.Events, evt => evt.Table == "edge_sites" && evt.Operation == "DELETE");
        Assert.NotNull(siteDelete.ParentEdgeKey);
        Assert.StartsWith("s1" + WriteObserver.KeySeparator, siteDelete.ParentEdgeKey!, StringComparison.Ordinal);
        Assert.Contains(observer.Events, evt => evt.IsFtsContent && evt.Table == "source_fts" && evt.Operation == "INSERT");
        Assert.Contains(observer.Events, evt => evt.IsFtsContent && evt.Table == "source_fts" && evt.Operation == "DELETE");
        Assert.Contains(observer.Events, evt => evt.IsFtsContent && evt.Table == "symbol_fts" && evt.Operation == "INSERT");
        Assert.Contains(observer.Events, evt => evt.IsFtsContent && evt.Table == "symbol_fts" && evt.Operation == "DELETE");
        Assert.Contains(observer.Events, evt => evt.IsMaintenance);
        var rollbackEvent = Assert.Single(observer.Events, evt => evt.Table == "snapshot_metrics");
        var rollbackTx = Assert.Single(observer.Transactions, tx => tx.Id == rollbackEvent.TransactionId);
        Assert.True(rollbackTx.RolledBack, "The snapshot_metrics insert must belong to the rolled back transaction.");
        Assert.False(rollbackTx.Committed);
        var after = WriteObserver.ReadCountsWithSeparateReader(DbPath);
        Assert.Equal(0L, after["snapshot_metrics"]);
        Assert.True(observer.BeforeCounts.ContainsKey("snapshots"));
        Assert.True(observer.BeforeCounts.ContainsKey("source_fts"));
        Assert.True(observer.BeforeCounts.ContainsKey("symbol_fts"));
        Assert.True(observer.BeforeCounts.ContainsKey("snapshot_timings"));
        Assert.True(after.ContainsKey("snapshots"));
        Assert.True(after.ContainsKey("snapshot_excluded_symbols"));
    }

    [Fact]
    public async Task ScaleFixtureHasRequiredFactsAndDerivedAffectedProjects()
    {
        Step3ScaleFixture.Create(this);
        var (snapshotA, sinkA) = await RunFullAtAsync(DbPath);
        var dropsA = Step3ScaleFixture.ParseDropSummary(sinkA.Output.ToString());
        Assert.True(dropsA["external"] > 0, "fixture must emit external drops");
        Assert.True(dropsA["compiler_synthesized"] > 0, $"fixture must emit compiler-synthesized drops: {sinkA.Output}");
        Assert.True(dropsA["excluded_document"] > 0, "fixture must emit excluded-document drops");

        using var store = OpenStore(DbPath);
        var affected = Step3ScaleFixture.DeriveDependentProjects(store, snapshotA, Step3ScaleFixture.Library);
        Assert.Equal(["AppA", "AppB", "Lib"], affected.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Step3ScaleFixture.Side, affected);

        var symbolIds = store.GetSymbolIdsInSnapshot(snapshotA);
        Assert.Contains(symbolIds, id => store.GetSymbolInfo(id, snapshotA) is { IsPartial: true });
        Assert.Contains(symbolIds, id => id.Contains("ToRemove", StringComparison.Ordinal));
        Assert.NotEmpty(store.GetDiagnostics(snapshotA, Step3ScaleFixture.AppA));
        Assert.NotEmpty(store.GetDiagnostics(snapshotA, Step3ScaleFixture.Side));
        var binding = store.GetBindingIncompleteness(snapshotA);
        Assert.Contains(binding, row => row.Reason == BindingIncompletenessReason.ExcludedDocument);
        Assert.Contains(binding, row => row.Reason == BindingIncompletenessReason.FilteredExternal);
        Assert.Contains(store.GetAnnotations(snapshotA), a => a is { Kind: "serialization_contract", Value: "included" });
        Assert.NotEmpty(store.SearchSource("SideModel", snapshotA, 10));
        Assert.NotEmpty(store.SearchSymbolsPage("Api", snapshotA, 10, false, null, null).Items);

        var connection = WriteObserver.GetStoreConnection(store);
        Assert.True(Count(connection, "SELECT COUNT(*) FROM symbol_target_frameworks WHERE snapshot_id = @snapshotId;", snapshotA) > 0);
        Assert.True(Count(connection, "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @snapshotId;", snapshotA) > 0);
        Assert.True(Count(connection, "SELECT COUNT(*) FROM source_fts WHERE snapshot_id = @snapshotId;", snapshotA) > 0);
        Assert.True(Count(connection, "SELECT COUNT(*) FROM symbol_fts WHERE snapshot_id = @snapshotId;", snapshotA) > 0);

        var versionsA = store.GetDocumentVersionIdsByPath(snapshotA);
        Step3ScaleFixture.EditV2(this);
        var (snapshotC, _) = await RunFullAtAsync(CleanDbPath);
        using var clean = OpenStore(CleanDbPath);
        var versionsC = clean.GetDocumentVersionIdsByPath(snapshotC);
        Assert.Equal(versionsA[Step3ScaleFixture.StableAPath], versionsC[Step3ScaleFixture.StableAPath]);
        Assert.Equal(versionsA[Step3ScaleFixture.StableBPath], versionsC[Step3ScaleFixture.StableBPath]);
        Assert.Equal(versionsA[Step3ScaleFixture.SideModelPath], versionsC[Step3ScaleFixture.SideModelPath]);
        Assert.NotEqual(versionsA[Step3ScaleFixture.LibApiPath], versionsC[Step3ScaleFixture.LibApiPath]);
        Assert.DoesNotContain(clean.GetSymbolIdsInSnapshot(snapshotC), id => id.Contains("ToRemove", StringComparison.Ordinal));
        Assert.Contains(clean.GetEdges(snapshotC), edge => edge.SourceSymbolId.StartsWith("route://", StringComparison.Ordinal));
    }

    private static long Count(SqliteConnection connection, string sql, string snapshotId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task NoRetiredCopiesAnywhere()
    {
        Step3ScaleFixture.Create(this);
        var (snapshotA, _) = await RunFullAtAsync(DbPath);
        List<string> stableDecl;
        List<string> stableSites;
        List<string> stableSymbolFts;
        List<string> staleSourceFts;
        List<string> retainedSideDecl;
        using (var store = OpenStore(DbPath))
        {
            stableDecl = Step3ScaleFixture.DeclarationLinkKeysForPath(store, snapshotA, Step3ScaleFixture.StableAPath);
            stableSites = [.. Step3ScaleFixture.SiteKeysInSnapshot(store, snapshotA)
                .Where(key => WriteObserver.SplitKey(key)[5] == Step3ScaleFixture.StableAPath)];
            stableSymbolFts = Step3ScaleFixture.SymbolFtsKeysForPath(store, snapshotA, Step3ScaleFixture.StableAPath);
            staleSourceFts = Step3ScaleFixture.SourceFtsKeyForPath(store, snapshotA, Step3ScaleFixture.LibApiPath);
            retainedSideDecl = Step3ScaleFixture.DeclarationLinkKeysForPath(store, snapshotA, Step3ScaleFixture.SideModelPath);
        }
        Assert.NotEmpty(stableDecl);
        Assert.NotEmpty(stableSites);
        Assert.NotEmpty(stableSymbolFts);
        Assert.NotEmpty(staleSourceFts);
        Assert.NotEmpty(retainedSideDecl);

        Step3ScaleFixture.EditV2(this);
        var run = await RunObservedAsync();
        var newSnapshot = run.SnapshotId!;
        Assert.NotEqual(snapshotA, newSnapshot);
        var destination = DestinationEvents(run.Events, newSnapshot);

        var violations = new List<string>();
        foreach (var table in WriteObserver.ObservedTableNames)
        {
            var inserted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var evt in destination
                         .Where(evt => evt.Table == table && !evt.IsMaintenance)
                         .OrderBy(evt => evt.Sequence))
            {
                var key = WriteObserver.PrimaryKey(evt);
                if (string.IsNullOrEmpty(key))
                    continue;
                if (evt.Operation == "INSERT")
                    inserted.Add(key);
                else if (evt.Operation == "DELETE" && inserted.Contains(key))
                    violations.Add($"{table}: inserted then deleted {DescribeKey(key)}");
            }
        }
        var handList = $"unchanged declaration link [{string.Join(", ", stableDecl)}], unchanged sites [{string.Join(", ", stableSites.Take(5))}], unchanged symbol FTS [{string.Join(", ", stableSymbolFts.Take(5))}], changed source FTS [{string.Join(", ", staleSourceFts)}], retained Side declaration [{string.Join(", ", retainedSideDecl)}]";
        Assert.True(violations.Count == 0,
            $"No copied key may be deleted later. Violations ({violations.Count}): {string.Join(" | ", violations.Take(20))}. Hand-listed keys: {handList}");
    }

    private static string DescribeKey(string key)
    {
        var parts = WriteObserver.SplitKey(key);
        return parts.Length <= 4
            ? key.Replace(WriteObserver.KeySeparator.ToString(), "/", StringComparison.Ordinal)
            : string.Join("/", parts.Take(4)).Replace(WriteObserver.KeySeparator.ToString(), "/", StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreparationHasOneCommit()
    {
        Step3ScaleFixture.Create(this);
        var (snapshotA, _) = await RunFullAtAsync(DbPath);
        Step3ScaleFixture.EditV2(this);
        var run = await RunObservedAsync(wrapSink: (inner, observer) => new MarkerSink(inner, observer));
        Assert.NotEqual(snapshotA, run.SnapshotId);
        var start = Assert.Single(run.Markers, marker => marker.Name == "preparation_start");
        var end = Assert.Single(run.Markers, marker => marker.Name == "preparation_end");
        var slice = run.Statements.Where(s => s.Index >= start.StatementCount && s.Index < end.StatementCount).ToList();
        Assert.NotEmpty(slice);
        Assert.Contains(slice, s => WriteObserver.IsCopySql(s.Sql));

        var involved = run.Transactions
            .Where(tx => tx.BeginStatement < end.StatementCount && (tx.EndStatement ?? int.MaxValue) >= start.StatementCount)
            .ToList();
        var writeOutside = slice.Where(s => s.Kind == "write" && s.TransactionId == 0).ToList();
        var boundaries = slice.Where(s => s.Kind is "begin" or "commit" or "rollback").ToList();
        Assert.True(involved.Count == 1 && involved[0].Committed && writeOutside.Count == 0,
            $"Preparation must use one committed transaction. Transactions overlapping preparation: [{string.Join(", ", involved.Select(tx => $"{tx.Id}:{tx.BeginStatement}-{tx.EndStatement}:{tx.Committed}"))}]; write statements outside a transaction: {writeOutside.Count}; boundaries in slice: [{string.Join(", ", boundaries.Select(s => $"{s.Kind}@{s.Index}"))}]");
        var tx = involved[0];
        var extendedStart = Math.Min(start.StatementCount, tx.BeginStatement);
        var extendedEnd = Math.Max(end.StatementCount - 1, tx.EndStatement ?? end.StatementCount - 1);
        var extended = run.Statements.Where(s => s.Index >= extendedStart && s.Index <= extendedEnd).ToList();
        Assert.Equal(1, extended.Count(s => s.Kind == "begin"));
        Assert.Equal(1, extended.Count(s => s.Kind == "commit"));
        Assert.DoesNotContain(extended, s => s.Kind == "rollback");
        Assert.All(extended.Where(s => s.Kind == "write"), s => Assert.Equal(tx.Id, s.TransactionId));
    }

    [Fact]
    public async Task LateCopyFailureRollsBack()
    {
        Step3ScaleFixture.Create(this);
        var (snapshotA, _) = await RunFullAtAsync(DbPath);
        Step3ScaleFixture.EditV2(this);
        string failedId;
        Exception? failure;
        CapturingOutputSink sink;
        List<WriteEvent> events;
        List<ObservedTransaction> transactions;
        using (var store = OpenStore(DbPath))
        {
            var connection = WriteObserver.GetStoreConnection(store);
            using (var trigger = connection.CreateCommand())
            {
                trigger.CommandText = """
                    CREATE TEMP TRIGGER "__fail_late_fts_copy" AFTER INSERT ON "source_fts_content"
                    BEGIN
                        SELECT RAISE(ABORT, 'injected late FTS copy failure');
                    END;
                    """;
                trigger.ExecuteNonQuery();
            }
            using var observer = WriteObserver.Attach(store);
            observer.VerifySameConnection(store);
            sink = new CapturingOutputSink();
            failure = null;
            try
            {
                await IndexRunner.RunAsync(store, SolutionPath, [], "incremental", false, sink, false, false, CancellationToken.None);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            events = [.. observer.Events];
            transactions = [.. observer.Transactions];
            var snapshots = ReadSnapshots(connection);
            failedId = snapshots.Single(s => s.SnapshotId != snapshotA).SnapshotId;
        }

        var sqliteFailure = Assert.IsType<SqliteException>(failure);
        Assert.Equal(19, sqliteFailure.SqliteErrorCode);
        Assert.DoesNotContain("Index complete", sink.Stdout, StringComparison.Ordinal);

        using var reader = TestDatabase.Open(DbPath);
        using (var check = reader.CreateCommand())
        {
            check.CommandText = "SELECT status, failure_reason_code FROM snapshots WHERE snapshot_id = @id;";
            check.Parameters.AddWithValue("@id", failedId);
            using var row = check.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal(SnapshotStatusValues.Failed, row.GetString(0));
            Assert.Equal("incremental_index_failure", row.GetString(1));
        }
        foreach (var table in new[] { "edges", "diagnostics", "annotations", "binding_incompleteness", "snapshot_graph_nodes", "source_fts", "symbol_fts" })
        {
            using var command = reader.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE snapshot_id = @id;";
            command.Parameters.AddWithValue("@id", failedId);
            Assert.Equal(0L, Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
        using (var sites = reader.CreateCommand())
        {
            sites.CommandText = """
                SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                WHERE e.snapshot_id = @id;
                """;
            sites.Parameters.AddWithValue("@id", failedId);
            Assert.Equal(0L, Convert.ToInt64(sites.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
        using (var sideSymbol = reader.CreateCommand())
        {
            sideSymbol.CommandText = "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @id AND symbol_id LIKE '%SideModel%';";
            sideSymbol.Parameters.AddWithValue("@id", failedId);
            Assert.Equal(0L, Convert.ToInt64(sideSymbol.ExecuteScalar(), CultureInfo.InvariantCulture));
        }

        using var afterStore = new SqliteIndexStore(DbPath);
        afterStore.OpenReadOnly();
        var selected = afterStore.LoadSelectedLatestSnapshot();
        Assert.NotNull(selected);
        Assert.Equal(snapshotA, selected!.SnapshotId);
        Assert.True(afterStore.IsSnapshotReadable(snapshotA, out _));
        Assert.False(afterStore.IsSnapshotReadable(failedId, out _));
        Assert.Contains("SideModel", afterStore.GetSource(Step3ScaleFixture.SideModelPath, snapshotA), StringComparison.Ordinal);
        Assert.NotEmpty(afterStore.SearchSource("SideModel", snapshotA, 5));
        Assert.Equal("incremental_index_failure", afterStore.GetLatestSnapshotFailure()?.ReasonCode);

        Assert.NotEmpty(events);
        Assert.All(events.Where(evt => WriteObserver.SnapshotOf(evt) == failedId && evt.TransactionId != 0),
            evt => Assert.Contains(transactions, tx => tx.Id == evt.TransactionId));
    }

    [Fact]
    public async Task NoOrphanInsertAcrossProjects()
    {
        Step3ScaleFixture.Create(this);
        var (snapshotA, sinkA) = await RunFullAtAsync(DbPath);
        var dropsA = Step3ScaleFixture.ParseDropSummary(sinkA.Output.ToString());
        Assert.True(dropsA["external"] > 0 && dropsA["compiler_synthesized"] > 0 && dropsA["excluded_document"] > 0);
        using (var storeA = OpenStore(DbPath))
        {
            var affected = Step3ScaleFixture.DeriveDependentProjects(storeA, snapshotA, Step3ScaleFixture.Library);
            Assert.Equal(["AppA", "AppB", "Lib"], affected.Order(StringComparer.Ordinal));
        }

        Step3ScaleFixture.EditV2(this);
        var run = await RunObservedAsync();
        var newSnapshot = run.SnapshotId!;
        Assert.NotEqual(snapshotA, newSnapshot);
        var drops = Step3ScaleFixture.ParseDropSummary(run.Sink.Output.ToString());
        Assert.True(drops["external"] > 0 && drops["compiler_synthesized"] > 0 && drops["excluded_document"] > 0,
            $"incremental run must have a real rejected set: {run.Sink.Output}");

        var (snapshotC, _) = await RunFullAtAsync(CleanDbPath);
        using var clean = OpenStore(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, newSnapshot, CleanDbPath, snapshotC);
        var destination = DestinationEvents(run.Events, newSnapshot) ?? [];
        var destinationList = destination.ToList();
        AssertEdgeAndSiteInsertEquality(destinationList, clean, snapshotC);

        var validIds = new HashSet<string>(StringComparer.Ordinal);
        var connection = WriteObserver.GetStoreConnection(clean);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @s UNION SELECT node_id FROM snapshot_graph_nodes WHERE snapshot_id = @s;";
            command.Parameters.AddWithValue("@s", snapshotC);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                validIds.Add(reader.GetString(0));
        }
        var rejectedInserts = destinationList
            .Where(evt => evt.Table == "edges" && evt.Operation == "INSERT" && !evt.IsFts)
            .Where(evt =>
            {
                var parts = WriteObserver.SplitKey(WriteObserver.PrimaryKey(evt));
                return parts.Length >= 4 && (!validIds.Contains(parts[1]) || !validIds.Contains(parts[2]));
            })
            .Select(evt => WriteObserver.PrimaryKey(evt))
            .ToList();
        Assert.True(rejectedInserts.Count == 0,
            $"Rejected keys must never be inserted; found {rejectedInserts.Count}: {string.Join(" | ", rejectedInserts.Take(10))}");

        var deletes = destinationList.Where(evt => evt.Table is "edges" or "edge_sites" && evt.Operation == "DELETE").ToList();
        Assert.True(deletes.Count == 0,
            $"Destination edges and sites must not be deleted; found {deletes.Count}: {string.Join(" | ", deletes.Select(evt => evt.Table + ":" + WriteObserver.PrimaryKey(evt)).Take(10))}");
    }

    [Fact]
    public async Task OneReplacementWrite()
    {
        Step3ScaleFixture.Create(this, includeQuiet: true);
        var (snapshotA, _) = await RunFullAtAsync(DbPath);
        using (var storeA = OpenStore(DbPath))
        {
            var affected = Step3ScaleFixture.DeriveDependentProjects(storeA, snapshotA, Step3ScaleFixture.Library);
            Assert.Equal(["AppA", "AppB", "Lib", "Quiet"],
                affected.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(Step3ScaleFixture.Side, affected);
        }

        Step3ScaleFixture.EditV2(this);
        var run = await RunObservedAsync();
        var newSnapshot = run.SnapshotId!;
        Assert.NotEqual(snapshotA, newSnapshot);
        var destination = DestinationEvents(run.Events, newSnapshot).ToList();
        var replacementTransactions = destination
            .Where(evt => evt.Table == "edges" && evt.Operation == "INSERT" && !evt.IsFts && !WriteObserver.IsCopySql(evt.Sql))
            .Select(evt => evt.TransactionId)
            .Where(id => id != 0)
            .Distinct()
            .ToList();
        Assert.True(replacementTransactions.Count == 1,
            $"Expected one replacement write transaction, saw {replacementTransactions.Count}: [{string.Join(", ", replacementTransactions)}]");
        var replacementTxId = replacementTransactions[0];
        var replacementTx = Assert.Single(run.Transactions, tx => tx.Id == replacementTxId);
        Assert.True(replacementTx.Committed && !replacementTx.RolledBack);

        var carryEdges = destination
            .Where(evt => evt.Table == "edges" && evt.Operation == "INSERT" && !evt.IsFts && WriteObserver.IsCopySql(evt.Sql))
            .ToList();
        Assert.NotEmpty(carryEdges);
        Assert.DoesNotContain(carryEdges, evt => evt.TransactionId == replacementTxId);

        var lastDeclaration = run.Statements
            .Where(s => s.Kind == "write" && (s.Sql.Contains("INTO snapshot_declarations", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO declarations", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO snapshot_symbols", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO symbols", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO symbol_target_frameworks", StringComparison.Ordinal)))
            .Select(s => s.Index)
            .DefaultIfEmpty(-1)
            .Max();
        var lastExcluded = run.Statements
            .Where(s => s.Kind == "write" && s.Sql.Contains("snapshot_excluded_symbols", StringComparison.Ordinal))
            .Select(s => s.Index)
            .DefaultIfEmpty(-1)
            .Max();
        Assert.True(replacementTx.BeginStatement > lastDeclaration,
            $"Replacement write transaction began at {replacementTx.BeginStatement}, before the last declaration write at {lastDeclaration}");
        Assert.True(replacementTx.BeginStatement > lastExcluded,
            $"Replacement write transaction began at {replacementTx.BeginStatement}, before the last exclusion write at {lastExcluded}");

        var (snapshotC, _) = await RunFullAtAsync(CleanDbPath);
        using var clean = OpenStore(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, newSnapshot, CleanDbPath, snapshotC);
        AssertEdgeAndSiteInsertEquality(destination, clean, snapshotC);

        using var storeB = OpenStore(DbPath);
        var edgesA = Step3ScaleFixture.EdgeKeysInSnapshot(storeB, snapshotA).Select(EdgeNormalized).ToHashSet(StringComparer.Ordinal);
        var edgesB = storeB.GetEdges(newSnapshot).Select(edge => WriteObserver.JoinKey(edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToHashSet(StringComparer.Ordinal);
        var newEdges = edgesB.Except(edgesA).ToList();
        Assert.Contains(newEdges, key => WriteObserver.SplitKey(key)[0].Contains("|" + Step3ScaleFixture.AppA, StringComparison.Ordinal));
        Assert.Contains(newEdges, key => WriteObserver.SplitKey(key)[0].Contains("|" + Step3ScaleFixture.AppB, StringComparison.Ordinal));
        Assert.DoesNotContain(newEdges, key => WriteObserver.SplitKey(key)[0].Contains("|" + Step3ScaleFixture.Quiet, StringComparison.Ordinal));
        Assert.DoesNotContain(edgesB, key => key.Contains("|" + Step3ScaleFixture.Quiet, StringComparison.Ordinal));
    }
    private static EdgeRecord SyntheticSiteEdge(string source, string target, string kind, string provenance,
        string? docPath, int? line, string version = "1.0.0", bool crossGenerated = false)
    {
        return new EdgeRecord
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = provenance,
            ExtractorVersion = version,
            IsCrossGenerated = crossGenerated,
            SourceDocumentPath = docPath,
            SourceStartLine = line,
            SourceStartColumn = line is null ? null : 0,
            SourceEndLine = line,
            SourceEndColumn = line is null ? null : 5
        };
    }

    private SyntheticRun RunSyntheticSnapshot(
        string[] paths,
        string[] oldDeclaredSymbols,
        string[] finalDeclaredSymbols,
        string declarationPath,
        string[] scopePaths,
        EdgeRecord[] replacementEdges,
        Action<SqliteIndexStore>? seedOld = null,
        Action<SqliteIndexStore>? afterPrep = null,
        IReadOnlySet<string>? excludedSymbolIds = null,
        string[]? affectedProjects = null,
        string[]? changedPaths = null,
        string? dbPath = null,
        string oldSnapshotId = "s1",
        string newSnapshotId = "s2",
        CancellationToken cancellationToken = default)
    {
        var path = dbPath ?? DbPath;
        if (File.Exists(path))
            TestDatabase.Delete(path);
        using var store = OpenStore(path);
        const string workspaceId = "w-syn";
        store.SaveWorkspace(workspaceId, TestDir, SolutionPath);
        var docPaths = paths.Concat([declarationPath]).Distinct(StringComparer.Ordinal).ToList();
        var docs = docPaths.Select(docPath => new DocumentVersion(Encoding.UTF8.GetBytes("namespace Synthetic; class C {}\n"))
        {
            DocumentId = docPath,
            FilePath = docPath,
            ContentHash = "hash-" + docPath,
            Encoding = "utf-8",
            LineStarts = "[0]",
            IsGenerated = false,
            Origin = DocumentOrigins.Source
        }).ToList();
        foreach (var snapshotId in new[] { oldSnapshotId, newSnapshotId })
        {
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshotId,
                WorkspaceId = workspaceId,
                GitRoot = TestDir,
                SolutionPath = SolutionPath,
                CreatedAtUtc = DateTime.UtcNow,
                Documents = docs
            });
        }

        var versionByPath = docs.ToDictionary(d => d.FilePath, d => d.DocumentId + ":" + d.ContentHash, StringComparer.Ordinal);
        var declarationVersion = versionByPath[declarationPath];
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            var allSymbols = oldDeclaredSymbols.Concat(finalDeclaredSymbols).Distinct(StringComparer.Ordinal).ToList();
            foreach (var symbol in allSymbols)
            {
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT OR IGNORE INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES (@id, @id, 'Asm', 'Type');
                    INSERT OR IGNORE INTO declarations (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end, body_start, body_end, name_start, name_end, is_partial)
                    VALUES (@id, @dv, 0, 1, 0, 1, 0, 1, 0, 1, 0);
                    """;
                command.Parameters.AddWithValue("@id", symbol);
                command.Parameters.AddWithValue("@dv", declarationVersion);
                command.ExecuteNonQuery();
            }

            foreach (var snapshotId in new[] { oldSnapshotId, newSnapshotId })
            {
                var declared = snapshotId == oldSnapshotId ? oldDeclaredSymbols : finalDeclaredSymbols;
                foreach (var symbol in declared.Distinct(StringComparer.Ordinal))
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json) VALUES (@snap, @id, @id, @id, NULL);
                        INSERT OR IGNORE INTO snapshot_declarations (snapshot_id, declaration_id)
                        SELECT @snap, declaration_id FROM declarations
                        WHERE symbol_id = @id AND document_version_id = @dv AND full_start = 0 AND full_end = 1;
                        """;
                    command.Parameters.AddWithValue("@snap", snapshotId);
                    command.Parameters.AddWithValue("@id", symbol);
                    command.Parameters.AddWithValue("@dv", declarationVersion);
                    command.ExecuteNonQuery();
                }
            }
        }

        seedOld?.Invoke(store);
        using var observer = WriteObserver.Attach(store);
        var affected = affectedProjects ?? [];
        var changed = changedPaths ?? [];
        var prepared = store.PrepareIncrementalSnapshot(
            oldSnapshotId,
            newSnapshotId,
            affected,
            scopePaths,
            changed,
            replacementEdges,
            excludedSymbolIds ?? new HashSet<string>(),
            copySearchIndex: true,
            cancellationToken);
        store.SaveFilteredEdges(newSnapshotId, prepared.ReplacementBatch);
        afterPrep?.Invoke(store);
        return new SyntheticRun(
            [.. observer.Events],
            [.. observer.Statements],
            [.. observer.Transactions],
            prepared,
            oldSnapshotId,
            newSnapshotId);
    }

    private static List<string> RawSites(SqliteIndexStore store, string snapshotId, string source, string target, string kind)
    {
        using var connection = TestDatabase.OpenReadOnly(store.DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT es.provenance || '|' || es.document_path || '|' || es.start_line || '|' || es.extractor_version || '|' || es.is_cross_generated
            FROM edge_sites es
            JOIN edges e ON e.edge_id = es.edge_id
            WHERE e.snapshot_id = @snapshotId AND e.source_symbol_id = @source
              AND e.target_symbol_id = @target AND e.kind = @kind
            ORDER BY es.provenance, es.document_path, es.start_line;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@source", source);
        command.Parameters.AddWithValue("@target", target);
        command.Parameters.AddWithValue("@kind", kind);
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    private static List<string> RawDiagnostics(SqliteIndexStore store, string snapshotId, string projectName)
    {
        return [.. store.GetDiagnostics(snapshotId, projectName).Select(d => d.Id + ":" + d.Message)];
    }

    [Fact]
    public void TwoSitesOneReplacement()
    {
        var run = RunSyntheticSnapshot(
            ["a.cs", "b.cs", "c.cs", "z.cs", "x.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "x.cs",
            ["a.cs"],
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 5, "a-2")
            ],
            seedOld: store => store.SaveEdges("s1",
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, "a-1"),
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "b.cs", 2, "b-1", true)
            ]));
        using var store = OpenStore(DbPath);
        var edge = Assert.Single(store.GetEdges("s2"));
        Assert.Equal(Provenance.CompilerProved, edge.Provenance);
        Assert.Equal("a-2", edge.ExtractorVersion);
        Assert.Equal("a.cs", edge.SourceDocumentPath);
        Assert.Equal(5, edge.SourceStartLine);
        Assert.Equal(
            [
                "compiler_proved|a.cs|5|a-2|0",
                "framework_derived|b.cs|2|b-1|1"
            ],
            RawSites(store, "s2", "src", "tgt", "Calls"));
        Assert.Equal([("a.cs", 5, 0, 5, 5)],
            store.GetEdgeSites("s2", [("src", "tgt", "Calls")])[("src", "tgt", "Calls")]
                .Select(s => (s.DocumentPath, s.StartLine, s.StartColumn, s.EndLine, s.EndColumn)));
        Assert.Equal(2, RawSites(store, "s1", "src", "tgt", "Calls").Count);

        var reversed = RunSyntheticSnapshot(
            ["a.cs", "b.cs", "x.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "x.cs",
            ["a.cs"],
            [],
            seedOld: store => store.SaveEdges("s1",
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "b.cs", 2, "b-1", true),
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, "a-1")
            ]),
            dbPath: Path.Combine(TestDir, "reversed.db"));
        using (var reversedStore = OpenStore(Path.Combine(TestDir, "reversed.db")))
        {
            var reversedEdge = Assert.Single(reversedStore.GetEdges("s2"));
            Assert.Equal(Provenance.FrameworkDerived, reversedEdge.Provenance);
            Assert.Equal("b.cs", reversedEdge.SourceDocumentPath);
            Assert.Equal(2, reversedEdge.SourceStartLine);
            Assert.Equal("b-1", reversedEdge.ExtractorVersion);
            Assert.True(reversedEdge.IsCrossGenerated);
            Assert.Equal(["framework_derived|b.cs|2|b-1|1"], RawSites(reversedStore, "s2", "src", "tgt", "Calls"));
        }
    }

    [Fact]
    public void UnlocatedEvidenceMatrix()
    {
        foreach (var changedSource in new[] { false, true })
        foreach (var retainedSite in new[] { false, true })
        {
            var scope = retainedSite ? new[] { "a.cs" } : new[] { "a.cs", "b.cs" };
            if (changedSource)
                scope = scope.Append("x.cs").ToArray();
            var dbPath = Path.Combine(TestDir, $"unlocated-{changedSource}-{retainedSite}.db");
            RunSyntheticSnapshot(
                ["a.cs", "b.cs", "x.cs"],
                ["src", "tgt"],
                ["src", "tgt"],
                "x.cs",
                scope,
                [],
                seedOld: store =>
                {
                    store.SaveEdges("s1",
                    [
                        SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, null, null, "u-1")
                    ]);
                    if (retainedSite)
                        store.SaveEdges("s1",
                        [
                            SyntheticSiteEdge("src", "tgt", "Calls", Provenance.Convention, "b.cs", 2, "cv-1", true)
                        ]);
                },
                dbPath: dbPath);
            using var store = OpenStore(dbPath);
            var edges = store.GetEdges("s2");
            if (!changedSource)
            {
                var edge = Assert.Single(edges);
                Assert.Null(edge.SourceDocumentPath);
                Assert.Equal("u-1", edge.ExtractorVersion);
                Assert.Equal(retainedSite ? 1 : 0, RawSites(store, "s2", "src", "tgt", "Calls").Count);
            }
            else if (!retainedSite)
            {
                Assert.Empty(edges);
            }
            else
            {
                var edge = Assert.Single(edges);
                Assert.Equal("b.cs", edge.SourceDocumentPath);
                Assert.Equal(2, edge.SourceStartLine);
                Assert.Equal(Provenance.Convention, edge.Provenance);
                Assert.True(edge.IsCrossGenerated);
                Assert.Equal(["convention|b.cs|2|cv-1|1"], RawSites(store, "s2", "src", "tgt", "Calls"));
            }
        }
    }

    [Fact]
    public void CopyKeepsRelativeOrder()
    {
        var run = RunSyntheticSnapshot(
            ["skip-first.cs", "keep.cs", "last.cs", "affected.cs", "pkeep.cs", "decl.cs"],
            ["sFirst", "sKeep", "sLast"],
            ["sKeep"],
            "decl.cs",
            ["skip-first.cs", "decl.cs"],
            [],
            seedOld: store =>
            {
                store.SaveAnnotations("s1",
                [
                    new AnnotationRecord("sFirst", "note", "first", "skip-first.cs"),
                    new AnnotationRecord("sKeep", "note", "middle", "keep.cs"),
                    new AnnotationRecord("sLast", "note", "last", "last.cs")
                ]);
                store.SaveDiagnostics("s1",
                [
                    new DiagnosticRecord { ProjectName = "Affected", DocumentPath = "affected.cs", Severity = "Warning", Id = "A1", Message = "a1" },
                    new DiagnosticRecord { ProjectName = "Keep", DocumentPath = "pkeep.cs", Severity = "Warning", Id = "K1", Message = "k1" },
                    new DiagnosticRecord { ProjectName = "Keep", DocumentPath = "pkeep.cs", Severity = "Warning", Id = "K2", Message = "k2" }
                ]);
            },
            afterPrep: store =>
            {
                store.SaveDiagnostics("s2",
                [
                    new DiagnosticRecord { ProjectName = "Affected", DocumentPath = "affected.cs", Severity = "Warning", Id = "A2", Message = "a2" },
                    new DiagnosticRecord { ProjectName = "Affected", DocumentPath = "affected.cs", Severity = "Warning", Id = "A3", Message = "a3" }
                ]);
            },
            affectedProjects: ["Affected"]);
        using var store = OpenStore(DbPath);
        var annotations = store.GetAnnotations("s2");
        Assert.Contains(annotations, a => a.SymbolId == "sKeep" && a.Value == "middle");
        Assert.DoesNotContain(annotations, a => a.Value == "first");
        Assert.DoesNotContain(annotations, a => a.Value == "last");
        Assert.Equal(["K1:k1", "K2:k2"], RawDiagnostics(store, "s2", "Keep"));
        Assert.Equal(["A2:a2", "A3:a3"], RawDiagnostics(store, "s2", "Affected"));
        var ordered = new List<string>();
        AnnotationCursor? cursor = null;
        do
        {
            var page = store.GetAnnotationsPage("s2", null, null, null, 1, cursor);
            Assert.NotEmpty(page.Items);
            ordered.AddRange(page.Items.Select(a => $"{a.SymbolId}|{a.Kind}|{a.Value}"));
            cursor = page.NextCursor is null ? null : AnnotationCursor.TryDecode(page.NextCursor);
        } while (cursor != null);
        Assert.Equal(store.GetAnnotations("s2").Select(a => $"{a.SymbolId}|{a.Kind}|{a.Value}"), ordered);

        var workspaceIdOdd = store.SaveUserAnnotation("s2", "sKeep", "note", "workspace-note");
        Assert.Equal(1, workspaceIdOdd % 2);
        Assert.Contains(store.GetAnnotations("s2"), a => a.AnnotationId == workspaceIdOdd && a.Value == "workspace-note");
        Assert.Contains(store.GetAnnotations("s1"), a => a.Value == "middle");
        var extractorId = store.GetAnnotations("s2").Single(a => a.Value == "middle").AnnotationId;
        Assert.True(store.TryRetractAnnotation("s2", extractorId));
        Assert.Contains(store.GetAnnotations("s1"), a => a.Value == "middle");

        var skipDb = Path.Combine(TestDir, "copy-all-skipped.db");
        RunSyntheticSnapshot(
            ["skip-first.cs", "keep.cs", "last.cs", "decl.cs"],
            ["sFirst", "sKeep", "sLast"],
            [],
            "decl.cs",
            ["skip-first.cs", "keep.cs", "last.cs", "decl.cs"],
            [],
            seedOld: s => s.SaveAnnotations("s1",
            [
                new AnnotationRecord("sFirst", "note", "first", "skip-first.cs"),
                new AnnotationRecord("sKeep", "note", "middle", "keep.cs"),
                new AnnotationRecord("sLast", "note", "last", "last.cs")
            ]),
            dbPath: skipDb);
        using (var skipped = OpenStore(skipDb))
            Assert.Empty(skipped.GetAnnotations("s2"));
    }

    [Fact]
    public void PrunedEndpointsBeforeCopy()
    {
        foreach (var mode in new[] { "source", "target", "both", "duplicate" })
        {
            var dbPath = Path.Combine(TestDir, $"pruned-{mode}.db");
            EdgeRecord[] oldEdges;
            EdgeRecord[] replacement;
            const string src = "T:Ns.Src|Asm";
            const string tgt = "T:Ns.Tgt|Asm";
            const string gone = "T:Ns.Gone|Asm";
            oldEdges = mode switch
            {
                "source" => [SyntheticSiteEdge(gone, tgt, "Calls", Provenance.CompilerProved, "b.cs", 1)],
                "target" or "duplicate" => [SyntheticSiteEdge(src, gone, "Calls", Provenance.CompilerProved, "b.cs", 1)],
                _ => [SyntheticSiteEdge(gone, gone, "Calls", Provenance.CompilerProved, "b.cs", 1)]
            };
            replacement = mode == "duplicate"
                ? new[]
                {
                    SyntheticSiteEdge(src, gone, "Calls", Provenance.CompilerProved, "a.cs", 1),
                    SyntheticSiteEdge(src, gone, "Calls", Provenance.NameCandidate, "a.cs", 2)
                }
                : [];
            var run = RunSyntheticSnapshot(
                ["a.cs", "b.cs"],
                [src, tgt, gone],
                [src, tgt],
                "x.cs",
                ["a.cs", "x.cs"],
                replacement,
                seedOld: store => store.SaveEdges("s1", oldEdges),
                dbPath: dbPath);
            var rejectedInserts = run.Events
                .Where(e => WriteObserver.SnapshotOf(e) == "s2" && e.Table == "edges" && e.Operation == "INSERT")
                .Where(e => WriteObserver.PrimaryKey(e).Contains("\u001fgone\u001f", StringComparison.Ordinal))
                .ToList();
            Assert.Empty(rejectedInserts);
            using var store = OpenStore(dbPath);
            Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.Total);
            Assert.Equal(0, run.Prepared.ReplacementBatch.Dropped.External);
            Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.Other);
            Assert.Empty(store.GetEdges("s2"));
        }
    }

    [Fact]
    public void OneValidityDecision()
    {
        const string declaredA = "T:Ns.A|L";
        const string boundaryB = "T:Ns.B|L";
        var fullEdges = new[]
        {
            new EdgeRecord { SourceSymbolId = declaredA, TargetSymbolId = "T:Ns.B|L", Kind = "Calls", Provenance = Provenance.CompilerProved, ExtractorVersion = "1.0", SourceDocumentPath = "a.cs", SourceStartLine = 1, SourceStartColumn = 0, SourceEndLine = 1, SourceEndColumn = 5 },
            new EdgeRecord { SourceSymbolId = "T:Ns.B|L", TargetSymbolId = "T:Ns.<>c|L", Kind = "Calls", Provenance = Provenance.CompilerProved, ExtractorVersion = "1.0", SourceDocumentPath = "a.cs", SourceStartLine = 2, SourceStartColumn = 0, SourceEndLine = 2, SourceEndColumn = 5, SourceIsBoundary = true },
            new EdgeRecord { SourceSymbolId = declaredA, TargetSymbolId = "T:System.Console|System.Console", Kind = "Calls", Provenance = Provenance.CompilerProved, ExtractorVersion = "1.0", SourceDocumentPath = "a.cs", SourceStartLine = 3, SourceStartColumn = 0, SourceEndLine = 3, SourceEndColumn = 5 },
            new EdgeRecord { SourceSymbolId = declaredA, TargetSymbolId = "T:Ns.Excluded|L", Kind = "Calls", Provenance = Provenance.CompilerProved, ExtractorVersion = "1.0", SourceDocumentPath = "a.cs", SourceStartLine = 4, SourceStartColumn = 0, SourceEndLine = 4, SourceEndColumn = 5 },
            new EdgeRecord { SourceSymbolId = declaredA, TargetSymbolId = "T:Ns.Unknown|L", Kind = "Calls", Provenance = Provenance.CompilerProved, ExtractorVersion = "1.0", SourceDocumentPath = "a.cs", SourceStartLine = 5, SourceStartColumn = 0, SourceEndLine = 5, SourceEndColumn = 5 }
        };
        using (var store = OpenStore(DbPath))
        {
            store.SaveWorkspace("w-full", TestDir, SolutionPath);
            store.SaveSnapshot(new SnapshotRow { SnapshotId = "s1", WorkspaceId = "w-full", GitRoot = TestDir, SolutionPath = SolutionPath, CreatedAtUtc = DateTime.UtcNow });
            using var connection = WriteObserver.GetStoreConnection(store);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES (@a, @a, 'L', 'Type');
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json) VALUES ('s1', @a, @a, @a, NULL);
                """;
            cmd.Parameters.AddWithValue("@a", declaredA);
            cmd.ExecuteNonQuery();
            var batch = store.FilterIndexEdges("s1", fullEdges, new HashSet<string> { "T:Ns.Excluded|L" });
            store.SaveFilteredEdges("s1", batch);
            Assert.Equal(4, batch.Dropped.Total);
            Assert.Equal(1, batch.Dropped.External);
            Assert.Equal(1, batch.Dropped.CompilerSynthesized);
            Assert.Equal(1, batch.Dropped.ExcludedDocument);
            Assert.Equal(1, batch.Dropped.Other);
            Assert.Equal([(declaredA, "T:Ns.B|L", "Calls")],
                store.GetEdges("s1").Select(e => (e.SourceSymbolId, e.TargetSymbolId, e.Kind)));
            Assert.Equal([boundaryB], SnapshotAssertions.ReadSnapshotGraphNodes(DbPath, "s1"));
        }

        var run = RunSyntheticSnapshot(
            ["a.cs", "b.cs"],
            [declaredA],
            [declaredA],
            "x.cs",
            ["b.cs"],
            [fullEdges[0], fullEdges[1], fullEdges[2], fullEdges[3], fullEdges[4]],
            seedOld: _ => { },
            excludedSymbolIds: new HashSet<string> { "T:Ns.Excluded|L" });
        Assert.Equal(4, run.Prepared.ReplacementBatch.Dropped.Total);
        Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.External);
        Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.CompilerSynthesized);
        Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.ExcludedDocument);
        Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.Other);
        using var resultStore = OpenStore(DbPath);
        var incrementalKeys = resultStore.GetEdges("s2").Select(e => (e.SourceSymbolId, e.TargetSymbolId)).OrderBy(e => e.Item1).ThenBy(e => e.Item2).ToList();
        Assert.Equal([(declaredA, "T:Ns.B|L")], incrementalKeys);
        Assert.Equal([boundaryB], SnapshotAssertions.ReadSnapshotGraphNodes(DbPath, "s2"));
    }

    [Fact]
    public void OneBatchAndStableCounters()
    {
        var shared = SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, "v1");
        var invalidA = SyntheticSiteEdge("src", "T:System.Console|System.Console", "Calls", Provenance.CompilerProved, "a.cs", 2, "v1");
        var invalidB = SyntheticSiteEdge("src", "T:System.String|System.String", "Calls", Provenance.CompilerProved, "a.cs", 3, "v1");
        var raw = new[] { shared, invalidA, shared, invalidB };
        var run = RunSyntheticSnapshot(
            ["a.cs", "x.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "x.cs",
            ["a.cs"],
            raw,
            seedOld: store => store.SaveEdges("s1",
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "b.cs", 9, "v0"),
                SyntheticSiteEdge("retained", "tgt", "Calls", Provenance.CompilerProved, "b.cs", 8, "v0")
            ]));
        Assert.Equal(3, run.Prepared.ReplacementBatch.RelationsAfterDedup);
        Assert.Equal(2, run.Prepared.ReplacementBatch.Dropped.Total);
        using var store = OpenStore(DbPath);
        var edge = Assert.Single(store.GetEdges("s2"), e => e.SourceSymbolId == "src" && e.TargetSymbolId == "tgt");
        Assert.Equal(Provenance.CompilerProved, edge.Provenance);
        Assert.Equal(2, RawSites(store, "s2", "src", "tgt", "Calls").Count);
        Assert.Contains(store.GetEdges("s2"), e => e.SourceSymbolId == "retained");
        Assert.Equal(1, store.GetEdges("s2").Count(e => e.SourceSymbolId != "retained"));
        Assert.Equal(2, run.Prepared.ReplacementBatch.Dropped.Total);
        using var emptyRun = OpenStore(Path.Combine(TestDir, "empty-batch.db"));
        Assert.NotNull(emptyRun);
    }

    [Fact]
    public void OneProductionFilter()
    {
        var root = TestRepoRoot.Find();
        var files = new[]
        {
            "src/Storage/EdgeOperationsStore.cs",
            "src/Storage/OrphanEdgeClassifier.cs",
            "src/Storage/SqliteIndexStore.cs",
            "src/Workspace/IndexRunner.cs",
            "src/Workspace/IncrementalIndexer.cs"
        };
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, file)), path: file)).ToArray();
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists).Select(path => MetadataReference.CreateFromFile(path)));
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location));
        var compilation = CSharpCompilation.Create("ProductionFilterAudit", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var models = trees.ToDictionary(tree => tree.FilePath, tree => compilation.GetSemanticModel(tree));
        var invocations = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Select(invocation => (File: tree.FilePath, Invocation: invocation, Model: models[tree.FilePath]))).ToList();
        Assert.Contains(invocations, i => i.Invocation.Expression.ToString().EndsWith("CollapseBatch", StringComparison.Ordinal));
        Assert.All(invocations.Where(i => i.Invocation.Expression.ToString().EndsWith("CollapseBatch", StringComparison.Ordinal)),
            i => Assert.EndsWith("EdgeOperationsStore.cs", i.File, StringComparison.Ordinal));
        Assert.All(invocations.Where(i => i.Invocation.Expression.ToString().EndsWith("FilterFullIndexEdges", StringComparison.Ordinal)
                                         || i.Invocation.Expression.ToString().EndsWith(".Filter(", StringComparison.Ordinal)),
            i => Assert.True(i.File.EndsWith("EdgeOperationsStore.cs", StringComparison.Ordinal) || i.File.EndsWith("OrphanEdgeClassifier.cs", StringComparison.Ordinal)));
        var incrementalSource = File.ReadAllText(Path.Combine(root, "src/Workspace/IncrementalIndexer.cs"));
        var runnerSource = File.ReadAllText(Path.Combine(root, "src/Workspace/IndexRunner.cs"));
        Assert.DoesNotContain("SaveEdges(", incrementalSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteOrphanEdges", incrementalSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SaveEdges(", runnerSource, StringComparison.Ordinal);
        var saveFilteredIncremental = invocations.Count(i => i.File.EndsWith("IncrementalIndexer.cs", StringComparison.Ordinal)
            && i.Invocation.Expression.ToString().EndsWith("SaveFilteredEdges", StringComparison.Ordinal));
        Assert.Equal(1, saveFilteredIncremental);
        Assert.Contains(invocations, i => i.File.EndsWith("IndexRunner.cs", StringComparison.Ordinal)
            && i.Invocation.Expression.ToString().EndsWith("FilterIndexEdges", StringComparison.Ordinal));
    }

    [Fact]
    public void BoundedPreparationWork()
    {
        const string src = "T:Ns.Src|Asm";
        const string tgt = "T:Ns.Tgt|Asm";
        const string gone = "T:Ns.Gone|Asm";
        var run = RunSyntheticSnapshot(
            ["a.cs", "b.cs", "x.cs"],
            [src, tgt, gone],
            [src, tgt],
            "x.cs",
            ["a.cs", "x.cs"],
            [],
            seedOld: store =>
            {
                store.SaveEdges("s1",
                [
                    SyntheticSiteEdge(src, gone, "Calls", Provenance.CompilerProved, "b.cs", 1),
                    SyntheticSiteEdge(src, tgt, "Calls", Provenance.CompilerProved, "a.cs", 4),
                    SyntheticSiteEdge(src, tgt, "Calls", Provenance.FrameworkDerived, "b.cs", 2),
                    SyntheticSiteEdge(tgt, src, "Calls", Provenance.CompilerProved, "b.cs", 3)
                ]);
            });
        static string Normalize(string sql) => string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        int CountStatements(Func<string, bool> predicate) => run.Statements.Count(s => predicate(Normalize(s.Sql)));
        Assert.Equal(1, CountStatements(sql => sql.Contains("SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = 's2' ORDER BY symbol_id", StringComparison.Ordinal)));
        Assert.Equal(1, CountStatements(sql => sql.Contains("SELECT node_id FROM snapshot_graph_nodes WHERE snapshot_id = 's1' ORDER BY rowid", StringComparison.Ordinal)));
        Assert.Equal(1, CountStatements(sql => sql.Contains("UNION SELECT e.edge_id FROM json_each(", StringComparison.Ordinal)));
        Assert.DoesNotContain(run.Statements, s =>
        {
            var normalized = Normalize(s.Sql);
            return normalized.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                   && normalized.Contains("FROM snapshot_symbols", StringComparison.Ordinal)
                   && normalized.Contains("symbol_id = 'T:Ns.", StringComparison.Ordinal);
        });
        var projectionCalls = run.Statements.Count(s => Normalize(s.Sql).Contains("UPDATE edges", StringComparison.Ordinal)
            && Normalize(s.Sql).Contains("FROM edge_sites AS winner", StringComparison.Ordinal));
        Assert.Equal(1, projectionCalls);
        Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.Total);
        using var store = OpenStore(DbPath);
        Assert.Equal(2, store.GetEdges("s2").Count);
        Assert.Contains(store.GetEdges("s2"), e => e.SourceSymbolId == src && e.TargetSymbolId == tgt && e.SourceDocumentPath == "b.cs");
        Assert.Contains(store.GetEdges("s2"), e => e.SourceSymbolId == tgt && e.TargetSymbolId == src && e.SourceDocumentPath == "b.cs");
    }

}
