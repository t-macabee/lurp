using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests.Mcp;

public sealed class McpIndexTests : IntegrationTestBase
{
    private async Task<string> IndexInitialAsync()
    {
        return await IndexFullAsync("IndexProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace IndexProj { public class A { public void Foo() {} } }"
        });
    }

    private static JsonDocument Parse(string json) => JsonDocument.Parse(json);

    private static string GetString(JsonElement el, string name) => el.GetProperty(name).GetString()!;

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("", false)]
    public async Task MissingOrEmptyOperationId_IsRejectedWithoutStarting(string? operationId, bool cancel)
    {
        await IndexInitialAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);
        string? startedId = null;
        try
        {
            var error = Assert.Throws<McpProtocolException>(() =>
            {
                using var result = Parse(McpToolText.Of(tool.LurpIndex(operation_id: operationId, cancel: cancel)));
                startedId = GetString(result.RootElement, "operation_id");
            });
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Null(state.RunningOperationId);
        }
        finally
        {
            if (startedId != null)
                using (await WaitForCompletionAsync(tool, startedId)) { }
        }
    }

    [Fact]
    public async Task Progress_KeepsOnlyTheLast500Lines_WithOffsetMetadata()
    {
        await IndexInitialAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);
        using var cts = new CancellationTokenSource();
        var op = state.TryStart("progress-op", cts, session.ActiveSnapshotId);
        Assert.NotNull(op);
        for (var i = 0; i < 503; i++)
            op!.AppendProgress(i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var doc = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op")));
        var progress = doc.RootElement.GetProperty("progress").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(500, progress.Length);
        Assert.Equal("3", progress[0]);
        Assert.Equal("502", progress[^1]);
        Assert.True(doc.RootElement.TryGetProperty("progress_offset", out var progressOffset), "poll must report progress_offset");
        Assert.Equal(3, progressOffset.GetInt64());
        Assert.True(doc.RootElement.TryGetProperty("next_progress_offset", out var nextOffset), "poll must report next_progress_offset");
        Assert.Equal(503, nextOffset.GetInt64());
        Assert.True(doc.RootElement.TryGetProperty("progress_omitted", out var omitted), "poll must report progress_omitted");
        Assert.Equal(3, omitted.GetInt64());
        AssertOperationShape(doc.RootElement);

        using (var at501 = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 501))))
        {
            AssertOperationShape(at501.RootElement);
            var lines = at501.RootElement.GetProperty("progress").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(2, lines.Length);
            Assert.Equal("501", lines[0]);
            Assert.Equal("502", lines[1]);
            Assert.Equal(501, at501.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(503, at501.RootElement.GetProperty("next_progress_offset").GetInt64());
            Assert.Equal(0, at501.RootElement.GetProperty("progress_omitted").GetInt64());
        }

        using (var atEnd = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 503))))
        {
            Assert.Empty(atEnd.RootElement.GetProperty("progress").EnumerateArray());
            Assert.Equal(503, atEnd.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(503, atEnd.RootElement.GetProperty("next_progress_offset").GetInt64());
            Assert.Equal(0, atEnd.RootElement.GetProperty("progress_omitted").GetInt64());
        }

        using (var repeated = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 501))))
        using (var again = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 501))))
            Assert.Equal(repeated.RootElement.GetRawText(), again.RootElement.GetRawText());

        using (var fromZero = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 0))))
        {
            Assert.Equal(doc.RootElement.GetProperty("progress").GetRawText(), fromZero.RootElement.GetProperty("progress").GetRawText());
            Assert.Equal(3, fromZero.RootElement.GetProperty("progress_omitted").GetInt64());
            Assert.Equal(3, fromZero.RootElement.GetProperty("progress_offset").GetInt64());
        }

        var negative = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: -1)));
        Assert.Equal(McpErrorCode.InvalidParams, negative.ErrorCode);
        Assert.Equal("progress_offset must be a non-negative integer.", negative.Message);

        var beyond = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 504)));
        Assert.Equal(McpErrorCode.InvalidParams, beyond.ErrorCode);
        Assert.Equal("progress_offset 504 is beyond the next progress position 503.", beyond.Message);

        var unknown = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(operation_id: "no-such-op")));
        Assert.Equal("unknown operation_id 'no-such-op'.", unknown.Message);
        var unknownCancel = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(operation_id: "no-such-op", cancel: true, progress_offset: 0)));
        Assert.Equal("unknown operation_id 'no-such-op'.", unknownCancel.Message);

        var onStart = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(strategy: "full", progress_offset: 0)));
        Assert.Equal(McpErrorCode.InvalidParams, onStart.ErrorCode);
        Assert.Equal("progress_offset requires an operation_id.", onStart.Message);
        Assert.Same(op, state.Current);

        var invalidCancel = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", cancel: true, progress_offset: 504)));
        Assert.Equal(McpErrorCode.InvalidParams, invalidCancel.ErrorCode);
        Assert.False(cts.IsCancellationRequested);
        using (var afterInvalidCancel = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op"))))
            Assert.False(afterInvalidCancel.RootElement.GetProperty("cancel_requested").GetBoolean());

        using (var cancelling = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", cancel: true, progress_offset: 503))))
        {
            AssertOperationShape(cancelling.RootElement);
            Assert.Equal("running", GetString(cancelling.RootElement, "status"));
            Assert.True(cancelling.RootElement.GetProperty("cancel_requested").GetBoolean());
            Assert.Empty(cancelling.RootElement.GetProperty("progress").EnumerateArray());
            Assert.Equal(503, cancelling.RootElement.GetProperty("next_progress_offset").GetInt64());
        }
        Assert.True(cts.IsCancellationRequested);

        op!.Cancel();
        using var terminal = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-op")));
        AssertOperationShape(terminal.RootElement);
        Assert.Equal("cancelled", GetString(terminal.RootElement, "status"));
        Assert.Equal(503, terminal.RootElement.GetProperty("next_progress_offset").GetInt64());
        Assert.Equal(3, terminal.RootElement.GetProperty("progress_offset").GetInt64());
        Assert.Equal(3, terminal.RootElement.GetProperty("progress_omitted").GetInt64());
    }

    [Fact]
    public async Task Progress_ExactCapacityMultipleWrapsAndTerminalStates()
    {
        await IndexInitialAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);

        using var ctsA = new CancellationTokenSource();
        var opA = state.TryStart("op-a", ctsA, session.ActiveSnapshotId)!;
        for (var i = 0; i < 500; i++)
            opA.AppendProgress(i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using (var exact = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-a"))))
        {
            var lines = exact.RootElement.GetProperty("progress").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(500, lines.Length);
            Assert.Equal("0", lines[0]);
            Assert.Equal("499", lines[^1]);
            Assert.Equal(0, exact.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(500, exact.RootElement.GetProperty("next_progress_offset").GetInt64());
            Assert.Equal(0, exact.RootElement.GetProperty("progress_omitted").GetInt64());
        }

        opA.AppendProgress("500");
        using (var overByOne = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-a"))))
        {
            var lines = overByOne.RootElement.GetProperty("progress").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(500, lines.Length);
            Assert.Equal("1", lines[0]);
            Assert.Equal("500", lines[^1]);
            Assert.Equal(1, overByOne.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(501, overByOne.RootElement.GetProperty("next_progress_offset").GetInt64());
            Assert.Equal(1, overByOne.RootElement.GetProperty("progress_omitted").GetInt64());
        }

        for (var i = 501; i < 1203; i++)
            opA.AppendProgress(i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using (var wrapped = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-a"))))
        {
            var lines = wrapped.RootElement.GetProperty("progress").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(500, lines.Length);
            Assert.Equal("703", lines[0]);
            Assert.Equal("1202", lines[^1]);
            Assert.Equal(703, wrapped.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(1203, wrapped.RootElement.GetProperty("next_progress_offset").GetInt64());
            Assert.Equal(703, wrapped.RootElement.GetProperty("progress_omitted").GetInt64());
        }

        using (var atOldest = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-a", progress_offset: 703))))
        {
            Assert.Equal(703, atOldest.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(0, atOldest.RootElement.GetProperty("progress_omitted").GetInt64());
            Assert.Equal(500, atOldest.RootElement.GetProperty("progress").GetArrayLength());
        }

        opA.Complete("snapshot-a");
        using (var completed = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-a", progress_offset: 1203))))
        {
            AssertOperationShape(completed.RootElement);
            Assert.Equal("completed", GetString(completed.RootElement, "status"));
            Assert.Empty(completed.RootElement.GetProperty("progress").EnumerateArray());
            Assert.Equal(1203, completed.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(1203, completed.RootElement.GetProperty("next_progress_offset").GetInt64());
        }

        using var ctsB = new CancellationTokenSource();
        var opB = state.TryStart("op-b", ctsB, session.ActiveSnapshotId)!;
        opB.AppendProgress("only line");
        opB.Fail("boom", "index_failed", new { message = "boom" });
        using (var failed = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-b"))))
        {
            AssertOperationShape(failed.RootElement);
            Assert.Equal("failed", GetString(failed.RootElement, "status"));
            var failedLines = failed.RootElement.GetProperty("progress").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Single(failedLines);
            Assert.Equal("only line", failedLines[0]);
            Assert.Equal(0, failed.RootElement.GetProperty("progress_offset").GetInt64());
            Assert.Equal(1, failed.RootElement.GetProperty("next_progress_offset").GetInt64());
            Assert.Equal(0, failed.RootElement.GetProperty("progress_omitted").GetInt64());
        }

        using var ctsC = new CancellationTokenSource();
        var opC = state.TryStart("op-c", ctsC, session.ActiveSnapshotId)!;
        opC.Cancel();
        using var cancelled = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "op-c", progress_offset: 0)));
        AssertOperationShape(cancelled.RootElement);
        Assert.Equal("cancelled", GetString(cancelled.RootElement, "status"));
        Assert.Empty(cancelled.RootElement.GetProperty("progress").EnumerateArray());
        Assert.Equal(0, cancelled.RootElement.GetProperty("progress_offset").GetInt64());
        Assert.Equal(0, cancelled.RootElement.GetProperty("next_progress_offset").GetInt64());
        Assert.Equal(0, cancelled.RootElement.GetProperty("progress_omitted").GetInt64());
    }

    [Fact]
    public async Task Progress_ParallelAppendsAndPollsStayCoherent()
    {
        await IndexInitialAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);
        using var cts = new CancellationTokenSource();
        var op = state.TryStart("progress-parallel", cts, session.ActiveSnapshotId)!;
        for (var i = 0; i < 10; i++)
            op.AppendProgress("seed");

        using var pollingDone = new CancellationTokenSource();
        var poller = Task.Run(() =>
        {
            while (!pollingDone.IsCancellationRequested)
            {
                using var doc = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-parallel")));
                var progress = doc.RootElement.GetProperty("progress");
                var first = doc.RootElement.GetProperty("progress_offset").GetInt64();
                var next = doc.RootElement.GetProperty("next_progress_offset").GetInt64();
                Assert.True(progress.GetArrayLength() <= 500);
                Assert.Equal(next, first + progress.GetArrayLength());
                Assert.Equal(first, doc.RootElement.GetProperty("progress_omitted").GetInt64());
            }
        });

        var appenders = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 250; i++)
                op.AppendProgress("line");
        })).ToArray();
        await Task.WhenAll(appenders);
        pollingDone.Cancel();
        await poller;

        using var final = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-parallel")));
        Assert.Equal(500, final.RootElement.GetProperty("progress").GetArrayLength());
        Assert.Equal(510, final.RootElement.GetProperty("progress_offset").GetInt64());
        Assert.Equal(1010, final.RootElement.GetProperty("next_progress_offset").GetInt64());
        Assert.Equal(510, final.RootElement.GetProperty("progress_omitted").GetInt64());

        using var tail = Parse(McpToolText.Of(tool.LurpIndex(operation_id: "progress-parallel", progress_offset: 1010)));
        Assert.Empty(tail.RootElement.GetProperty("progress").EnumerateArray());
        Assert.Equal(1010, tail.RootElement.GetProperty("next_progress_offset").GetInt64());
    }

    private static async Task<string> StartAndWaitAsync(IndexTool tool, Func<CallToolResult> start)
    {
        using var startDoc = Parse(McpToolText.Of(start()));
        var operationId = GetString(startDoc.RootElement, "operation_id");
        using var finalDoc = await WaitForCompletionAsync(tool, operationId);
        Assert.Equal("completed", GetString(finalDoc.RootElement, "status"));
        return GetString(finalDoc.RootElement, "result_snapshot_id");
    }

    [Fact]
    public async Task LurpIndex_DefaultSkipsAnalyzers_WithAnalyzersRunsThem_AndConflictIsRejected()
    {
        CreateProject("AnalyzerMcp", new Dictionary<string, string>
        {
            ["Service.cs"] = """
                namespace AnalyzerMcp;
                public class Service
                {
                    private int ComputeConstant() => 42;
                    public int Run() { int unused; return ComputeConstant(); }
                }
                """
        }, msbuildProperties: new Dictionary<string, string>
        {
            ["AnalysisMode"] = "All",
            ["EnableNETAnalyzers"] = "true",
            ["AnalysisLevel"] = "latest"
        });

        IndexedDirFixture.Create(1, stalePin: false, out _, out _, outputDir: TestDir);
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);

        foreach (var (withAnalyzers, skipAnalyzers) in new (bool?, bool?)[]
                 {
                     (true, true), (false, false), (true, false), (false, true)
                 })
        {
            var error = Assert.Throws<McpProtocolException>(() =>
                McpToolText.Of(tool.LurpIndex(with_analyzers: withAnalyzers, skip_analyzers: skipAnalyzers)));
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Equal("with_analyzers and skip_analyzers cannot be combined.", error.Message);
        }

        var defaultId = await StartAndWaitAsync(tool, () => tool.LurpIndex(strategy: "full"));
        using (var store = OpenStore(DbPath))
        {
            Assert.True(store.LoadSnapshotMetadata(defaultId)!.AnalyzersSkipped);
            var diagnostics = store.GetDiagnostics(defaultId);
            Assert.Contains(diagnostics, d => d.Id == "CS0168");
            Assert.DoesNotContain(diagnostics, d => d.Id == "CA1822");
        }

        var withId = await StartAndWaitAsync(tool, () => tool.LurpIndex(with_analyzers: true));
        Assert.NotEqual(defaultId, withId);
        using (var store = OpenStore(DbPath))
        {
            Assert.False(store.LoadSnapshotMetadata(withId)!.AnalyzersSkipped);
            var diagnostics = store.GetDiagnostics(withId);
            Assert.Contains(diagnostics, d => d.Id == "CS0168");
            Assert.Contains(diagnostics, d => d.Id == "CA1822");
        }

        var withFalseId = await StartAndWaitAsync(tool, () => tool.LurpIndex(with_analyzers: false));
        Assert.Equal(defaultId, withFalseId);
        var skipTrueId = await StartAndWaitAsync(tool, () => tool.LurpIndex(skip_analyzers: true));
        Assert.Equal(defaultId, skipTrueId);
        var skipFalseId = await StartAndWaitAsync(tool, () => tool.LurpIndex(skip_analyzers: false));
        Assert.Equal(withId, skipFalseId);
    }

    private static async Task<JsonDocument> WaitForCompletionAsync(IndexTool tool, string operationId, int timeoutMs = 60000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var json = McpToolText.Of(tool.LurpIndex(operation_id: operationId));
            var doc = Parse(json);
            var status = GetString(doc.RootElement, "status");
            if (status != "running")
                return doc;
            doc.Dispose();
            await Task.Delay(250);
        }
        throw new TimeoutException($"operation {operationId} did not finish within {timeoutMs}ms");
    }

    [Fact]
    public async Task Run_Completes_And_NewSnapshotAppears()
    {
        var snapshot1 = await IndexInitialAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);

        // Modify source so incremental will see a change — add a new project.
        CreateProject("IndexProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace IndexProj2 { public class B { public void Bar() {} } }"
        });

        var jsonStart = McpToolText.Of(tool.LurpIndex(strategy: "incremental"));
        using var startDoc = Parse(jsonStart);
        Assert.Equal("running", GetString(startDoc.RootElement, "status"));
        var opId = GetString(startDoc.RootElement, "operation_id");
        Assert.False(string.IsNullOrEmpty(opId));

        using var finalDoc = await WaitForCompletionAsync(tool, opId);
        var finalStatus = GetString(finalDoc.RootElement, "status");
        Assert.Equal("completed", finalStatus);
        var newSnapshotId = finalDoc.RootElement.TryGetProperty("result_snapshot_id", out var rs) ? rs.GetString() : null;
        Assert.False(string.IsNullOrEmpty(newSnapshotId));
        Assert.NotEqual(snapshot1, newSnapshotId);

        using var checkStore = OpenStore(DbPath);
        var latest = checkStore.GetLatestSnapshotId();
        Assert.Equal(newSnapshotId, latest);
        Assert.Equal(newSnapshotId, checkStore.GetSelectedLatestSnapshotId());
        var ids = checkStore.GetSymbolIdsInSnapshot(newSnapshotId!);
        Assert.NotEmpty(ids);
        var search = new SearchTool(session);
        using var readDoc = Parse(McpToolText.Of(search.LurpSearch(query: "B")));
        Assert.Equal(newSnapshotId, GetString(readDoc.RootElement, "snapshot_id"));
        Assert.Equal(snapshot1, readDoc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
        Assert.Equal(newSnapshotId, readDoc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        Assert.Equal(newSnapshotId, session.ActiveSnapshotId);
    }

    [Fact]
    public async Task SecondCall_WhileRunning_IsRejected_WithInvalidParams()
    {
        var snapshot1 = await IndexInitialAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);

        CreateProject("IndexProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace IndexProj2 { public class B { public void Bar() {} } }"
        });

        var json1 = McpToolText.Of(tool.LurpIndex(strategy: "incremental"));
        using var doc1 = Parse(json1);
        var opId1 = GetString(doc1.RootElement, "operation_id");

        // Second call while first is running must be rejected with -32602 (InvalidParams).
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(strategy: "full")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("already running", ex.Message);

        // Cleanup: wait for first to finish so test temp dir can be deleted.
        using var final = await WaitForCompletionAsync(tool, opId1);
        Assert.Equal("completed", GetString(final.RootElement, "status"));
        using var advanced = Parse(McpToolText.Of(new SearchTool(session).LurpSearch(query: "B")));
        Assert.Equal(GetString(final.RootElement, "result_snapshot_id"), GetString(advanced.RootElement, "snapshot_id"));
    }

    [Fact]
    public async Task Cancel_MidRun_ReturnsRunningWithCancelRequested_ThenTransitionsToCancelled()
    {
        CreateProject("IndexProj", new Dictionary<string, string> { ["A.cs"] = "namespace IndexProj; public class A {}" });
        IndexedDirFixture.Create(1, stalePin: false, out _, out var snapshot1, outputDir: TestDir);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var state = new McpIndexSessionState();
        using var gatedStore = new GatedStoreFactory();
        var tool = new IndexTool(session, state, gatedStore.Create);

        var jsonStart = McpToolText.Of(tool.LurpIndex(strategy: "full"));
        using var startDoc = Parse(jsonStart);
        AssertOperationShape(startDoc.RootElement);
        var opId = GetString(startDoc.RootElement, "operation_id");

        // The run is held inside the background task before IndexRunner starts, so it is
        // still exactly 'running' when the cancel request arrives: no race, no sleep.
        Assert.True(gatedStore.WaitForEntered(TimeSpan.FromSeconds(30)),
            "the background index never reached the store factory, so the run was not in flight");

        // Request cancellation via operation_id.
        using (var cancelDoc = Parse(McpToolText.Of(tool.LurpIndex(operation_id: opId, cancel: true))))
        {
            AssertOperationShape(cancelDoc.RootElement);
            Assert.Equal("running", GetString(cancelDoc.RootElement, "status"));
            Assert.True(cancelDoc.RootElement.GetProperty("cancel_requested").GetBoolean());
            Assert.Equal(JsonValueKind.Null, cancelDoc.RootElement.GetProperty("finished_at_utc").ValueKind);
        }

        gatedStore.Release();

        // Wait for terminal state.
        using var finalDoc = await WaitForCompletionAsync(tool, opId, timeoutMs: 30000);
        Assert.Equal("cancelled", GetString(finalDoc.RootElement, "status"));
        Assert.True(finalDoc.RootElement.GetProperty("cancel_requested").GetBoolean());
        Assert.Equal(JsonValueKind.String, finalDoc.RootElement.GetProperty("finished_at_utc").ValueKind);
        using var terminalCancel = Parse(McpToolText.Of(tool.LurpIndex(operation_id: opId, cancel: true)));
        Assert.Equal(finalDoc.RootElement.GetRawText(), terminalCancel.RootElement.GetRawText());

        // Snapshot-immutability: the cancelled run wrote no new snapshot and advanced no pin.
        using var store = OpenStore(DbPath);
        Assert.Equal(snapshot1, store.GetLatestSnapshotId());
        Assert.Equal(snapshot1, session.ActiveSnapshotId);

        var workspaceId = store.LoadSnapshot(snapshot1)!.WorkspaceId;
        var completeSnapshots = store.GetSnapshotIds(workspaceId);
        Assert.True(completeSnapshots.Count == 1 && completeSnapshots[0] == snapshot1,
            $"a cancelled run must not leave a second complete snapshot; complete snapshots: [{string.Join(", ", completeSnapshots)}]");
    }

    [Fact]
    public async Task IndexTool_WithDatabasePin_ReportsBuiltSnapshotId()
    {
        var snapshotA = await IndexInitialAsync();
        CreateProject("IndexProj2", new Dictionary<string, string> { ["B.cs"] = "namespace IndexProj2; public class B {}" });
        var snapshotB = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshotA, snapshotB);
        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshotA);

        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        CreateProject("IndexProj3", new Dictionary<string, string> { ["C.cs"] = "namespace IndexProj3; public class C {}" });
        var tool = new IndexTool(session, new McpIndexSessionState());
        using var start = Parse(McpToolText.Of(tool.LurpIndex(strategy: "full")));
        Assert.Equal(snapshotA, GetString(start.RootElement, "previous_snapshot_id"));
        Assert.Empty(start.RootElement.GetProperty("progress").EnumerateArray());
        using var final = await WaitForCompletionAsync(tool, GetString(start.RootElement, "operation_id"));
        Assert.Equal("completed", GetString(final.RootElement, "status"));

        using var check = OpenStore(DbPath);
        var snapshotC = check.GetSelectedLatestSnapshotId();
        Assert.NotNull(snapshotC);
        Assert.NotEqual(snapshotA, snapshotC);
        Assert.NotEqual(snapshotB, snapshotC);
        Assert.Equal(snapshotC, GetString(final.RootElement, "result_snapshot_id"));
        Assert.Equal(snapshotA, GetString(final.RootElement, "previous_snapshot_id"));
        Assert.Contains(final.RootElement.GetProperty("progress").EnumerateArray(),
            line => line.GetString()!.EndsWith($"snapshot: {snapshotC}", StringComparison.Ordinal));
        Assert.Equal(snapshotA, check.GetPinnedSnapshot(check.LoadSnapshot(snapshotA)!.WorkspaceId)?.PinnedSnapshotId);
        Assert.Equal(snapshotA, session.ActiveSnapshotId);
        using var status = Parse(McpToolText.Of(await new StatusTool(session).LurpStatus()));
        Assert.Equal(snapshotA, GetString(status.RootElement, "snapshot_id"));
        Assert.False(status.RootElement.TryGetProperty("snapshot_updated", out _));
    }

    [Fact]
    public async Task Serve_Index_CancelOverStdio_KeepsOneShape()
    {
        var initial = await IndexInitialAsync();
        // Use a new identity so the forced run cannot replace the original snapshot in place.
        WriteFile("IndexProj", "A.cs", "namespace IndexProj; public class A { public void Bar() {} }");
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools",
            $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("test", timeout);

        async Task<JsonElement> CallAsync(object arguments, CancellationToken deadline)
        {
            var reply = await server.Client.SendAsync("tools/call", new { name = "lurp_index", arguments }, timeout)
                .WaitAsync(deadline);
            var content = Assert.Single(reply.GetProperty("result").GetProperty("content").EnumerateArray());
            using var json = Parse(GetString(content, "text"));
            AssertOperationShape(json.RootElement);
            return json.RootElement.Clone();
        }

        using var deadline = new CancellationTokenSource(timeout);
        var start = await CallAsync(new { strategy = "full", force = true }, deadline.Token);
        Assert.Equal("running", GetString(start, "status"));
        Assert.False(start.GetProperty("cancel_requested").GetBoolean());
        var operation_id = GetString(start, "operation_id");
        var cancel = await CallAsync(new { operation_id, cancel = true }, deadline.Token);

        JsonElement final;
        do
        {
            final = await CallAsync(new { operation_id }, deadline.Token);
            if (GetString(final, "status") == "running")
                await Task.Delay(100, deadline.Token);
        }
        while (GetString(final, "status") == "running");

        var status = GetString(final, "status");
        Assert.True(status is "cancelled" or "completed", $"Unexpected operation state: {final}");
        var wasRunning = GetString(cancel, "status") == "running";
        Assert.Equal(wasRunning, cancel.GetProperty("cancel_requested").GetBoolean());
        Assert.Equal(wasRunning, final.GetProperty("cancel_requested").GetBoolean());
        Assert.Equal(JsonValueKind.String, final.GetProperty("finished_at_utc").ValueKind);
        if (status == "cancelled")
        {
            Assert.Equal(JsonValueKind.Null, final.GetProperty("result_snapshot_id").ValueKind);
            using var store = OpenStore(DbPath);
            Assert.Equal(initial, store.GetSelectedLatestSnapshotId());
        }
    }

    [Fact]
    public async Task Index_UnreadableWorkspace_ErrorDataIsTheReasonPayload()
    {
        await IndexInitialAsync();
        var solutionDir = Path.Combine(TestDir, "unreadable");
        WriteUnreadableSolution(solutionDir);
        var solution = Path.Combine(solutionDir, "Test.slnx");
        try
        {
            // Serve needs a complete snapshot at startup. Seed the store with the readable fixture above.
            await using var session = McpSessionContext.Create([$"--solution={solution}", $"--output-dir={TestDir}"]);
            var tool = new IndexTool(session, new McpIndexSessionState());
            using var start = Parse(McpToolText.Of(tool.LurpIndex(strategy: "full")));
            using var final = await WaitForCompletionAsync(tool, GetString(start.RootElement, "operation_id"));
            Assert.Equal("failed", GetString(final.RootElement, "status"));
            Assert.Equal("workspace_unreadable", GetString(final.RootElement, "error_code"));
            var data = final.RootElement.GetProperty("error_data");
            string[] reasonKeys = ["reason_code", "message", "remediation"];
            Assert.Equal(reasonKeys, data.EnumerateObject().Select(p => p.Name));
            Assert.Equal("workspace_unreadable", GetString(data, "reason_code"));
            Assert.Equal(GetString(final.RootElement, "error"), GetString(data, "message"));
            Assert.Contains("dotnet restore", GetString(data, "remediation"));
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(solution);
        }
    }

    [Fact]
    public async Task Index_MalformedSolution_RemediationNamesSolution()
    {
        await IndexInitialAsync();
        File.WriteAllText(SolutionPath, "<NotASolution />");
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var tool = new IndexTool(session, new McpIndexSessionState());

        using var start = Parse(McpToolText.Of(tool.LurpIndex(strategy: "full")));
        using var final = await WaitForCompletionAsync(tool, GetString(start.RootElement, "operation_id"));

        Assert.Equal("failed", GetString(final.RootElement, "status"));
        Assert.Equal("workspace_unreadable", GetString(final.RootElement, "error_code"));
        var remediation = GetString(final.RootElement.GetProperty("error_data"), "remediation");
        Assert.Contains(SolutionPath, remediation);
    }

    private static readonly string[] OperationKeys =
    [
        "operation_id", "status", "started_at_utc", "finished_at_utc", "progress", "error",
        "error_code", "error_data", "result_snapshot_id", "previous_snapshot_id", "cancel_requested",
        "progress_offset", "next_progress_offset", "progress_omitted"
    ];

    private static void AssertOperationShape(JsonElement operation) =>
        Assert.Equal(OperationKeys, operation.EnumerateObject().Select(p => p.Name));

    [Fact]
    public async Task Read_AfterCompletion_AutoAdvancesSnapshot_AndEmitsTransitionOnce()
    {
        var snapshot1 = await IndexInitialAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var state = new McpIndexSessionState();
        var indexTool = new IndexTool(session, state);

        CreateProject("IndexProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace IndexProj2 { public class B { public void Bar() {} } }"
        });

        var jsonStart = McpToolText.Of(indexTool.LurpIndex(strategy: "incremental"));
        using var startDoc = Parse(jsonStart);
        var opId = GetString(startDoc.RootElement, "operation_id");

        using var finalDoc = await WaitForCompletionAsync(indexTool, opId);
        Assert.Equal("completed", GetString(finalDoc.RootElement, "status"));
        var newId = GetString(finalDoc.RootElement, "result_snapshot_id");
        Assert.NotEqual(snapshot1, newId);
        Assert.Equal(snapshot1, session.ActiveSnapshotId);

        var search = new SearchTool(session);
        using (var firstDoc = Parse(McpToolText.Of(search.LurpSearch(query: "B"))))
        {
            Assert.Equal(newId, GetString(firstDoc.RootElement, "snapshot_id"));
            Assert.Equal(snapshot1, firstDoc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(newId, firstDoc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(newId, session.ActiveSnapshotId);
        using (var secondDoc = Parse(McpToolText.Of(search.LurpSearch(query: "B"))))
        {
            Assert.Equal(newId, GetString(secondDoc.RootElement, "snapshot_id"));
            Assert.False(secondDoc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
    }

    [Fact]
    public async Task OtherTools_KeepAnswering_FromPreviousSnapshot_WhileRunIsActive()
    {
        var snapshot1 = await IndexInitialAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var state = new McpIndexSessionState();

        string symbolId;
        string docPath;
        using (var store = OpenStore(DbPath))
        {
            symbolId = store.GetSymbolIdsInSnapshot(snapshot1).First();
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();
        }

        CreateProject("IndexProj3", new Dictionary<string, string>
        {
            ["C.cs"] = "namespace IndexProj3 { public class C { public void Baz() {} } }"
        });

        using var gatedStore = new GatedStoreFactory();
        var indexTool = new IndexTool(session, state, gatedStore.Create);
        using var startDoc = Parse(McpToolText.Of(indexTool.LurpIndex(strategy: "full")));
        var opId = GetString(startDoc.RootElement, "operation_id");

        Assert.True(gatedStore.WaitForEntered(TimeSpan.FromSeconds(30)),
            "the background index never reached the store factory, so the run was not in flight");

        using (var pollDoc = Parse(McpToolText.Of(indexTool.LurpIndex(operation_id: opId))))
            Assert.Equal("running", GetString(pollDoc.RootElement, "status"));

        var searchTool = new SearchTool(session);
        var contextTool = new ContextTool(session);
        var getSymbolTool = new GetSymbolTool(session);

        using (var searchDoc = Parse(McpToolText.Of(searchTool.LurpSearch(query: "A"))))
            Assert.Equal(snapshot1, GetString(searchDoc.RootElement, "snapshot_id"));
        using (var ctxDoc = Parse(McpToolText.Of(contextTool.LurpContext(symbol: symbolId))))
            Assert.Equal(snapshot1, GetString(ctxDoc.RootElement, "snapshot_id"));
        using (var srcDoc = Parse(McpToolText.Of(getSymbolTool.LurpGetSymbol(file: docPath))))
            Assert.Equal(snapshot1, GetString(srcDoc.RootElement, "snapshot_id"));

        gatedStore.Release();

        using var final = await WaitForCompletionAsync(indexTool, opId);
        Assert.Equal("completed", GetString(final.RootElement, "status"));
        var newSnapshotId = GetString(final.RootElement, "result_snapshot_id");
        using var advanced = Parse(McpToolText.Of(searchTool.LurpSearch(query: "Baz")));
        Assert.Equal(newSnapshotId, GetString(advanced.RootElement, "snapshot_id"));
        Assert.Equal(snapshot1, advanced.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
        Assert.Equal(newSnapshotId, advanced.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
    }

    [Fact]
    public async Task Serve_UnindexedWithWriteTools_IndexBootstrapsAndReadToolsWorkOverStdio()
    {
        CreateProject("ServeBootstrapProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace ServeBootstrapProj; public class A {}"
        });
        var freshDir = Path.Combine(TestDir, "fresh-output");
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools",
            $"--solution={SolutionPath}", $"--output-dir={freshDir}"));
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("test", timeout);

        async Task<JsonElement> CallAsync(object arguments, CancellationToken deadline)
        {
            var reply = await server.Client.SendAsync("tools/call", new { name = "lurp_index", arguments }, timeout)
                .WaitAsync(deadline);
            var content = Assert.Single(reply.GetProperty("result").GetProperty("content").EnumerateArray());
            using var json = Parse(GetString(content, "text"));
            return json.RootElement.Clone();
        }

        async Task<JsonElement> CallToolAsync(string name, object arguments)
        {
            var reply = await server.Client.SendAsync("tools/call", new { name, arguments }, timeout);
            var content = Assert.Single(reply.GetProperty("result").GetProperty("content").EnumerateArray());
            using var json = Parse(GetString(content, "text"));
            return json.RootElement.Clone();
        }

        var status = await CallToolAsync("lurp_status", new { });
        Assert.False(status.GetProperty("indexed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("snapshot_id").ValueKind);
        Assert.Contains("lurp_index", status.GetProperty("note").GetString());

        var searchReply = await server.Client.SendAsync("tools/call", new { name = "lurp_search", arguments = new { query = "A" } }, timeout);
        Assert.True(searchReply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("lurp_index", searchReply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        using var deadline = new CancellationTokenSource(timeout);
        var start = await CallAsync(new { strategy = "full" }, deadline.Token);
        var operationId = GetString(start, "operation_id");
        JsonElement final;
        do
        {
            await Task.Delay(100, deadline.Token);
            final = await CallAsync(new { operation_id = operationId }, deadline.Token);
        }
        while (GetString(final, "status") == "running");
        Assert.Equal("completed", GetString(final, "status"));
        var builtSnapshotId = GetString(final, "result_snapshot_id");

        var search = await CallToolAsync("lurp_search", new { query = "A" });
        Assert.Equal(builtSnapshotId, GetString(search, "snapshot_id"));
        Assert.Equal(JsonValueKind.Null, search.GetProperty("snapshot_updated").GetProperty("from").ValueKind);
        Assert.Equal(builtSnapshotId, search.GetProperty("snapshot_updated").GetProperty("to").GetString());
        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task Cancel_DuringWrite_MarksSnapshotFailedAndKeepsPreviousCompleteSnapshot()
    {
        var snapshot1 = await IndexInitialAsync();

        // A different workspace yields a different deterministic snapshot identity, so this
        // run writes a new snapshot row instead of reusing the identical complete one.
        CreateProject("IndexProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace IndexProj2 { public class B { public void Bar() {} } }"
        });

        using var cts = new CancellationTokenSource();
        var sink = new CancelOnSnapshotRowSink(cts);

        using var store = OpenStore(DbPath);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, cts.Token));

        Assert.True(sink.CancelledAfterSnapshotRow,
            $"the run never reached the point after the snapshot row was written; lines: {sink.DescribeLines()}");

        // The interrupted run left the previous complete snapshot as the latest one.
        Assert.Equal(snapshot1, store.GetLatestSnapshotId());

        var workspaceId = store.LoadSnapshot(snapshot1)!.WorkspaceId;
        var attempted = ReadSnapshotIdsIncludingIncomplete(workspaceId)
            .Where(id => id != snapshot1)
            .ToList();
        Assert.True(attempted.Count == 1,
            $"the cancelled run must leave exactly one non-complete snapshot row; found [{string.Join(", ", attempted)}]");
        Assert.Equal(SnapshotStatusValues.Failed, store.GetSnapshotStatus(attempted[0], workspaceId));
    }

    [Fact]
    public async Task Run_PublishesFinalStatus_OnlyAfterItReleasesStoreAndLocks()
    {
        await IndexInitialAsync();
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        using var holdingStore = new HoldOnDisposeStoreFactory();
        var tool = new IndexTool(session, new McpIndexSessionState(), holdingStore.Create);
        CreateProject("IndexProj2", new Dictionary<string, string> { ["B.cs"] = "namespace IndexProj2; public class B {}" });

        using var start = Parse(McpToolText.Of(tool.LurpIndex(strategy: "full")));
        var opId = GetString(start.RootElement, "operation_id");

        // A client that sees a final status can delete the database or start the next run at once,
        // so the run must not report one while it still holds its writer store.
        Assert.True(holdingStore.WaitForDisposeEntered(TimeSpan.FromSeconds(60)),
            "the background run never disposed its writer store");
        using (var held = Parse(McpToolText.Of(tool.LurpIndex(operation_id: opId))))
            Assert.Equal("running", GetString(held.RootElement, "status"));

        holdingStore.Release();
        using var final = await WaitForCompletionAsync(tool, opId);
        Assert.Equal("completed", GetString(final.RootElement, "status"));
        foreach (var path in new[] { SolutionPath, DbPath })
        {
            using var runLock = IndexRunLock.TryAcquire(IndexRunLock.NormalizeKey(Path.GetFullPath(path)));
            Assert.True(runLock != null, $"the completed run still holds the index run lock of {path}");
        }
    }

    /// <summary>All snapshot rows of the workspace, whatever their status.</summary>
    private List<string> ReadSnapshotIdsIncludingIncomplete(string workspaceId)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT snapshot_id FROM snapshots WHERE workspace_id = @workspaceId ORDER BY built_at_utc;";
        command.Parameters.AddWithValue("@workspaceId", workspaceId);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    ///     Store factory for <see cref="IndexTool" /> that blocks the background run before
    ///     <see cref="IndexRunner.RunAsync" /> starts. Used to hold an operation at a known
    ///     point ('running', nothing written) instead of sleeping and hoping.
    /// </summary>
    private sealed class GatedStoreFactory : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);

        /// <summary>Waits until the background run has entered the factory.</summary>
        public bool WaitForEntered(TimeSpan timeout) => _entered.Wait(timeout);

        /// <summary>Lets the background run proceed past the gate.</summary>
        public void Release() => _release.Set();

        public SqliteIndexStore Create(string path)
        {
            _entered.Set();
            if (!_release.Wait(TimeSpan.FromSeconds(60)))
                throw new InvalidOperationException("the gated store factory was never released; the test did not reach its release step");
            return new SqliteIndexStore(path);
        }

        public void Dispose()
        {
            _release.Set();
            _entered.Dispose();
            _release.Dispose();
        }
    }

    /// <summary>
    ///     Store factory for <see cref="IndexTool" /> whose stores stop inside <c>Dispose</c> until
    ///     the test releases them. Holds the background run at the point where it frees its store.
    /// </summary>
    private sealed class HoldOnDisposeStoreFactory : IDisposable
    {
        private readonly ManualResetEventSlim _disposeEntered = new(false);
        private readonly ManualResetEventSlim _release = new(false);

        public bool WaitForDisposeEntered(TimeSpan timeout) => _disposeEntered.Wait(timeout);

        public void Release() => _release.Set();

        public SqliteIndexStore Create(string path) => new HoldOnDisposeStore(path, this);

        public void Dispose()
        {
            _release.Set();
            _disposeEntered.Dispose();
            _release.Dispose();
        }

        private sealed class HoldOnDisposeStore(string path, HoldOnDisposeStoreFactory owner) : SqliteIndexStore(path)
        {
            protected override void Dispose(bool disposing)
            {
                owner._disposeEntered.Set();
                if (!owner._release.Wait(TimeSpan.FromSeconds(60)))
                    throw new InvalidOperationException("the held store was never released; the test did not reach its release step");
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>
    ///     Output sink that cancels the run once the snapshot row exists: it fires on the
    ///     line printed immediately after <c>manifest.Save</c> wrote the snapshot rows.
    /// </summary>
    private sealed class CancelOnSnapshotRowSink : IOutputSink
    {
        private const string SnapshotSaveStart = "Saving snapshot to database";
        private readonly CancellationTokenSource _cts;
        private readonly List<string> _lines = [];
        private bool _snapshotRowWriteStarted;

        public CancelOnSnapshotRowSink(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public bool CancelledAfterSnapshotRow { get; private set; }

        public void Write(string message)
        {
            _lines.Add(message);
            if (message.Contains(SnapshotSaveStart, StringComparison.Ordinal))
                _snapshotRowWriteStarted = true;
        }

        public void WriteLine(string message = "")
        {
            _lines.Add(message);
            if (!_snapshotRowWriteStarted || CancelledAfterSnapshotRow) return;
            CancelledAfterSnapshotRow = true;
            _cts.Cancel();
        }

        public void WriteErrorLine(string message = "")
        {
            _lines.Add("[stderr] " + message);
        }

        public string DescribeLines() => string.Join(" | ", _lines);
    }
}
