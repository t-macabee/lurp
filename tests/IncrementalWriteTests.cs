using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

    private static readonly string[] TiedSearchPaths = ["z.cs", "a.cs"];

    private sealed record ValidityOutcome(
        OrphanEdgeDropSummary Dropped,
        List<(string Source, string Target, string Kind)> Edges,
        List<string> GraphNodes);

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
            TestFiles.DeleteFile(dbPath);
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

        var libraryProject = Assert.Single(SnapshotAssertions.ReadProjects(DbPath, snapshotA), p => p.Name == Step3ScaleFixture.Library);
        Assert.Equal("net10.0", libraryProject.TargetFramework);
        var partialDeclarations = SnapshotAssertions.ReadDeclarations(DbPath, snapshotA)
            .Where(d => SymbolId.DocCommentIdOf(d.SymbolId) == "T:Lib.PartialThing")
            .ToList();
        Assert.Contains(partialDeclarations, d => d.DocumentPath.EndsWith("PartialOne.cs", StringComparison.Ordinal));
        Assert.Contains(partialDeclarations, d => d.DocumentPath.EndsWith("PartialTwo.cs", StringComparison.Ordinal));

        var connection = WriteObserver.GetStoreConnection(store);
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

        var declarationWrites = run.Statements
            .Where(s => s.Kind == "write" && (s.Sql.Contains("INTO snapshot_declarations", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO declarations", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO snapshot_symbols", StringComparison.Ordinal)
                                               || s.Sql.Contains("INTO symbols", StringComparison.Ordinal)))
            .Select(s => s.Index)
            .ToList();
        Assert.NotEmpty(declarationWrites);
        var lastDeclaration = declarationWrites.Max();
        var exclusionWrites = run.Statements
            .Where(s => s.Kind == "write" && s.Sql.Contains("snapshot_excluded_symbols", StringComparison.Ordinal))
            .Select(s => s.Index)
            .ToList();
        Assert.NotEmpty(exclusionWrites);
        var lastExcluded = exclusionWrites.Max();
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
        string? docPath, int? line, string version = "1.0.0", bool crossGenerated = false,
        string? typeArgumentsJson = null, string? receiverTypeConstraintsJson = null)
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
            SourceEndColumn = line is null ? null : 5,
            TypeArgumentsJson = typeArgumentsJson,
            ReceiverTypeConstraintsJson = receiverTypeConstraintsJson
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
                DatabaseSchemaVersion = MigrationRunner.LatestVersion,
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

    private static List<(string Source, string Target, string Kind)> SortedEdgeKeys(SqliteIndexStore store, string snapshotId) =>
        [.. store.GetEdges(snapshotId)
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId, e.Kind))
            .OrderBy(e => e.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetSymbolId, StringComparer.Ordinal)
            .ThenBy(e => e.Kind, StringComparer.Ordinal)];

    private ValidityOutcome RunFullValidityCase(string label, string[] declared, EdgeRecord[] edges,
        IReadOnlySet<string>? excluded = null)
    {
        var dbPath = Path.Combine(TestDir, $"full-{label}.db");
        TestDatabase.Delete(dbPath);
        using var store = OpenStore(dbPath);
        const string workspaceId = "w-full";
        store.SaveWorkspace(workspaceId, TestDir, SolutionPath);
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = "s1",
            WorkspaceId = workspaceId,
            GitRoot = TestDir,
            SolutionPath = SolutionPath,
            CreatedAtUtc = DateTime.UtcNow
        });
        var connection = WriteObserver.GetStoreConnection(store);
        foreach (var symbol in declared)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES (@id, @id, 'L', 'Type');
                INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json) VALUES ('s1', @id, @id, @id, NULL);
                """;
            command.Parameters.AddWithValue("@id", symbol);
            command.ExecuteNonQuery();
        }
        var batch = store.FilterIndexEdges("s1", edges, excluded ?? new HashSet<string>());
        store.SaveFilteredEdges("s1", batch);
        return new ValidityOutcome(
            batch.Dropped,
            SortedEdgeKeys(store, "s1"),
            [.. SnapshotAssertions.ReadSnapshotGraphNodes(dbPath, "s1").OrderBy(n => n, StringComparer.Ordinal)]);
    }

    private ValidityOutcome RunIncrementalValidityCase(string label, string[] oldDeclared, string[] finalDeclared,
        EdgeRecord[] oldEdges, EdgeRecord[] replacement, IReadOnlySet<string>? excluded = null, string[]? scope = null)
    {
        var dbPath = Path.Combine(TestDir, $"incremental-{label}.db");
        var run = RunSyntheticSnapshot(
            ["a.cs", "b.cs", "decl.cs"],
            oldDeclared,
            finalDeclared,
            "decl.cs",
            scope ?? ["a.cs"],
            replacement,
            seedOld: oldEdges.Length == 0 ? null : store => store.SaveEdges("s1", oldEdges),
            excludedSymbolIds: excluded,
            dbPath: dbPath);
        using var store = OpenStore(dbPath);
        return new ValidityOutcome(
            run.Prepared.ReplacementBatch.Dropped,
            SortedEdgeKeys(store, "s2"),
            [.. SnapshotAssertions.ReadSnapshotGraphNodes(dbPath, "s2").OrderBy(n => n, StringComparer.Ordinal)]);
    }

    private static void AssertBothWritersAgree(string label, ValidityOutcome full, ValidityOutcome incremental)
    {
        Assert.True(full.Dropped == incremental.Dropped,
            $"{label}: dropped buckets differ: full {full.Dropped.FormatDropSummary()}, incremental {incremental.Dropped.FormatDropSummary()}");
        Assert.Equal(full.Edges, incremental.Edges);
        Assert.Equal(full.GraphNodes, incremental.GraphNodes);
    }

    [Fact]
    public async Task TwoSitesOneReplacement()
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
        using (var store = OpenStore(DbPath))
        {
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
        }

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

        var losingPath = Path.Combine(TestDir, "losing-secondary.db");
        RunSyntheticSnapshot(
            ["a.cs", "b.cs", "decl.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "decl.cs",
            ["b.cs"],
            [],
            seedOld: oldStore => oldStore.SaveEdges("s1",
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, "a-1"),
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "b.cs", 2, "b-1", true)
            ]),
            dbPath: losingPath);
        using (var losingStore = OpenStore(losingPath))
        {
            var losingEdge = Assert.Single(losingStore.GetEdges("s2"));
            Assert.Equal(Provenance.CompilerProved, losingEdge.Provenance);
            Assert.Equal("a.cs", losingEdge.SourceDocumentPath);
            Assert.Equal(1, losingEdge.SourceStartLine);
            Assert.Equal("a-1", losingEdge.ExtractorVersion);
            Assert.False(losingEdge.IsCrossGenerated);
            Assert.Equal(["compiler_proved|a.cs|1|a-1|0"], RawSites(losingStore, "s2", "src", "tgt", "Calls"));
            Assert.Equal(2, RawSites(losingStore, "s1", "src", "tgt", "Calls").Count);
        }

        var tiePath = Path.Combine(TestDir, "ordinal-tie.db");
        RunSyntheticSnapshot(
            ["x.cs", "a.cs", "B.cs", "decl.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "decl.cs",
            ["x.cs"],
            [],
            seedOld: oldStore => oldStore.SaveEdges("s1",
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "x.cs", 1, "x-1"),
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "a.cs", 3, "a-1", true),
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "B.cs", 3, "b-1")
            ]),
            dbPath: tiePath);
        using (var tieStore = OpenStore(tiePath))
        {
            var tieEdge = Assert.Single(tieStore.GetEdges("s2"));
            Assert.Equal(Provenance.FrameworkDerived, tieEdge.Provenance);
            Assert.Equal("B.cs", tieEdge.SourceDocumentPath);
            Assert.Equal(3, tieEdge.SourceStartLine);
            Assert.Equal("b-1", tieEdge.ExtractorVersion);
            Assert.False(tieEdge.IsCrossGenerated);
            Assert.Equal(
                [
                    "framework_derived|B.cs|3|b-1|0",
                    "framework_derived|a.cs|3|a-1|1"
                ],
                RawSites(tieStore, "s2", "src", "tgt", "Calls"));
            Assert.Equal([("B.cs", 3), ("a.cs", 3)],
                tieStore.GetEdgeSites("s2", [("src", "tgt", "Calls")])[("src", "tgt", "Calls")]
                    .Select(s => (s.DocumentPath, s.StartLine)));
        }

        var lastSitePath = Path.Combine(TestDir, "last-site-removed.db");
        RunSyntheticSnapshot(
            ["a.cs", "decl.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "decl.cs",
            ["a.cs"],
            [],
            seedOld: oldStore => oldStore.SaveEdges("s1",
            [
                SyntheticSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, "a-1")
            ]),
            dbPath: lastSitePath);
        using (var lastSiteStore = OpenStore(lastSitePath))
        {
            Assert.Empty(lastSiteStore.GetEdges("s2"));
            Assert.Empty(RawSites(lastSiteStore, "s2", "src", "tgt", "Calls"));
        }

        CreateProject("TwoFile", new Dictionary<string, string>
        {
            ["Contracts.cs"] = "namespace TwoFile; public interface IClock { void Tick(); }",
            ["Clock.cs"] = "namespace TwoFile; public class Clock : IClock { public void Tick() { } }",
            ["A.cs"] = """
                using Microsoft.Extensions.DependencyInjection;

                namespace TwoFile;

                public static class StartupA
                {
                    public static void Register(IServiceCollection services) =>
                        services.AddSingleton<IClock, Clock>();
                }
                """,
            ["B.cs"] = """
                using Microsoft.Extensions.DependencyInjection;

                namespace TwoFile;

                public static class StartupB
                {
                    public static void Register(IServiceCollection services) =>
                        services.AddSingleton<IClock, Clock>();
                }
                """,
            ["Unrelated.cs"] = "namespace TwoFile; public class Unrelated { public void Ping() { } }",
            ["Unrelated2.cs"] = "namespace TwoFile; public class Unrelated2 { public void Pong() { } }"
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);
        RestoreSolution();
        var (snapshotA, _) = await RunFullAtAsync(DbPath);
        WriteFile("TwoFile", "Clock.cs", "namespace TwoFile; public class Clock : IClock { public void Tick() { _ = 0; } }");
        Touch(Path.Combine(TestDir, "src", "TwoFile", "Clock.cs"));
        var observedRun = await RunObservedAsync();
        var newSnapshot = observedRun.SnapshotId!;
        Assert.NotEqual(snapshotA, newSnapshot);
        Assert.Equal(0L, CountStepRows(newSnapshot, SnapshotTimingSteps.ClosureWidened));
        Assert.Equal(0L, CountStepRows(newSnapshot, SnapshotTimingSteps.ClosureFallback));
        Assert.Equal(1L, CountStepRows(newSnapshot, SnapshotTimingSteps.ClosureNarrowed));
        var (cleanSnapshot, _) = await RunFullAtAsync(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, newSnapshot, CleanDbPath, cleanSnapshot);
        var extractedDeclarationIds = DestinationEvents(observedRun.Events, newSnapshot)
            .Where(e => e.Table == "snapshot_declarations" && e.Operation == "INSERT" && !WriteObserver.IsCopySql(e.Sql))
            .Select(e => WriteObserver.SplitKey(WriteObserver.PrimaryKey(e))[1])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(extractedDeclarationIds);
        using var observedStore = OpenStore(DbPath);
        var connection = WriteObserver.GetStoreConnection(observedStore);
        var extractedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declarationId in extractedDeclarationIds)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT doc.relative_path
                FROM declarations d
                JOIN document_versions dv ON dv.document_version_id = d.document_version_id
                JOIN documents doc ON doc.document_id = dv.document_id
                WHERE d.declaration_id = @id;
                """;
            command.Parameters.AddWithValue("@id", declarationId);
            if (command.ExecuteScalar() is string path)
                extractedPaths.Add(path);
        }
        Assert.Contains("src/TwoFile/Clock.cs", extractedPaths);
        Assert.DoesNotContain("src/TwoFile/Unrelated.cs", extractedPaths);
        Assert.DoesNotContain("src/TwoFile/Unrelated2.cs", extractedPaths);
        using var fullStore = OpenStore(CleanDbPath);
        Assert.Contains(fullStore.GetEdges(cleanSnapshot), e => e.SourceDocumentPath == "src/TwoFile/Clock.cs");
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

        var noneSkippedDb = Path.Combine(TestDir, "annotation-none-skipped.db");
        RunSyntheticSnapshot(
            ["first.cs", "keep.cs", "last.cs", "decl.cs"],
            ["sFirst", "sKeep", "sLast"],
            ["sFirst", "sKeep", "sLast"],
            "decl.cs",
            ["decl.cs"],
            [],
            seedOld: s => s.SaveAnnotations("s1",
            [
                new AnnotationRecord("sFirst", "note", "first", "first.cs"),
                new AnnotationRecord("sKeep", "note", "middle", "keep.cs"),
                new AnnotationRecord("sLast", "note", "last", "last.cs")
            ]),
            dbPath: noneSkippedDb);
        using (var noneSkipped = OpenStore(noneSkippedDb))
        {
            Assert.Equal(
                ["sFirst|first", "sKeep|middle", "sLast|last"],
                noneSkipped.GetAnnotations("s2").Select(a => a.SymbolId + "|" + a.Value));
        }

        var tiedPath = Path.Combine(TestDir, "tied-search-hits.db");
        RunSyntheticSnapshot(
            ["z.cs", "a.cs", "decl.cs"],
            ["src", "tgt"],
            ["src", "tgt"],
            "decl.cs",
            [],
            [],
            seedOld: oldStore =>
            {
                var versions = oldStore.GetDocumentVersionIdsByPath("s1");
                var connection = WriteObserver.GetStoreConnection(oldStore);
                foreach (var path in TiedSearchPaths)
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = """
                        INSERT INTO source_fts (document_path, content, snapshot_id, document_version_id)
                        VALUES (@path, 'sharedtoken alpha sharedtoken alpha', 's1', @versionId);
                        """;
                    insert.Parameters.AddWithValue("@path", path);
                    insert.Parameters.AddWithValue("@versionId", versions[path]);
                    insert.ExecuteNonQuery();
                }
            },
            dbPath: tiedPath);
        using (var tiedStore = OpenStore(tiedPath))
        {
            var before = tiedStore.SearchSource("sharedtoken", "s1", 10).Select(r => r.DocumentPath).ToList();
            var after = tiedStore.SearchSource("sharedtoken", "s2", 10).Select(r => r.DocumentPath).ToList();
            Assert.Equal(["z.cs", "a.cs"], before);
            Assert.Equal(before, after);
        }
    }

    private static List<WriteEvent> SnapshotInsertsMatchingEndpoint(IEnumerable<WriteEvent> events, string snapshotId, string symbolId)
    {
        return [.. events.Where(e => WriteObserver.SnapshotOf(e) == snapshotId
                && (e.Table is "edges" or "edge_sites")
                && e.Operation == "INSERT")
            .Where(e =>
            {
                var parts = WriteObserver.SplitKey(WriteObserver.PrimaryKey(e));
                return parts.Length > 2 && (parts[1] == symbolId || parts[2] == symbolId);
            })];
    }

    [Fact]
    public void PrunedEndpointsBeforeCopy()
    {
        const string src = "T:Ns.Src|Asm";
        const string tgt = "T:Ns.Tgt|Asm";
        const string gone = "T:Ns.Gone|Asm";
        foreach (var mode in new[] { "source", "target", "both", "duplicate" })
        {
            var dbPath = Path.Combine(TestDir, $"pruned-{mode}.db");
            var oldEdges = mode switch
            {
                "source" => new[] { SyntheticSiteEdge(gone, tgt, "Calls", Provenance.CompilerProved, "b.cs", 1) },
                "target" or "duplicate" => new[] { SyntheticSiteEdge(src, gone, "Calls", Provenance.CompilerProved, "b.cs", 1) },
                _ => new[] { SyntheticSiteEdge(gone, gone, "Calls", Provenance.CompilerProved, "b.cs", 1) }
            };
            var replacement = mode == "duplicate"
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
            var selected = SnapshotInsertsMatchingEndpoint(run.Events, "s2", gone);
            Assert.True(selected.Count == 0,
                $"{mode}: rejected carried and replacement key inserts must be absent; found [{string.Join(", ", selected.Select(e => e.Table + ":" + WriteObserver.PrimaryKey(e)))}]");
            Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.Total);
            Assert.Equal(0, run.Prepared.ReplacementBatch.Dropped.External);
            Assert.Equal(1, run.Prepared.ReplacementBatch.Dropped.Other);
            Assert.Equal("  ⚠ edges_dropped_reason_other: 1 — investigate (endpoints outside declared scope for no known reason)",
                run.Prepared.ReplacementBatch.Dropped.FormatWarning());
            using var store = OpenStore(dbPath);
            Assert.Empty(store.GetEdges("s2"));
        }

        var externalPath = Path.Combine(TestDir, "pruned-external.db");
        const string lonely = "T:Ns.Gone|Lonely";
        var externalRun = RunSyntheticSnapshot(
            ["a.cs", "b.cs"],
            [src, tgt, lonely],
            [src, tgt],
            "x.cs",
            ["a.cs", "x.cs"],
            [],
            seedOld: store => store.SaveEdges("s1",
            [
                SyntheticSiteEdge(lonely, tgt, "Calls", Provenance.CompilerProved, "b.cs", 1)
            ]),
            dbPath: externalPath);
        Assert.Empty(SnapshotInsertsMatchingEndpoint(externalRun.Events, "s2", lonely));
        Assert.Equal(1, externalRun.Prepared.ReplacementBatch.Dropped.Total);
        Assert.Equal(1, externalRun.Prepared.ReplacementBatch.Dropped.External);
        Assert.Equal(0, externalRun.Prepared.ReplacementBatch.Dropped.Other);
        Assert.Null(externalRun.Prepared.ReplacementBatch.Dropped.FormatWarning());
        using (var externalStore = OpenStore(externalPath))
            Assert.Empty(externalStore.GetEdges("s2"));

        var remainingPath = Path.Combine(TestDir, "pruned-rescue-remaining.db");
        var remainingRun = RunSyntheticSnapshot(
            ["a.cs", "b.cs"],
            [src, tgt, gone],
            [src, tgt, gone],
            "x.cs",
            ["a.cs"],
            [],
            seedOld: store => store.SaveEdges("s1",
            [
                SyntheticSiteEdge(gone, tgt, "Calls", Provenance.CompilerProved, "b.cs", 1)
            ]),
            dbPath: remainingPath);
        var remainingSelected = SnapshotInsertsMatchingEndpoint(remainingRun.Events, "s2", gone);
        Assert.Single(remainingSelected, e => e.Table == "edges");
        Assert.Single(remainingSelected, e => e.Table == "edge_sites");
        Assert.Equal(0, remainingRun.Prepared.ReplacementBatch.Dropped.Total);
        using (var remainingStore = OpenStore(remainingPath))
        {
            var kept = Assert.Single(remainingStore.GetEdges("s2"));
            Assert.Equal(gone, kept.SourceSymbolId);
            Assert.Equal(tgt, kept.TargetSymbolId);
        }

        var boundaryPath = Path.Combine(TestDir, "pruned-rescue-boundary.db");
        var boundaryReplacement = new EdgeRecord
        {
            SourceSymbolId = gone,
            TargetSymbolId = tgt,
            Kind = "Calls",
            Provenance = Provenance.CompilerProved,
            ExtractorVersion = "1.0.0",
            SourceIsBoundary = true
        };
        var boundaryRun = RunSyntheticSnapshot(
            ["a.cs", "b.cs"],
            [src, tgt, gone],
            [src, tgt],
            "x.cs",
            ["a.cs", "x.cs"],
            [boundaryReplacement],
            seedOld: store => store.SaveEdges("s1",
            [
                SyntheticSiteEdge(gone, tgt, "Calls", Provenance.CompilerProved, "b.cs", 1)
            ]),
            dbPath: boundaryPath);
        var boundarySelected = SnapshotInsertsMatchingEndpoint(boundaryRun.Events, "s2", gone);
        Assert.Single(boundarySelected, e => e.Table == "edges");
        Assert.Single(boundarySelected, e => e.Table == "edge_sites");
        Assert.Equal(0, boundaryRun.Prepared.ReplacementBatch.Dropped.Total);
        using (var boundaryStore = OpenStore(boundaryPath))
        {
            var kept = Assert.Single(boundaryStore.GetEdges("s2"));
            Assert.Equal(gone, kept.SourceSymbolId);
            Assert.Equal(tgt, kept.TargetSymbolId);
        }
        Assert.Equal([gone], SnapshotAssertions.ReadSnapshotGraphNodes(boundaryPath, "s2"));
    }

    [Fact]
    public async Task OneValidityDecision()
    {
        const string declaredA = "T:Ns.A|L";
        const string boundaryB = "T:Ns.B|L";
        const string missing = "T:Ns.Missing|L";
        const string external = "T:System.Console|System.Console";
        const string excluded = "T:Ns.Excluded|L";
        const string unknown = "T:Ns.Unknown|L";
        const string synthesized = "T:Ns.<>c|L";
        static EdgeRecord Edge(string source, string target, int line = 1, string kind = "Calls",
            bool sourceBoundary = false, bool targetBoundary = false, string path = "a.cs") => new()
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = Provenance.CompilerProved,
            ExtractorVersion = "1.0",
            SourceDocumentPath = path,
            SourceStartLine = line,
            SourceStartColumn = 0,
            SourceEndLine = line,
            SourceEndColumn = 5,
            SourceIsBoundary = sourceBoundary,
            TargetIsBoundary = targetBoundary
        };

        var baselineEdges = new[]
        {
            Edge(declaredA, boundaryB, 1),
            Edge(boundaryB, synthesized, 2, sourceBoundary: true),
            Edge(declaredA, external, 3),
            Edge(declaredA, excluded, 4),
            Edge(declaredA, unknown, 5)
        };
        var baselineFull = RunFullValidityCase("baseline", [declaredA], baselineEdges, new HashSet<string> { excluded });
        var baselineIncremental = RunIncrementalValidityCase("baseline", [declaredA], [declaredA], [], baselineEdges,
            new HashSet<string> { excluded });
        AssertBothWritersAgree("baseline", baselineFull, baselineIncremental);
        Assert.Equal(4, baselineIncremental.Dropped.Total);
        Assert.Equal(1, baselineIncremental.Dropped.External);
        Assert.Equal(1, baselineIncremental.Dropped.CompilerSynthesized);
        Assert.Equal(1, baselineIncremental.Dropped.ExcludedDocument);
        Assert.Equal(1, baselineIncremental.Dropped.Other);
        Assert.Equal([(declaredA, boundaryB, "Calls")], baselineIncremental.Edges);
        Assert.Equal([boundaryB], baselineIncremental.GraphNodes);

        var retainedOld = new[] { Edge(declaredA, boundaryB, 1, targetBoundary: true, path: "b.cs") };
        var retainedReplacement = new[]
        {
            Edge(declaredA, boundaryB, 2),
            Edge(boundaryB, missing, 3)
        };
        var retainedFull = RunFullValidityCase("retained-relation", [declaredA],
            [.. retainedOld, .. retainedReplacement]);
        var retainedIncremental = RunIncrementalValidityCase("retained-relation", [declaredA], [declaredA],
            retainedOld, retainedReplacement);
        AssertBothWritersAgree("retained-relation", retainedFull, retainedIncremental);
        Assert.Equal(1, retainedIncremental.Dropped.Total);
        Assert.Equal(1, retainedIncremental.Dropped.Other);
        Assert.Equal([(declaredA, boundaryB, "Calls")], retainedIncremental.Edges);
        Assert.Equal([boundaryB], retainedIncremental.GraphNodes);

        var retiredOld = new[] { Edge(declaredA, boundaryB, 1, targetBoundary: true) };
        var retiredReplacement = new[] { Edge(declaredA, boundaryB, 2) };
        var retiredFull = RunFullValidityCase("retired-site", [declaredA], retiredReplacement);
        var retiredIncremental = RunIncrementalValidityCase("retired-site", [declaredA], [declaredA],
            retiredOld, retiredReplacement);
        AssertBothWritersAgree("retired-site", retiredFull, retiredIncremental);
        Assert.Equal(1, retiredIncremental.Dropped.Total);
        Assert.Equal(1, retiredIncremental.Dropped.Other);
        Assert.Empty(retiredIncremental.Edges);
        Assert.Empty(retiredIncremental.GraphNodes);

        var rejectedBoundaryEdges = new[] { Edge(missing, unknown, 1, sourceBoundary: true) };
        var rejectedBoundaryFull = RunFullValidityCase("rejected-boundary", [declaredA], rejectedBoundaryEdges);
        var rejectedBoundaryIncremental = RunIncrementalValidityCase("rejected-boundary", [declaredA], [declaredA],
            [], rejectedBoundaryEdges);
        AssertBothWritersAgree("rejected-boundary", rejectedBoundaryFull, rejectedBoundaryIncremental);
        Assert.Equal(1, rejectedBoundaryIncremental.Dropped.Total);
        Assert.Equal(1, rejectedBoundaryIncremental.Dropped.Other);
        Assert.Empty(rejectedBoundaryIncremental.Edges);
        Assert.Empty(rejectedBoundaryIncremental.GraphNodes);

        var declaredBoundaryEdges = new[] { Edge(declaredA, declaredA, 1, kind: "References", sourceBoundary: true) };
        var declaredBoundaryFull = RunFullValidityCase("declared-boundary", [declaredA], declaredBoundaryEdges);
        var declaredBoundaryIncremental = RunIncrementalValidityCase("declared-boundary", [declaredA], [declaredA],
            [], declaredBoundaryEdges);
        AssertBothWritersAgree("declared-boundary", declaredBoundaryFull, declaredBoundaryIncremental);
        Assert.Equal(0, declaredBoundaryIncremental.Dropped.Total);
        Assert.Equal([(declaredA, declaredA, "References")], declaredBoundaryIncremental.Edges);
        Assert.Empty(declaredBoundaryIncremental.GraphNodes);

        const string mixedTargetB = "T:Ns.B|L";
        foreach (var sourceBoundary in new[] { false, true })
        {
            foreach (var flaggedFirst in new[] { true, false })
            {
                var label = $"mixed-{(sourceBoundary ? "source" : "target")}-{(flaggedFirst ? "first" : "second")}";
                EdgeRecord DuplicateFlag(bool flagged) => sourceBoundary
                    ? Edge(boundaryB, declaredA, flagged ? 1 : 2, sourceBoundary: flagged)
                    : Edge(declaredA, boundaryB, flagged ? 1 : 2, targetBoundary: flagged);
                var duplicateEdges = flaggedFirst
                    ? new[] { DuplicateFlag(true), DuplicateFlag(false) }
                    : new[] { DuplicateFlag(false), DuplicateFlag(true) };
                var duplicateFull = RunFullValidityCase(label, [declaredA], duplicateEdges);
                var duplicateIncremental = RunIncrementalValidityCase(label, [declaredA], [declaredA], [], duplicateEdges);
                AssertBothWritersAgree(label, duplicateFull, duplicateIncremental);
                var expectedEdge = sourceBoundary
                    ? (boundaryB, declaredA, "Calls")
                    : (declaredA, mixedTargetB, "Calls");
                if (flaggedFirst)
                {
                    Assert.Equal(0, duplicateIncremental.Dropped.Total);
                    Assert.Equal([expectedEdge], duplicateIncremental.Edges);
                    Assert.Equal([boundaryB], duplicateIncremental.GraphNodes);
                }
                else
                {
                    Assert.Equal(1, duplicateIncremental.Dropped.Total);
                    Assert.Equal(1, duplicateIncremental.Dropped.Other);
                    Assert.Empty(duplicateIncremental.Edges);
                    Assert.Empty(duplicateIncremental.GraphNodes);
                }
            }
        }

        const string laterTarget = "T:Ns.B|Later";
        var laterEdges = new[] { Edge(declaredA, laterTarget, 1) };
        var laterFull = RunFullValidityCase("later-project", [declaredA, laterTarget], laterEdges);
        var laterIncremental = RunIncrementalValidityCase("later-project", [declaredA], [declaredA, laterTarget], [], laterEdges);
        AssertBothWritersAgree("later-project", laterFull, laterIncremental);
        Assert.Equal(0, laterIncremental.Dropped.Total);
        Assert.Equal([(declaredA, laterTarget, "Calls")], laterIncremental.Edges);
        Assert.Empty(laterIncremental.GraphNodes);

        foreach (var externalFirst in new[] { false, true })
        {
            var label = externalFirst ? "external-to-synthesized" : "synthesized-to-external";
            var priorityEdges = new[] { externalFirst ? Edge(external, synthesized, 1) : Edge(synthesized, external, 1) };
            var priorityFull = RunFullValidityCase(label, [declaredA], priorityEdges);
            var priorityIncremental = RunIncrementalValidityCase(label, [declaredA], [declaredA], [], priorityEdges);
            AssertBothWritersAgree(label, priorityFull, priorityIncremental);
            Assert.Equal(1, priorityIncremental.Dropped.Total);
            Assert.Equal(1, priorityIncremental.Dropped.CompilerSynthesized);
            Assert.Equal(0, priorityIncremental.Dropped.External);
            Assert.Empty(priorityIncremental.Edges);
            Assert.Empty(priorityIncremental.GraphNodes);
        }

        const string sharedLib = "ValidityLib";
        const string callerApp = "ValidityApp";
        CreateProject(sharedLib, new Dictionary<string, string>
        {
            ["Api.cs"] = "namespace ValidityLib; public class Api { public static int Old() => 1; }"
        });
        CreateProject(callerApp, new Dictionary<string, string>
        {
            ["Caller.cs"] = "namespace ValidityApp; public static class Caller { public static int Run() => ValidityLib.Api.Old(); }"
        }, projectReferences: [sharedLib]);
        var libCsproj = Path.Combine(TestDir, "src", sharedLib, $"{sharedLib}.csproj");
        File.WriteAllText(libCsproj, File.ReadAllText(libCsproj).Replace(
            "</Project>",
            """
              <ItemGroup>
                <Compile Include="obj/GenC.cs" />
              </ItemGroup>
            </Project>
            """, StringComparison.Ordinal));
        var objDir = Path.Combine(TestDir, "src", sharedLib, "obj");
        Directory.CreateDirectory(objDir);
        File.WriteAllText(Path.Combine(objDir, "GenC.cs"),
            "namespace ValidityLib; public static class GenC { public static int Hidden() => 3; }");
        RestoreSolution();
        var (previousSnapshot, _) = await RunFullAtAsync(DbPath);
        File.WriteAllText(Path.Combine(TestDir, "src", callerApp, "Caller.cs"),
            "namespace ValidityApp; public static class Caller { public static int Run() => ValidityLib.Api.Old() + (typeof(ValidityLib.GenC) is null ? 0 : 1); }");
        Touch(Path.Combine(TestDir, "src", callerApp, "Caller.cs"));
        var excludedRun = await RunObservedAsync();
        var excludedSnapshot = excludedRun.SnapshotId!;
        Assert.NotEqual(previousSnapshot, excludedSnapshot);
        var incrementalDrops = Step3ScaleFixture.ParseDropSummary(excludedRun.Sink.Output.ToString());
        Assert.Equal(1, incrementalDrops["excluded_document"]);
        var (fullSnapshot, fullSink) = await RunFullAtAsync(CleanDbPath);
        var fullDrops = Step3ScaleFixture.ParseDropSummary(fullSink.Output.ToString());
        Assert.Equal(1, fullDrops["excluded_document"]);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, excludedSnapshot, CleanDbPath, fullSnapshot);
    }

    [Fact]
    public async Task LaterProjectTargetSurvivesRealProjectOrder()
    {
        const string callerProject = "AaCaller";
        const string libraryProject = "ZzLib";
        const string runDocId = "M:AaCaller.Caller.Run";
        const string freshDocId = "M:ZzLib.Api.Fresh";
        CreateProject(callerProject, new Dictionary<string, string>
        {
            ["Caller.cs"] = "namespace AaCaller; public static class Caller { public static int Run() => ZzLib.Api.Old(); }"
        }, projectReferences: [libraryProject]);
        CreateProject(libraryProject, new Dictionary<string, string>
        {
            ["Api.cs"] = "namespace ZzLib; public static class Api { public static int Old() => 1; }"
        });
        RestoreSolution();
        await RunFullAtAsync(DbPath);
        WriteFile(libraryProject, "Api.cs",
            "namespace ZzLib; public static class Api { public static int Old() => 1; public static int Fresh() => 2; }");
        WriteFile(callerProject, "Caller.cs",
            "namespace AaCaller; public static class Caller { public static int Run() => ZzLib.Api.Fresh(); }");
        Touch(Path.Combine(TestDir, "src", libraryProject, "Api.cs"));
        Touch(Path.Combine(TestDir, "src", callerProject, "Caller.cs"));

        var run = await RunObservedAsync();
        var snapshotId = run.SnapshotId!;
        Assert.Equal(SnapshotBuildStrategies.Incremental, run.Snapshots.Single(s => s.SnapshotId == snapshotId).BuildStrategy);
        var output = run.Sink.Output.ToString();
        var callerPosition = output.IndexOf($"[{callerProject}] ", StringComparison.Ordinal);
        var libraryPosition = output.IndexOf($"[{libraryProject}] ", StringComparison.Ordinal);
        Assert.True(callerPosition >= 0 && libraryPosition > callerPosition,
            $"{callerProject} must be extracted before {libraryProject}; output:\n{output}");
        using (var store = OpenStore(DbPath))
            Assert.Contains(store.GetEdges(snapshotId),
                e => SymbolId.DocCommentIdOf(e.SourceSymbolId) == runDocId
                     && SymbolId.DocCommentIdOf(e.TargetSymbolId) == freshDocId
                     && e.Kind == "Calls");

        var (fullSnapshot, fullSink) = await RunFullAtAsync(CleanDbPath);
        Assert.Equal(Step3ScaleFixture.ParseDropSummary(fullSink.Output.ToString()), Step3ScaleFixture.ParseDropSummary(output));
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotId, CleanDbPath, fullSnapshot);
    }

    [Fact]
    public async Task OneBatchAndStableCounters()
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
        using (var store = OpenStore(DbPath))
        {
            var edge = Assert.Single(store.GetEdges("s2"), e => e.SourceSymbolId == "src" && e.TargetSymbolId == "tgt");
            Assert.Equal(Provenance.CompilerProved, edge.Provenance);
            Assert.Equal(2, RawSites(store, "s2", "src", "tgt", "Calls").Count);
            Assert.Contains(store.GetEdges("s2"), e => e.SourceSymbolId == "retained");
            Assert.Equal(1, store.GetEdges("s2").Count(e => e.SourceSymbolId != "retained"));
        }

        var emptyPath = Path.Combine(TestDir, "empty-batch.db");
        var emptyRun = RunSyntheticSnapshot(
            ["a.cs", "b.cs"],
            ["retained", "tgt"],
            ["retained", "tgt"],
            "x.cs",
            ["a.cs"],
            [],
            seedOld: oldStore => oldStore.SaveEdges("s1",
            [
                SyntheticSiteEdge("retained", "tgt", "Calls", Provenance.CompilerProved, "b.cs", 8, "v0")
            ]),
            dbPath: emptyPath);
        static string NormalizeSql(string sql) => string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var writerLookups = emptyRun.Statements.Count(s =>
            NormalizeSql(s.Sql).Contains("SELECT 1 FROM edges WHERE snapshot_id = 's2' LIMIT 1", StringComparison.Ordinal));
        Assert.Equal(1, writerLookups);
        var prepTransactions = emptyRun.Transactions.Where(tx => tx.Committed && tx.Id != 0).ToList();
        Assert.Equal(2, prepTransactions.Count);
        var destinationInserts = emptyRun.Events
            .Where(e => WriteObserver.SnapshotOf(e) == "s2"
                        && (e.Table is "edges" or "edge_sites")
                        && e.Operation == "INSERT")
            .ToList();
        var prepTransactionIds = destinationInserts
            .Where(e => WriteObserver.IsCopySql(e.Sql))
            .Select(e => e.TransactionId)
            .Distinct()
            .ToList();
        var preparationTransactionId = Assert.Single(prepTransactionIds);
        Assert.All(destinationInserts, e => Assert.Equal(preparationTransactionId, e.TransactionId));
        Assert.Equal(0, emptyRun.Prepared.ReplacementBatch.Dropped.Total);
        using (var emptyStore = OpenStore(emptyPath))
        {
            var kept = Assert.Single(emptyStore.GetEdges("s2"));
            Assert.Equal("retained", kept.SourceSymbolId);
            Assert.Equal("tgt", kept.TargetSymbolId);
        }

        const string payloadSource = "payload-src";
        const string payloadTarget = "payload-tgt";
        var payloadPath = Path.Combine(TestDir, "payload-union.db");
        RunSyntheticSnapshot(
            ["a.cs", "b.cs", "decl.cs"],
            [payloadSource, payloadTarget],
            [payloadSource, payloadTarget],
            "decl.cs",
            ["a.cs"],
            [
                SyntheticSiteEdge(payloadSource, payloadTarget, "MayDispatchTo", Provenance.CompilerProved, "a.cs", 2, "new-1",
                    typeArgumentsJson: """[["TB"]]""", receiverTypeConstraintsJson: """[["R2"]]""")
            ],
            seedOld: oldStore => oldStore.SaveEdges("s1",
            [
                SyntheticSiteEdge(payloadSource, payloadTarget, "MayDispatchTo", Provenance.CompilerProved, "b.cs", 1, "old-1",
                    typeArgumentsJson: """[["TA"]]""", receiverTypeConstraintsJson: """[["R1"]]""")
            ]),
            dbPath: payloadPath);
        using (var payloadStore = OpenStore(payloadPath))
        {
            var merged = Assert.Single(payloadStore.GetEdges("s2"));
            Assert.Equal("""[["TA"],["TB"]]""", merged.TypeArgumentsJson);
            Assert.Equal("""[["R1"],["R2"]]""", merged.ReceiverTypeConstraintsJson);
            Assert.Equal("a.cs", merged.SourceDocumentPath);
            Assert.Equal(2, merged.SourceStartLine);
        }

        foreach (var replacementStronger in new[] { false, true })
        {
            var nullPath = Path.Combine(TestDir, $"null-winner-{replacementStronger}.db");
            var oldProvenance = replacementStronger ? Provenance.FrameworkDerived : Provenance.CompilerProved;
            var newProvenance = replacementStronger ? Provenance.CompilerProved : Provenance.FrameworkDerived;
            RunSyntheticSnapshot(
                ["a.cs", "b.cs", "decl.cs"],
                ["nsrc", "ntgt"],
                ["nsrc", "ntgt"],
                "decl.cs",
                ["a.cs"],
                [
                    SyntheticSiteEdge("nsrc", "ntgt", "Calls", newProvenance, null, null, "new-1", true)
                ],
                seedOld: oldStore => oldStore.SaveEdges("s1",
                [
                    SyntheticSiteEdge("nsrc", "ntgt", "Calls", oldProvenance, "b.cs", 1, "old-1")
                ]),
                dbPath: nullPath);
            using var nullStore = OpenStore(nullPath);
            var winner = Assert.Single(nullStore.GetEdges("s2"));
            if (replacementStronger)
            {
                Assert.Null(winner.SourceDocumentPath);
                Assert.Null(winner.SourceStartLine);
                Assert.Equal(Provenance.CompilerProved, winner.Provenance);
                Assert.Equal("new-1", winner.ExtractorVersion);
                Assert.True(winner.IsCrossGenerated);
                Assert.Empty(nullStore.GetEdgeSites("s2", [("nsrc", "ntgt", "Calls")]).GetValueOrDefault(("nsrc", "ntgt", "Calls")) ?? []);
            }
            else
            {
                Assert.Equal("b.cs", winner.SourceDocumentPath);
                Assert.Equal(1, winner.SourceStartLine);
                Assert.Equal(Provenance.CompilerProved, winner.Provenance);
                Assert.Equal("old-1", winner.ExtractorVersion);
                Assert.False(winner.IsCrossGenerated);
            }
        }

        const string chunkSrc = "chunk-src";
        const string chunkTgt = "chunk-tgt";
        const string carriedSrc = "carried-src";
        var chunkPath = Path.Combine(TestDir, "later-chunk-rollback.db");
        var chunkEdges = Enumerable.Range(0, 2001)
            .Select(i => SyntheticSiteEdge(chunkSrc, chunkTgt, "K" + i.ToString(CultureInfo.InvariantCulture), Provenance.CompilerProved, "a.cs", i + 1, "c1"))
            .ToArray();
        var chunkFailure = Assert.Throws<SqliteException>(() => RunSyntheticSnapshot(
            ["a.cs", "b.cs", "decl.cs"],
            [chunkSrc, chunkTgt, carriedSrc],
            [chunkSrc, chunkTgt, carriedSrc],
            "decl.cs",
            ["a.cs"],
            chunkEdges,
            seedOld: oldStore =>
            {
                oldStore.SaveEdges("s1",
                [
                    SyntheticSiteEdge(carriedSrc, chunkTgt, "Calls", Provenance.CompilerProved, "b.cs", 1, "old-1")
                ]);
                using var trigger = WriteObserver.GetStoreConnection(oldStore).CreateCommand();
                trigger.CommandText = """
                    CREATE TEMP TRIGGER "__fail_second_chunk" AFTER INSERT ON "edges"
                    WHEN NEW.snapshot_id = 's2' AND NEW.kind = 'K2000'
                    BEGIN
                        SELECT RAISE(ABORT, 'injected second-chunk failure');
                    END;
                    """;
                trigger.ExecuteNonQuery();
            },
            dbPath: chunkPath));
        Assert.Contains("injected second-chunk failure", chunkFailure.Message, StringComparison.Ordinal);
        using (var reader = TestDatabase.Open(chunkPath))
        {
            using (var edges = reader.CreateCommand())
            {
                edges.CommandText = "SELECT COUNT(*) FROM edges WHERE snapshot_id = 's2';";
                Assert.Equal(1L, Convert.ToInt64(edges.ExecuteScalar(), CultureInfo.InvariantCulture));
            }
            using (var replacement = reader.CreateCommand())
            {
                replacement.CommandText = "SELECT COUNT(*) FROM edges WHERE snapshot_id = 's2' AND kind LIKE 'K%';";
                Assert.Equal(0L, Convert.ToInt64(replacement.ExecuteScalar(), CultureInfo.InvariantCulture));
            }
            using (var sites = reader.CreateCommand())
            {
                sites.CommandText = """
                    SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                    WHERE e.snapshot_id = 's2';
                    """;
                Assert.Equal(1L, Convert.ToInt64(sites.ExecuteScalar(), CultureInfo.InvariantCulture));
            }
            using (var carried = reader.CreateCommand())
            {
                carried.CommandText = "SELECT source_symbol_id, target_symbol_id FROM edges WHERE snapshot_id = 's2';";
                using var row = carried.ExecuteReader();
                Assert.True(row.Read());
                Assert.Equal(carriedSrc, row.GetString(0));
                Assert.Equal(chunkTgt, row.GetString(1));
            }
        }

        const string sharedLib = "CounterLib";
        const string counterA = "CounterAppA";
        const string counterB = "CounterAppB";
        CreateProject(sharedLib, new Dictionary<string, string>
        {
            ["Api.cs"] = """
                namespace CounterLib;

                public class Api
                {
                    public int Shared(int x) => x + 1;
                    public int Extra(int x) => x + 2;
                }
                """
        });
        foreach (var project in new[] { counterA, counterB })
        {
            CreateProject(project, new Dictionary<string, string>
            {
                ["Caller.cs"] = $$"""
                    namespace {{project}};

                    public class Caller
                    {
                        public int Run(CounterLib.Api api)
                        {
                            var first = api.Shared(1);
                            var second = api.Shared(2);
                            return first + second + Local();
                        }

                        private int Local() => 1;
                    }
                    """
            }, projectReferences: [sharedLib]);
        }
        RestoreSolution();
        await RunFullAtAsync(DbPath);
        WriteFile(sharedLib, "Api.cs", """
            namespace CounterLib;

            public class Api
            {
                public int Shared(int x) => x + 1;
                public int Extra(int x) => x + 2;
                public int Added(int x) => x * 3;
            }
            """);
        Touch(Path.Combine(TestDir, "src", sharedLib, "Api.cs"));
        var incremental = await RunObservedAsync();
        var (fullSnapshot, fullSink) = await RunFullAtAsync(CleanDbPath);
        static int ParseCounter(string output, string label)
        {
            var line = output.Split('\n').Single(l => l.Contains(label, StringComparison.Ordinal));
            var rest = line[(line.IndexOf(label, StringComparison.Ordinal) + label.Length)..].TrimStart();
            var end = 0;
            while (end < rest.Length && char.IsAsciiDigit(rest[end]))
                end++;
            return int.Parse(rest[..end], CultureInfo.InvariantCulture);
        }
        var incrementalCounter = ParseCounter(incremental.Sink.Output.ToString(), "edge_relations_after_dedup_this_run:");
        var fullCounter = ParseCounter(fullSink.Output.ToString(), "edge_relations_after_dedup_this_run:");
        Assert.Equal(fullCounter, incrementalCounter);
        var rawCounts = incremental.Sink.Output.ToString().Split('\n')
            .Where(line => line.TrimStart().StartsWith('[') && line.Contains(" edges, ", StringComparison.Ordinal))
            .Select(line =>
            {
                var parts = line.Split(", ");
                return int.Parse(parts[1].Trim().Split(' ')[0], CultureInfo.InvariantCulture);
            })
            .Sum();
        Assert.True(incrementalCounter < rawCounts,
            $"Distinct per-project counter {incrementalCounter} must be below raw per-project sum {rawCounts}.");
        Assert.Equal(fullCounter, ParseCounter(fullSink.Output.ToString(), "edge_relations_after_dedup_this_run:"));
        using var fullStore = OpenStore(CleanDbPath);
        Assert.NotEmpty(fullStore.GetEdges(fullSnapshot));

        var emptyDir = Path.Combine(TestDir, "empty-batch-project");
        WriteSolution(emptyDir, "EmptyBatch", new Dictionary<string, string>
        {
            ["Empty.cs"] = "// first\n"
        });
        var emptySolution = Path.Combine(emptyDir, "Test.slnx");
        var realEmptyDb = Path.Combine(TestDir, "empty-batch-real.db");
        using (var emptyRealStore = OpenStore(realEmptyDb))
        {
            await IndexRunner.RunAsync(emptyRealStore, emptySolution, [], "full", false, new CapturingOutputSink(), false, false, CancellationToken.None);
            File.WriteAllText(Path.Combine(emptyDir, "src", "EmptyBatch", "Empty.cs"), "// second\n");
            Touch(Path.Combine(emptyDir, "src", "EmptyBatch", "Empty.cs"));
            using var observer = WriteObserver.Attach(emptyRealStore);
            observer.VerifySameConnection(emptyRealStore);
            var incrementalSink = new CapturingOutputSink();
            await IndexRunner.RunAsync(emptyRealStore, emptySolution, [], "incremental", false, incrementalSink, false, false, CancellationToken.None);
            var realWriterLookups = observer.Statements.Count(stmt =>
                NormalizeSql(stmt.Sql).Contains("SELECT 1 FROM edges WHERE snapshot_id = '", StringComparison.Ordinal)
                && NormalizeSql(stmt.Sql).Contains("LIMIT 1", StringComparison.Ordinal));
            Assert.Equal(1, realWriterLookups);
            var connection = WriteObserver.GetStoreConnection(emptyRealStore);
            using var total = connection.CreateCommand();
            total.CommandText = "SELECT COUNT(*) FROM edges;";
            Assert.Equal(0L, Convert.ToInt64(total.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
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
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteConnection).Assembly.Location));
        var lurpAssembly = Path.Combine(Path.GetDirectoryName(typeof(SqliteIndexStore).Assembly.Location)!, "Lurp.dll");
        if (File.Exists(lurpAssembly))
            references.Add(MetadataReference.CreateFromFile(lurpAssembly));
        var globalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Globalization;
            global using System.IO;
            global using System.Linq;
            global using System.Text;
            global using System.Text.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using Lurp.Helpers;
            global using Lurp.Shared;
            global using Lurp.Storage;
            """);
        var compilationTrees = trees.Append(globalUsings).ToArray();
        var compilation = CSharpCompilation.Create("Lurp.Tests", compilationTrees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var models = trees.ToDictionary(tree => tree.FilePath, tree => compilation.GetSemanticModel(tree));
        var invocations = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => (File: tree.FilePath, Invocation: invocation, Model: models[tree.FilePath]))).ToList();

        static IMethodSymbol? Resolve(InvocationExpressionSyntax invocation, SemanticModel model)
        {
            var info = model.GetSymbolInfo(invocation);
            return info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        }

        static IMethodSymbol? EnclosingMethod(SyntaxNode node, SemanticModel model) =>
            node.Ancestors().Select(ancestor => model.GetDeclaredSymbol(ancestor)).OfType<IMethodSymbol>().FirstOrDefault();

        static bool ResolvesTo((string File, InvocationExpressionSyntax Invocation, SemanticModel Model) site, string typeName, string methodName) =>
            Resolve(site.Invocation, site.Model) is { } method
            && method.Name == methodName
            && method.ContainingType?.Name == typeName;

        var collapseCalls = invocations.Where(i => ResolvesTo(i, "EdgeMerge", "CollapseBatch")).ToList();
        Assert.NotEmpty(collapseCalls);
        Assert.All(collapseCalls, i =>
            Assert.Equal("EdgeOperationsStore", EnclosingMethod(i.Invocation, i.Model)?.ContainingType?.Name));

        var filterCalls = invocations.Where(i => ResolvesTo(i, "OrphanEdgeClassifier", "Filter")).ToList();
        var externalFilterCalls = filterCalls
            .Where(i => EnclosingMethod(i.Invocation, i.Model)?.ContainingType?.Name != "OrphanEdgeClassifier")
            .ToList();
        Assert.NotEmpty(externalFilterCalls);
        Assert.All(externalFilterCalls, i =>
        {
            var enclosing = EnclosingMethod(i.Invocation, i.Model);
            Assert.Equal("EdgeOperationsStore", enclosing?.ContainingType?.Name);
            Assert.Equal("FilterIndexEdges", enclosing?.Name);
        });
        Assert.All(filterCalls.Where(i => EnclosingMethod(i.Invocation, i.Model)?.ContainingType?.Name == "OrphanEdgeClassifier"),
            i => Assert.Equal("Filter", EnclosingMethod(i.Invocation, i.Model)?.Name));

        var incrementalSaveFiltered = invocations.Where(i =>
            i.File.EndsWith("IncrementalIndexer.cs", StringComparison.Ordinal)
            && ResolvesTo(i, "SqliteIndexStore", "SaveFilteredEdges")).ToList();
        var saveFilteredCall = Assert.Single(incrementalSaveFiltered);
        Assert.DoesNotContain(saveFilteredCall.Invocation.Ancestors(),
            ancestor => ancestor is ForEachStatementSyntax or ForEachVariableStatementSyntax or ForStatementSyntax or WhileStatementSyntax);

        Assert.Contains(invocations, i =>
            i.File.EndsWith("IndexRunner.cs", StringComparison.Ordinal)
            && ResolvesTo(i, "SqliteIndexStore", "FilterIndexEdges"));

        Assert.DoesNotContain(invocations.Where(i =>
                i.File.EndsWith("IncrementalIndexer.cs", StringComparison.Ordinal)
                || i.File.EndsWith("IndexRunner.cs", StringComparison.Ordinal)),
            i => Resolve(i.Invocation, i.Model) is { Name: "SaveEdges" });

        var typeSymbols = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Select(cls => models[cls.SyntaxTree.FilePath].GetDeclaredSymbol(cls))
            .OfType<INamedTypeSymbol>()
            .ToList();
        foreach (var typeName in new[] { "SqliteIndexStore", "EdgeOperationsStore" })
        {
            var type = Assert.Single(typeSymbols, symbol => symbol.Name == typeName);
            Assert.DoesNotContain(type.GetMembers(), member => member.Name == "DeleteOrphanEdges");
        }
    }

    [Fact]
    public void BoundedPreparationWork()
    {
        const string src = "T:Ns.Src|Asm";
        const string tgt = "T:Ns.Tgt|Asm";
        const string gone = "T:Ns.Gone|Asm";
        var smallRun = RunSyntheticSnapshot(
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
        static int CountStatements(SyntheticRun run, Func<string, bool> predicate) => run.Statements.Count(s => predicate(Normalize(s.Sql)));
        static void AssertBoundedTrace(SyntheticRun run, int expectedProjections)
        {
            Assert.Equal(1, CountStatements(run, sql => sql.Contains("SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = 's2' ORDER BY symbol_id", StringComparison.Ordinal)));
            Assert.Equal(1, CountStatements(run, sql => sql.Contains("SELECT node_id FROM snapshot_graph_nodes WHERE snapshot_id = 's1' ORDER BY rowid", StringComparison.Ordinal)));
            Assert.True(CountStatements(run, sql => sql.Contains("UNION SELECT e.edge_id FROM json_each(", StringComparison.Ordinal)) <= 1);
            Assert.DoesNotContain(run.Statements, s =>
            {
                var normalized = Normalize(s.Sql);
                return normalized.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                       && normalized.Contains("FROM snapshot_symbols", StringComparison.Ordinal)
                       && normalized.Contains("symbol_id = '", StringComparison.Ordinal);
            });
            var projectionCalls = CountStatements(run, sql => sql.Contains("UPDATE edges", StringComparison.Ordinal)
                && sql.Contains("FROM edge_sites AS winner", StringComparison.Ordinal));
            Assert.Equal(expectedProjections, projectionCalls);
        }
        AssertBoundedTrace(smallRun, 1);
        Assert.Equal(1, smallRun.Prepared.ReplacementBatch.Dropped.Total);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(2, store.GetEdges("s2").Count);
            Assert.Contains(store.GetEdges("s2"), e => e.SourceSymbolId == src && e.TargetSymbolId == tgt && e.SourceDocumentPath == "b.cs");
            Assert.Contains(store.GetEdges("s2"), e => e.SourceSymbolId == tgt && e.TargetSymbolId == src && e.SourceDocumentPath == "b.cs");
        }

        const string largeSrc = "large-src";
        const string largeTgt = "large-tgt";
        var largePath = Path.Combine(TestDir, "bounded-large.db");
        var largeOldEdges = new List<EdgeRecord>(5000);
        for (var i = 0; i < 2500; i++)
        {
            var kind = "K" + i.ToString(CultureInfo.InvariantCulture);
            largeOldEdges.Add(SyntheticSiteEdge(largeSrc, largeTgt, kind, Provenance.CompilerProved, "a.cs", i + 1, "v-in"));
            largeOldEdges.Add(SyntheticSiteEdge(largeSrc, largeTgt, kind, Provenance.CompilerProved, "b.cs", i + 1, "v-out"));
        }
        var largeRun = RunSyntheticSnapshot(
            ["a.cs", "b.cs", "decl.cs"],
            [largeSrc, largeTgt],
            [largeSrc, largeTgt],
            "decl.cs",
            ["a.cs"],
            [],
            seedOld: store => store.SaveEdges("s1", largeOldEdges),
            dbPath: largePath);
        AssertBoundedTrace(largeRun, 2);
        Assert.Equal(0, largeRun.Prepared.ReplacementBatch.Dropped.Total);
        using (var largeStore = OpenStore(largePath))
        {
            var largeEdges = largeStore.GetEdges("s2");
            Assert.Equal(2500, largeEdges.Count);
            Assert.All(largeEdges, e => Assert.Equal("b.cs", e.SourceDocumentPath));
        }

        var symbolIdsJson = JsonSerializer.Serialize(new[] { largeSrc });
        var edgeIdsJson = "[1]";
        var scopeJson = """["a.cs"]""";
        void AssertIndexedPlans(SqliteConnection connection)
        {
            _ = new EdgeOperationsStore(connection);
            var touchingPlan = QueryPlanFixture.Explain(
                connection,
                EdgeOperationsStore.EdgesTouchingSymbolsSql(),
                new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@symbolIds"] = symbolIdsJson });
            var siteCopyPlan = QueryPlanFixture.Explain(
                connection,
                EdgeOperationsStore.CopyCarriedEdgeSitesSql,
                new Dictionary<string, object>
                {
                    ["@fromSnapshotId"] = "s1",
                    ["@toSnapshotId"] = "s2",
                    ["@oldEdgeIds"] = edgeIdsJson,
                    ["@scopeDocumentPaths"] = scopeJson
                });
            var idMapPlan = QueryPlanFixture.Explain(
                connection,
                EdgeOperationsStore.CarriedEdgeIdMapSql,
                new Dictionary<string, object>
                {
                    ["@fromSnapshotId"] = "s1",
                    ["@toSnapshotId"] = "s2",
                    ["@oldEdgeIds"] = edgeIdsJson
                });
            var projectionPlan = QueryPlanFixture.Explain(
                connection,
                EdgeOperationsStore.ProjectEvidenceSql,
                new Dictionary<string, object> { ["@edgeIds"] = edgeIdsJson, ["@locatedOnly"] = true, ["@keepUnlocated"] = true });
            var allPlans = new[] { touchingPlan, siteCopyPlan, idMapPlan, projectionPlan };
            foreach (var plan in allPlans)
            {
                Assert.DoesNotContain(plan, detail => detail.Contains("SCAN edge_sites", StringComparison.Ordinal));
                Assert.DoesNotContain(plan, detail => detail.StartsWith("SCAN edges", StringComparison.Ordinal)
                    || detail.StartsWith("SCAN e ", StringComparison.Ordinal));
            }
            Assert.Contains(touchingPlan, detail => detail.StartsWith("SEARCH", StringComparison.Ordinal));
            Assert.Contains(siteCopyPlan, detail => detail.StartsWith("SEARCH es USING", StringComparison.Ordinal));
            Assert.Contains(idMapPlan, detail => detail.StartsWith("SEARCH", StringComparison.Ordinal));
            Assert.Contains(projectionPlan, detail => detail.StartsWith("SEARCH edge_sites USING", StringComparison.Ordinal));
        }
        using (var connection = TestDatabase.Open(largePath))
        {
            AssertIndexedPlans(connection);
            using var analyze = connection.CreateCommand();
            analyze.CommandText = "PRAGMA analysis_limit=1000; ANALYZE;";
            analyze.ExecuteNonQuery();
        }
        using (var statsConnection = TestDatabase.Open(largePath))
            AssertIndexedPlans(statsConnection);
    }

    [Fact]
    public void RetiredPayload()
    {
        const string source = "src";
        const string target = "tgt";
        const string kind = "MayDispatchTo";
        foreach (var retireFirst in new[] { true, false })
        {
            var path = Path.Combine(TestDir, $"retired-payload-{retireFirst}.db");
            var scopeDoc = retireFirst ? "a.cs" : "b.cs";
            var survivorDoc = retireFirst ? "b.cs" : "a.cs";
            var survivorLine = retireFirst ? 5 : 2;
            var survivorTuple = retireFirst ? "TB" : "TA";
            var survivorConstraint = retireFirst ? "R2" : "R1";
            var run = RunSyntheticSnapshot(
                ["a.cs", "b.cs", "x.cs"],
                [source, target],
                [source, target],
                "x.cs",
                [scopeDoc],
                [],
                seedOld: store =>
                {
                    store.SaveEdges("s1",
                    [
                        SyntheticSiteEdge(source, target, kind, Provenance.CompilerProved, "a.cs", 2, "old-1",
                            typeArgumentsJson: "[[\"TA\"]]", receiverTypeConstraintsJson: "[[\"R1\"]]"),
                        SyntheticSiteEdge(source, target, kind, Provenance.CompilerProved, "b.cs", 5, "old-2",
                            typeArgumentsJson: "[[\"TB\"]]", receiverTypeConstraintsJson: "[[\"R2\"]]")
                    ]);
                    var old = Assert.Single(store.GetEdges("s1"));
                    Assert.Equal("""[["TA"],["TB"]]""", old.TypeArgumentsJson);
                    Assert.Equal("""[["R1"],["R2"]]""", old.ReceiverTypeConstraintsJson);
                },
                dbPath: path);
            Assert.Contains(run.Events, e => e.Table == "edges" && e.Snapshot == "s2");
            using var store = OpenStore(path);
            var edge = Assert.Single(store.GetEdges("s2"));
            Assert.Equal($$"""[["{{survivorTuple}}"]]""", edge.TypeArgumentsJson);
            Assert.Equal($$"""[["{{survivorConstraint}}"]]""", edge.ReceiverTypeConstraintsJson);
            Assert.Equal(survivorDoc, edge.SourceDocumentPath);
            Assert.Equal(survivorLine, edge.SourceStartLine);
            var connection2 = WriteObserver.GetStoreConnection(store);
            using var sitesCmd = connection2.CreateCommand();
            sitesCmd.CommandText = """
                SELECT es.document_path, es.start_line, es.provenance, es.extractor_version, es.type_arguments_json, es.receiver_type_constraints_json
                FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                WHERE e.snapshot_id = 's2';
                """;
            using var sitesReader = sitesCmd.ExecuteReader();
            Assert.True(sitesReader.Read());
            Assert.Equal(survivorDoc, sitesReader.GetString(0));
            Assert.Equal(survivorLine, sitesReader.GetInt32(1));
            Assert.Equal(Provenance.CompilerProved, sitesReader.GetString(2));
            Assert.Equal(retireFirst ? "old-2" : "old-1", sitesReader.GetString(3));
            Assert.Equal($$"""[["{{survivorTuple}}"]]""", sitesReader.GetString(4));
            Assert.Equal($$"""[["{{survivorConstraint}}"]]""", sitesReader.GetString(5));
            Assert.False(sitesReader.Read());
            var oldEdge = Assert.Single(store.GetEdges("s1"));
            Assert.Equal("""[["TA"],["TB"]]""", oldEdge.TypeArgumentsJson);
            Assert.Equal("""[["R1"],["R2"]]""", oldEdge.ReceiverTypeConstraintsJson);
            using var oldSites = connection2.CreateCommand();
            oldSites.CommandText = """
                SELECT es.document_path, es.start_line, es.type_arguments_json, es.receiver_type_constraints_json
                FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                WHERE e.snapshot_id = 's1' ORDER BY es.document_path, es.start_line;
                """;
            using var oldReader = oldSites.ExecuteReader();
            var sites = new List<(string, int, string?, string?)>();
            while (oldReader.Read())
                sites.Add((oldReader.GetString(0), oldReader.GetInt32(1),
                    oldReader.IsDBNull(2) ? null : oldReader.GetString(2),
                    oldReader.IsDBNull(3) ? null : oldReader.GetString(3)));
            Assert.Equal(
                [("a.cs", 2, """[["TA"]]""", """[["R1"]]"""), ("b.cs", 5, """[["TB"]]""", """[["R2"]]""")],
                sites);
        }
    }

}
