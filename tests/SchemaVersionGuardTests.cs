using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;

namespace Lurp.Tests;

public sealed class SchemaVersionGuardTests : IDisposable
{
    private const int StaleVersion = 29;

    private readonly string _root;
    private readonly string _outputDir;
    private readonly string _dbPath;
    private readonly string _sourceDb;

    public SchemaVersionGuardTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lurp-schema-guard-{Guid.NewGuid():N}");
        _outputDir = Path.Combine(_root, "output");
        Directory.CreateDirectory(_outputDir);
        _dbPath = Path.Combine(_outputDir, "index.db");

        // Build a current-schema database, copy it, and downgrade the copy's marker to v29.
        _sourceDb = Path.Combine(_root, "source", "index.db");
        Directory.CreateDirectory(Path.GetDirectoryName(_sourceDb)!);
        new MigrationRunner(_sourceDb).RunMigrations();
        File.Copy(_sourceDb, _dbPath);

        using var connection = TestDatabase.Open(_dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM schema_metadata WHERE version > {StaleVersion};";
        command.ExecuteNonQuery();
    }

    // The constructor downgrades only the marker, so a test that needs a current database
    // takes a fresh copy of the source and never runs migrations on the downgraded one.
    private void UseCurrentSchemaDatabase() => File.Copy(_sourceDb, _dbPath, overwrite: true);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TestDatabase.DeleteDirectory(_root);
    }

    private string Message(int actualVersion)
    {
        var expected = MigrationRunner.LatestVersion;
        return actualVersion < expected
            ? $"ERROR: Index database at {_dbPath} uses schema v{actualVersion}; this Lurp needs v{expected}. Run 'lurp --mode=index' to update it."
            : $"ERROR: Index database at {_dbPath} uses schema v{actualVersion}, newer than this Lurp (v{expected}). Update Lurp.";
    }

    [Fact]
    public void CliReadMode_OnStaleSchema_FailsWithMessage_AndDoesNotMigrate()
    {
        var ex = Assert.Throws<CliExitException>(() =>
            GrepHandler.Run([$"--output-dir={_outputDir}", "--query=Foo"], new CapturingOutputSink()));

        Assert.Equal(Message(StaleVersion), ex.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public void McpSession_OnStaleSchema_FailsWithMessage_AndDoesNotMigrate()
    {
        var ex = Assert.Throws<CliExitException>(() =>
            McpSessionContext.Create([$"--output-dir={_outputDir}"]));

        Assert.Equal(Message(StaleVersion), ex.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task Status_OnStaleSchema_ReportsMismatch_AndDoesNotMigrate()
    {
        var sink = new CapturingOutputSink();
        await StatusHandler.Run([$"--output-dir={_outputDir}", "--json"], sink);

        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());

        using var doc = JsonDocument.Parse(sink.Stdout);
        Assert.Equal(StaleVersion, doc.RootElement.GetProperty("schema_version").GetInt32());
        Assert.True(doc.RootElement.GetProperty("schema_version_mismatch").GetBoolean());
        Assert.Contains("--mode=index", doc.RootElement.GetProperty("schema_version_note").GetString()!);
    }

    [Fact]
    public void CliReadMode_OnNewerSchema_FailsWithNewerMessage_AndDoesNotChangeIt()
    {
        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }

        var ex = Assert.Throws<CliExitException>(() =>
            GrepHandler.Run([$"--output-dir={_outputDir}", "--query=Foo"], new CapturingOutputSink()));

        Assert.Equal(Message(MigrationRunner.LatestVersion + 1), ex.Message);
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task CliIndex_OnNewerSchema_FailsWithTheReadModeMessage_AndDoesNotChangeIt()
    {
        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }

        var slnPath = Path.Combine(_root, "x.sln");
        File.WriteAllText(slnPath, string.Empty);

        var ex = await Assert.ThrowsAsync<CliExitException>(() =>
            IndexHandler.Run([$"--output-dir={_outputDir}", $"--solution={slnPath}"], new CapturingOutputSink()));

        Assert.Equal(Message(MigrationRunner.LatestVersion + 1), ex.Message);
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public void PinSnapshot_OnNewerSchema_FailsWithTheReadModeMessage_AndDoesNotChangeIt()
    {
        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }

        var ex = Assert.Throws<CliExitException>(() =>
            PinSnapshotHandler.Run([$"--output-dir={_outputDir}", "--clear"], new CapturingOutputSink()));

        Assert.Equal(Message(MigrationRunner.LatestVersion + 1), ex.Message);
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public void PinSnapshot_RejectedArgumentsOrSnapshotId_DoNotUpgradeStaleSchema()
    {
        var conflict = Assert.Throws<CliExitException>(() =>
            PinSnapshotHandler.Run([$"--output-dir={_outputDir}", "--snapshot=s1", "--clear"], new CapturingOutputSink()));
        Assert.Contains("--clear cannot be combined with --snapshot=<id>", conflict.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());

        var missingArgument = Assert.Throws<CliExitException>(() =>
            PinSnapshotHandler.Run([$"--output-dir={_outputDir}"], new CapturingOutputSink()));
        Assert.Contains("--snapshot=<id> is required", missingArgument.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());

        var missingSnapshot = Assert.Throws<CliExitException>(() =>
            PinSnapshotHandler.Run([$"--output-dir={_outputDir}", "--snapshot=no-such"], new CapturingOutputSink()));
        Assert.Equal("ERROR: snapshot 'no-such' not found.", missingSnapshot.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task McpIndex_OnNewerSchema_ReportsTheNewerMessage()
    {
        UseCurrentSchemaDatabase();
        const string snapshotId = "snap-index-guard";
        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.Open();
            store.SaveWorkspace("ws-guard", "gitroot", "solution.sln");
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshotId,
                WorkspaceId = "ws-guard",
                GitRoot = "gitroot",
                SolutionPath = "solution.sln",
                CreatedAtUtc = DateTime.UtcNow
            });
            store.MarkSnapshotComplete(snapshotId);
            store.Close();
        }

        var slnPath = Path.Combine(_root, "x.sln");
        File.WriteAllText(slnPath, string.Empty);
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}", $"--solution={slnPath}"]);

        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }

        var tool = new IndexTool(session, new McpIndexSessionState());
        using var startDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpIndex()));
        var opId = startDoc.RootElement.GetProperty("operation_id").GetString()!;

        JsonDocument? finalDoc = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15000)
        {
            var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpIndex(operation_id: opId)));
            if (doc.RootElement.GetProperty("status").GetString() != "running")
            {
                finalDoc = doc;
                break;
            }
            doc.Dispose();
            await Task.Delay(50);
        }

        Assert.NotNull(finalDoc);
        using (finalDoc)
        {
            Assert.Equal("failed", finalDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], finalDoc.RootElement.GetProperty("error").GetString());
            Assert.Equal("index_failed", finalDoc.RootElement.GetProperty("error_code").GetString());
        }
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task McpAdvancePin_OnStaleSchema_FailsWithMessage_AndKeepsOldStore()
    {
        UseCurrentSchemaDatabase();
        var snapshotId = "snap-guard";
        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.Open();
            store.SaveWorkspace("ws-guard", "gitroot", "solution.sln");
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshotId,
                WorkspaceId = "ws-guard",
                GitRoot = "gitroot",
                SolutionPath = "solution.sln",
                CreatedAtUtc = DateTime.UtcNow
            });
            store.MarkSnapshotComplete(snapshotId);
            store.Close();
        }

        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal(snapshotId, session.PinnedSnapshotId);

        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM schema_metadata WHERE version > {StaleVersion};";
            command.ExecuteNonQuery();
        }

        var ex = Assert.Throws<CliExitException>(() => session.AdvancePin("snap-other"));

        Assert.Equal(Message(StaleVersion), ex.Message);
        Assert.Equal(snapshotId, session.PinnedSnapshotId);
        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.OpenReadOnly();
            Assert.NotNull(store.GetLatestSnapshotId());
        }
    }

    [Fact]
    public async Task McpRefresh_OnNewerSchema_FailsWithMessage_AndDoesNotChangeIt()
    {
        UseCurrentSchemaDatabase();
        var snapshotId = "snap-refresh-guard";
        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.Open();
            store.SaveWorkspace("ws-guard", "gitroot", "solution.sln");
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshotId,
                WorkspaceId = "ws-guard",
                GitRoot = "gitroot",
                SolutionPath = "solution.sln",
                CreatedAtUtc = DateTime.UtcNow
            });
            store.MarkSnapshotComplete(snapshotId);
            store.Close();
        }

        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal(snapshotId, session.PinnedSnapshotId);

        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }

        var tool = new RefreshTool(session);
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpRefresh()));

        Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], ex.Message);
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
        Assert.Equal(snapshotId, session.PinnedSnapshotId);
    }

    [Fact]
    public async Task McpRetract_OnStaleSchema_FailsWithMessage_KeepsAnnotationAndSchema()
    {
        UseCurrentSchemaDatabase();
        var snapshotId = "snap-retract-guard";
        long annotationId;
        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.Open();
            store.SaveWorkspace("ws-guard", "gitroot", "solution.sln");
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshotId,
                WorkspaceId = "ws-guard",
                GitRoot = "gitroot",
                SolutionPath = "solution.sln",
                CreatedAtUtc = DateTime.UtcNow
            });
            store.MarkSnapshotComplete(snapshotId);
            store.SaveAnnotations(snapshotId, new[] { new AnnotationRecord("sym-guard", "note", "guard-v1") });
            annotationId = store.GetAnnotations(snapshotId).Single().AnnotationId;
            store.Close();
        }

        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal(snapshotId, session.PinnedSnapshotId);

        using (var connection = TestDatabase.Open(_dbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM schema_metadata WHERE version > {StaleVersion};";
            command.ExecuteNonQuery();
        }

        var tool = new RetractAnnotationTool(session);
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpRetractAnnotation(annotation_id: annotationId)));

        Assert.Equal(Message(StaleVersion)["ERROR: ".Length..], ex.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());

        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.Open();
            Assert.Contains(store.GetAnnotations(snapshotId), a => a.AnnotationId == annotationId);
            store.Close();
        }
    }

    private void SeedCompleteSnapshot(string snapshotId)
    {
        using var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.SaveWorkspace("ws-guard", "gitroot", "solution.sln");
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = snapshotId,
            WorkspaceId = "ws-guard",
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow
        });
        store.MarkSnapshotComplete(snapshotId);
        store.Close();
    }

    private void BumpSchemaAndRenameFqn(bool newer)
    {
        using var connection = TestDatabase.Open(_dbPath);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = newer
                ? $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');"
                : $"DELETE FROM schema_metadata WHERE version > {StaleVersion};";
            command.ExecuteNonQuery();
        }

        using var rename = connection.CreateCommand();
        rename.CommandText = "ALTER TABLE snapshot_symbols RENAME COLUMN fqn TO fqn_renamed_v60;";
        rename.ExecuteNonQuery();
    }

    private void RestoreSchemaAndFqn()
    {
        using var connection = TestDatabase.Open(_dbPath);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"DELETE FROM schema_metadata WHERE version > {MigrationRunner.LatestVersion};";
            command.ExecuteNonQuery();
        }

        using var rename = connection.CreateCommand();
        rename.CommandText = "ALTER TABLE snapshot_symbols RENAME COLUMN fqn_renamed_v60 TO fqn;";
        rename.ExecuteNonQuery();
    }

    [Fact]
    public async Task McpSyncRead_AfterNewerSchemaAndColumnRename_FailsWithSchemaMessageBeforeColumnRead()
    {
        UseCurrentSchemaDatabase();
        SeedCompleteSnapshot("snap-sync-guard");
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal("snap-sync-guard", session.PinnedSnapshotId);

        BumpSchemaAndRenameFqn(newer: true);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(symbol: "Foo", view: "summary")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], ex.Message);
        Assert.Equal(MigrationRunner.LatestVersion + 1, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task McpSyncRead_AfterOlderSchemaAndColumnRename_FailsWithSchemaMessageBeforeColumnRead()
    {
        UseCurrentSchemaDatabase();
        SeedCompleteSnapshot("snap-sync-guard");
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal("snap-sync-guard", session.PinnedSnapshotId);

        BumpSchemaAndRenameFqn(newer: false);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(symbol: "Foo", view: "summary")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal(Message(StaleVersion)["ERROR: ".Length..], ex.Message);
        Assert.Equal(StaleVersion, new MigrationRunner(_dbPath).GetCurrentSchemaVersion());
    }

    [Fact]
    public async Task McpAsyncStatus_AfterNewerSchemaAndColumnRename_FailsWithSchemaMessageBeforeFallback()
    {
        UseCurrentSchemaDatabase();
        SeedCompleteSnapshot("snap-async-guard");
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal("snap-async-guard", session.PinnedSnapshotId);

        BumpSchemaAndRenameFqn(newer: true);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            McpToolText.Of(await new StatusTool(session).LurpStatus(sections: "manifest")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], ex.Message);
    }

    [Fact]
    public async Task McpRead_WithMismatchedSnapshotId_AfterNewerSchema_FailsWithSchemaMessageBeforeMetadataLookup()
    {
        UseCurrentSchemaDatabase();
        SeedCompleteSnapshot("snap-guard-a");
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal("snap-guard-a", session.PinnedSnapshotId);
        SeedCompleteSnapshot("snap-guard-b");

        BumpSchemaAndRenameFqn(newer: true);

        var ex = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(symbol: "Foo", view: "summary", snapshot_id: "snap-guard-b")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], ex.Message);
    }

    [Fact]
    public async Task McpDiff_WithExplicitPair_AfterNewerSchemaAndColumnRename_FailsWithSchemaMessage()
    {
        UseCurrentSchemaDatabase();
        SeedCompleteSnapshot("snap-diff-a");
        SeedCompleteSnapshot("snap-diff-b");
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);

        BumpSchemaAndRenameFqn(newer: true);

        var ex = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(new DiffTool(session).LurpDiff(from_snapshot: "snap-diff-a", to_snapshot: "snap-diff-b")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], ex.Message);
    }

    [Fact]
    public async Task McpRefresh_WithPrunedPin_AfterNewerSchema_FailsWithSchemaMessage_ThenRecoversWhenSchemaRestored()
    {
        UseCurrentSchemaDatabase();
        SeedCompleteSnapshot("snap-refresh-a");
        await using var session = McpSessionContext.Create([$"--output-dir={_outputDir}"]);
        Assert.Equal("snap-refresh-a", session.PinnedSnapshotId);
        SeedCompleteSnapshot("snap-refresh-b");

        using (var store = new SqliteIndexStore(_dbPath))
        {
            store.Open();
            store.DeleteSnapshotData("snap-refresh-a");
            store.Close();
        }

        BumpSchemaAndRenameFqn(newer: true);

        var tool = new RefreshTool(session);
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpRefresh()));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal(Message(MigrationRunner.LatestVersion + 1)["ERROR: ".Length..], ex.Message);
        Assert.Equal("snap-refresh-a", session.PinnedSnapshotId);

        RestoreSchemaAndFqn();

        using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpRefresh(ack: "snap-refresh-b")));
        Assert.Equal("snap-refresh-b", session.PinnedSnapshotId);
        Assert.True(doc.RootElement.GetProperty("pinned").GetBoolean());
        Assert.Equal("snap-refresh-b", doc.RootElement.GetProperty("new_snapshot_id").GetString());
    }

    [Fact]
    public void McpSession_WithoutDatabase_FailsWithNotFoundMessage()
    {
        var emptyDir = Path.Combine(_root, "empty-output");
        Directory.CreateDirectory(emptyDir);

        var ex = Assert.Throws<CliExitException>(() =>
            McpSessionContext.Create([$"--output-dir={emptyDir}"]));

        Assert.Equal($"ERROR: Index database not found at {Path.Combine(Path.GetFullPath(emptyDir), "index.db")}", ex.Message);
    }
}
