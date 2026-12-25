using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpIndexTests : IntegrationTestBase
{
    private static readonly string[] OperationStatuses = ["running", "completed", "failed", "cancelled"];
    private static readonly string[] CancelStatuses = ["cancelled", "completed"];

    private async Task<string> IndexInitialAsync()
    {
        return await IndexFullAsync("IndexProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace IndexProj { public class A { public void Foo() {} } }"
        });
    }

    private static void AssertOperationShape(IndexFacts operation)
    {
        Assert.False(string.IsNullOrEmpty(operation.OperationId));
        Assert.Contains(operation.Status, OperationStatuses);
        Assert.NotEqual(default, operation.StartedAtUtc);
    }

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
                var facts = ReadIndex(tool.LurpIndex(operation_id: operationId, cancel: cancel));
                startedId = facts.OperationId;
            });
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Null(state.RunningOperationId);
        }
        finally
        {
            if (startedId != null)
                _ = await WaitForCompletionAsync(tool, startedId);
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

        var doc = ReadIndex(tool.LurpIndex(operation_id: "progress-op"));
        Assert.Equal(500, doc.ProgressLines.Length);
        Assert.Equal("3", doc.ProgressLines[0]);
        Assert.Equal("502", doc.ProgressLines[^1]);
        Assert.Equal(3, doc.ProgressOffset);
        Assert.Equal(503, doc.NextProgressOffset);
        Assert.Equal(3, doc.ProgressOmitted);
        AssertOperationShape(doc);

        {
            var at501 = ReadIndex(tool.LurpIndex(operation_id: "progress-op", progress_offset: 501));
            AssertOperationShape(at501);
            Assert.Equal(["501", "502"], at501.ProgressLines);
            Assert.Equal(501, at501.ProgressOffset);
            Assert.Equal(503, at501.NextProgressOffset);
            Assert.Equal(0, at501.ProgressOmitted);
        }

        {
            var atEnd = ReadIndex(tool.LurpIndex(operation_id: "progress-op", progress_offset: 503));
            Assert.Empty(atEnd.ProgressLines);
            Assert.Equal(503, atEnd.ProgressOffset);
            Assert.Equal(503, atEnd.NextProgressOffset);
            Assert.Equal(0, atEnd.ProgressOmitted);
        }

        Assert.Equal(
            McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 501)),
            McpToolText.Of(tool.LurpIndex(operation_id: "progress-op", progress_offset: 501)));

        {
            var fromZero = ReadIndex(tool.LurpIndex(operation_id: "progress-op", progress_offset: 0));
            Assert.Equal(doc.ProgressLines, fromZero.ProgressLines);
            Assert.Equal(3, fromZero.ProgressOmitted);
            Assert.Equal(3, fromZero.ProgressOffset);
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
        Assert.False(ReadIndex(tool.LurpIndex(operation_id: "progress-op")).CancelRequested);

        {
            var cancelling = ReadIndex(tool.LurpIndex(operation_id: "progress-op", cancel: true, progress_offset: 503));
            AssertOperationShape(cancelling);
            Assert.Equal("running", cancelling.Status);
            Assert.True(cancelling.CancelRequested);
            Assert.Empty(cancelling.ProgressLines);
            Assert.Equal(503, cancelling.NextProgressOffset);
        }
        Assert.True(cts.IsCancellationRequested);

        op!.Cancel();
        var terminal = ReadIndex(tool.LurpIndex(operation_id: "progress-op"));
        AssertOperationShape(terminal);
        Assert.Equal("cancelled", terminal.Status);
        Assert.Equal(503, terminal.NextProgressOffset);
        Assert.Equal(3, terminal.ProgressOffset);
        Assert.Equal(3, terminal.ProgressOmitted);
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

        {
            var exact = ReadIndex(tool.LurpIndex(operation_id: "op-a"));
            Assert.Equal(500, exact.ProgressLines.Length);
            Assert.Equal("0", exact.ProgressLines[0]);
            Assert.Equal("499", exact.ProgressLines[^1]);
            Assert.Equal(0, exact.ProgressOffset);
            Assert.Equal(500, exact.NextProgressOffset);
            Assert.Equal(0, exact.ProgressOmitted);
        }

        opA.AppendProgress("500");
        {
            var overByOne = ReadIndex(tool.LurpIndex(operation_id: "op-a"));
            Assert.Equal(500, overByOne.ProgressLines.Length);
            Assert.Equal("1", overByOne.ProgressLines[0]);
            Assert.Equal("500", overByOne.ProgressLines[^1]);
            Assert.Equal(1, overByOne.ProgressOffset);
            Assert.Equal(501, overByOne.NextProgressOffset);
            Assert.Equal(1, overByOne.ProgressOmitted);
        }

        for (var i = 501; i < 1203; i++)
            opA.AppendProgress(i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        {
            var wrapped = ReadIndex(tool.LurpIndex(operation_id: "op-a"));
            Assert.Equal(500, wrapped.ProgressLines.Length);
            Assert.Equal("703", wrapped.ProgressLines[0]);
            Assert.Equal("1202", wrapped.ProgressLines[^1]);
            Assert.Equal(703, wrapped.ProgressOffset);
            Assert.Equal(1203, wrapped.NextProgressOffset);
            Assert.Equal(703, wrapped.ProgressOmitted);
        }

        {
            var atOldest = ReadIndex(tool.LurpIndex(operation_id: "op-a", progress_offset: 703));
            Assert.Equal(703, atOldest.ProgressOffset);
            Assert.Equal(0, atOldest.ProgressOmitted);
            Assert.Equal(500, atOldest.ProgressLines.Length);
        }

        opA.Complete("snapshot-a");
        {
            var completed = ReadIndex(tool.LurpIndex(operation_id: "op-a", progress_offset: 1203));
            AssertOperationShape(completed);
            Assert.Equal("completed", completed.Status);
            Assert.Empty(completed.ProgressLines);
            Assert.Equal(1203, completed.ProgressOffset);
            Assert.Equal(1203, completed.NextProgressOffset);
            Assert.Equal("snapshot-a", completed.ResultSnapshotId);
        }

        using var ctsB = new CancellationTokenSource();
        var opB = state.TryStart("op-b", ctsB, session.ActiveSnapshotId)!;
        opB.AppendProgress("only line");
        opB.Fail("boom", "index_failed", new { message = "boom" });
        {
            var failed = ReadIndex(tool.LurpIndex(operation_id: "op-b"));
            AssertOperationShape(failed);
            Assert.Equal("failed", failed.Status);
            Assert.Equal(["only line"], failed.ProgressLines);
            Assert.Equal(0, failed.ProgressOffset);
            Assert.Equal(1, failed.NextProgressOffset);
            Assert.Equal(0, failed.ProgressOmitted);
        }

        using var ctsC = new CancellationTokenSource();
        var opC = state.TryStart("op-c", ctsC, session.ActiveSnapshotId)!;
        opC.Cancel();
        var cancelled = ReadIndex(tool.LurpIndex(operation_id: "op-c", progress_offset: 0));
        AssertOperationShape(cancelled);
        Assert.Equal("cancelled", cancelled.Status);
        Assert.Empty(cancelled.ProgressLines);
        Assert.Equal(0, cancelled.ProgressOffset);
        Assert.Equal(0, cancelled.NextProgressOffset);
        Assert.Equal(0, cancelled.ProgressOmitted);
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
                var doc = ReadIndex(tool.LurpIndex(operation_id: "progress-parallel"));
                Assert.True(doc.ProgressLines.Length <= 500);
                Assert.Equal(doc.NextProgressOffset, doc.ProgressOffset + doc.ProgressLines.Length);
                Assert.Equal(doc.ProgressOffset, doc.ProgressOmitted);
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

        var final = ReadIndex(tool.LurpIndex(operation_id: "progress-parallel"));
        Assert.Equal(500, final.ProgressLines.Length);
        Assert.Equal(510, final.ProgressOffset);
        Assert.Equal(1010, final.NextProgressOffset);
        Assert.Equal(510, final.ProgressOmitted);

        var tail = ReadIndex(tool.LurpIndex(operation_id: "progress-parallel", progress_offset: 1010));
        Assert.Empty(tail.ProgressLines);
        Assert.Equal(1010, tail.NextProgressOffset);
    }

    private static async Task<string> StartAndWaitAsync(IndexTool tool, Func<CallToolResult> start)
    {
        var startFacts = ReadIndex(start());
        var operationId = startFacts.OperationId;
        var final = await WaitForCompletionAsync(tool, operationId);
        Assert.Equal("completed", final.Status);
        return final.ResultSnapshotId!;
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

    [Fact]
    public async Task IndexTool_WithWarmWorkspaceCache_ReusesWarmWorkspaceOnInPlaceCsEdit()
    {
        CreateProject("WarmProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace WarmProj; public class A { public void Foo() {} }"
        });
        RestoreSolution();
        await using var session = McpSessionContext.Create(["--enable-write-tools", $"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var state = new McpIndexSessionState();
        using var warmCache = new WarmWorkspaceCache();
        var tool = new IndexTool(session, state, warmWorkspace: warmCache);

        var start = ReadIndex(tool.LurpIndex(strategy: "full"));
        var first = await WaitForCompletionAsync(tool, start.OperationId);
        Assert.Equal("completed", first.Status);
        Assert.Contains(first.ProgressLines, line => line.Contains("Loading solution...", StringComparison.Ordinal));
        Assert.True(warmCache.HasCachedWorkspace);

        WriteFile("WarmProj", "A.cs", "namespace WarmProj; public class A { public void Foo() {} public void Bar() {} }");
        var startSecond = ReadIndex(tool.LurpIndex(strategy: "incremental"));
        var second = await WaitForCompletionAsync(tool, startSecond.OperationId);
        Assert.Equal("completed", second.Status);
        Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", second.ProgressLines);
        Assert.DoesNotContain(second.ProgressLines, line => line.Contains("Loading solution...", StringComparison.Ordinal));
        Assert.NotEqual(first.ResultSnapshotId, second.ResultSnapshotId);

        var search = ReadSearch(new SearchTool(session).LurpSearch(query: "Bar"));
        Assert.Equal(second.ResultSnapshotId, search.SnapshotId);
        Assert.Contains(search.Symbols, symbol => symbol.SymbolId.Contains("Bar", StringComparison.Ordinal));
    }

    private static async Task<IndexFacts> WaitForCompletionAsync(IndexTool tool, string operationId, int timeoutMs = 60000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var facts = ReadIndex(tool.LurpIndex(operation_id: operationId));
            if (facts.Status != "running")
                return facts;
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

        CreateProject("IndexProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace IndexProj2 { public class B { public void Bar() {} } }"
        });

        var startFacts = ReadIndex(tool.LurpIndex(strategy: "incremental"));
        Assert.Equal("running", startFacts.Status);
        var opId = startFacts.OperationId;
        Assert.False(string.IsNullOrEmpty(opId));

        var finalFacts = await WaitForCompletionAsync(tool, opId);
        Assert.Equal("completed", finalFacts.Status);
        var newSnapshotId = finalFacts.ResultSnapshotId;
        Assert.False(string.IsNullOrEmpty(newSnapshotId));
        Assert.NotEqual(snapshot1, newSnapshotId);

        using var checkStore = OpenStore(DbPath);
        Assert.Equal(newSnapshotId, checkStore.GetLatestSnapshotId());
        Assert.Equal(newSnapshotId, checkStore.GetSelectedLatestSnapshotId());
        Assert.NotEmpty(checkStore.GetSymbolIdsInSnapshot(newSnapshotId!));
        var search = new SearchTool(session);
        var readFacts = ReadSearch(search.LurpSearch(query: "B"));
        Assert.Equal(newSnapshotId, readFacts.SnapshotId);
        Assert.Equal(snapshot1[..12], readFacts.Transition!.From12);
        Assert.Equal(newSnapshotId![..12], readFacts.Transition.To12);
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

        var start = ReadIndex(tool.LurpIndex(strategy: "incremental"));
        var opId1 = start.OperationId;

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(strategy: "full")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("already running", ex.Message);

        var finalFacts = await WaitForCompletionAsync(tool, opId1);
        Assert.Equal("completed", finalFacts.Status);
        var advanced = ReadSearch(new SearchTool(session).LurpSearch(query: "B"));
        Assert.Equal(finalFacts.ResultSnapshotId, advanced.SnapshotId);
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

        var start = ReadIndex(tool.LurpIndex(strategy: "full"));
        AssertOperationShape(start);
        var opId = start.OperationId;

        Assert.True(gatedStore.WaitForEntered(TimeSpan.FromSeconds(30)),
            "the background index never reached the store factory, so the run was not in flight");

        {
            var cancelFacts = ReadIndex(tool.LurpIndex(operation_id: opId, cancel: true));
            AssertOperationShape(cancelFacts);
            Assert.Equal("running", cancelFacts.Status);
            Assert.True(cancelFacts.CancelRequested);
            Assert.Null(cancelFacts.FinishedAtUtc);
        }

        gatedStore.Release();

        var finalFacts = await WaitForCompletionAsync(tool, opId, timeoutMs: 30000);
        Assert.Equal("cancelled", finalFacts.Status);
        Assert.True(finalFacts.CancelRequested);
        Assert.NotNull(finalFacts.FinishedAtUtc);
        var finalText = McpToolText.Of(tool.LurpIndex(operation_id: opId));
        var terminalCancelText = McpToolText.Of(tool.LurpIndex(operation_id: opId, cancel: true));
        Assert.Equal(finalText, terminalCancelText);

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
        var start = ReadIndex(tool.LurpIndex(strategy: "full"));
        Assert.Equal(snapshotA, start.PreviousSnapshotId);
        Assert.Empty(start.ProgressLines);
        var finalFacts = await WaitForCompletionAsync(tool, start.OperationId);
        Assert.Equal("completed", finalFacts.Status);

        using var check = OpenStore(DbPath);
        var snapshotC = check.GetSelectedLatestSnapshotId();
        Assert.NotNull(snapshotC);
        Assert.NotEqual(snapshotA, snapshotC);
        Assert.NotEqual(snapshotB, snapshotC);
        Assert.Equal(snapshotC, finalFacts.ResultSnapshotId);
        Assert.Equal(snapshotA, finalFacts.PreviousSnapshotId);
        Assert.Contains(finalFacts.ProgressLines,
            line => line.EndsWith($"snapshot: {snapshotC}", StringComparison.Ordinal));
        Assert.Equal(snapshotA, check.GetPinnedSnapshot(check.LoadSnapshot(snapshotA)!.WorkspaceId)?.PinnedSnapshotId);
        Assert.Equal(snapshotA, session.ActiveSnapshotId);
        var status = ReadStatus(await new StatusTool(session).LurpStatus());
        Assert.Equal(snapshotA, status.SnapshotId);
        Assert.Null(status.Transition);
    }

    [Fact]
    public async Task Serve_Index_CancelOverStdio_KeepsOneShape()
    {
        var initial = await IndexInitialAsync();
        WriteFile("IndexProj", "A.cs", "namespace IndexProj; public class A { public void Bar() {} }");
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", "--enable-write-tools",
            $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("test", timeout);

        async Task<IndexFacts> CallAsync(object arguments, CancellationToken deadline)
        {
            var reply = await server.Client.SendAsync("tools/call", new { name = "lurp_index", arguments }, timeout)
                .WaitAsync(deadline);
            var result = reply.GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out var isErr) && isErr.ValueKind == System.Text.Json.JsonValueKind.True,
                result.GetRawText());
            var facts = ReadIndex(McpToolText.FromStdioResult(result));
            AssertOperationShape(facts);
            return facts;
        }

        using var deadline = new CancellationTokenSource(timeout);
        var start = await CallAsync(new { strategy = "full", force = true }, deadline.Token);
        Assert.Equal("running", start.Status);
        Assert.False(start.CancelRequested);
        var operationId = start.OperationId;
        var cancel = await CallAsync(new { operation_id = operationId, cancel = true }, deadline.Token);

        IndexFacts final;
        do
        {
            final = await CallAsync(new { operation_id = operationId }, deadline.Token);
            if (final.Status == "running")
                await Task.Delay(100, deadline.Token);
        }
        while (final.Status == "running");

        Assert.Contains(final.Status, CancelStatuses);
        var wasRunning = cancel.Status == "running";
        Assert.Equal(wasRunning, cancel.CancelRequested);
        Assert.Equal(wasRunning, final.CancelRequested);
        Assert.NotNull(final.FinishedAtUtc);
        if (final.Status == "cancelled")
        {
            Assert.Null(final.ResultSnapshotId);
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
            await using var session = McpSessionContext.Create([$"--solution={solution}", $"--output-dir={TestDir}"]);
            var tool = new IndexTool(session, new McpIndexSessionState());
            var start = ReadIndex(tool.LurpIndex(strategy: "full"));
            var finalFacts = await WaitForCompletionAsync(tool, start.OperationId);
            Assert.Equal("failed", finalFacts.Status);
            Assert.Equal("workspace_unreadable", finalFacts.ErrorCode);
            Assert.NotNull(finalFacts.Error);
            Assert.Contains("dotnet restore", finalFacts.Remediation);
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

        var start = ReadIndex(tool.LurpIndex(strategy: "full"));
        var finalFacts = await WaitForCompletionAsync(tool, start.OperationId);

        Assert.Equal("failed", finalFacts.Status);
        Assert.Equal("workspace_unreadable", finalFacts.ErrorCode);
        Assert.Contains(SolutionPath, finalFacts.Remediation);
    }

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

        var start = ReadIndex(indexTool.LurpIndex(strategy: "incremental"));
        var opId = start.OperationId;

        var finalFacts = await WaitForCompletionAsync(indexTool, opId);
        Assert.Equal("completed", finalFacts.Status);
        var newId = finalFacts.ResultSnapshotId;
        Assert.NotEqual(snapshot1, newId);
        Assert.Equal(snapshot1, session.ActiveSnapshotId);

        var search = new SearchTool(session);
        {
            var first = ReadSearch(search.LurpSearch(query: "B"));
            Assert.Equal(newId, first.SnapshotId);
            Assert.Equal(snapshot1[..12], first.Transition!.From12);
            Assert.Equal(newId![..12], first.Transition.To12);
        }
        Assert.Equal(newId, session.ActiveSnapshotId);
        {
            var second = ReadSearch(search.LurpSearch(query: "B"));
            Assert.Equal(newId, second.SnapshotId);
            Assert.Null(second.Transition);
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
        var start = ReadIndex(indexTool.LurpIndex(strategy: "full"));
        var opId = start.OperationId;

        Assert.True(gatedStore.WaitForEntered(TimeSpan.FromSeconds(30)),
            "the background index never reached the store factory, so the run was not in flight");

        Assert.Equal("running", ReadIndex(indexTool.LurpIndex(operation_id: opId)).Status);

        var searchTool = new SearchTool(session);
        var contextTool = new ContextTool(session);
        var getSymbolTool = new GetSymbolTool(session);

        Assert.Equal(snapshot1, ReadSearch(searchTool.LurpSearch(query: "A")).SnapshotId);
        Assert.Equal(snapshot1, ReadContext(contextTool.LurpContext(symbol: symbolId)).SnapshotId);
        Assert.Equal(snapshot1, ReadOutline(getSymbolTool.LurpGetSymbol(file: docPath)).SnapshotId);

        gatedStore.Release();

        var finalFacts = await WaitForCompletionAsync(indexTool, opId);
        Assert.Equal("completed", finalFacts.Status);
        var newSnapshotId = finalFacts.ResultSnapshotId;
        var advanced = ReadSearch(searchTool.LurpSearch(query: "Baz"));
        Assert.Equal(newSnapshotId, advanced.SnapshotId);
        Assert.Equal(snapshot1[..12], advanced.Transition!.From12);
        Assert.Equal(newSnapshotId![..12], advanced.Transition.To12);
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

        async Task<IndexFacts> CallIndexAsync(object arguments, CancellationToken deadline)
        {
            var reply = await server.Client.SendAsync("tools/call", new { name = "lurp_index", arguments }, timeout)
                .WaitAsync(deadline);
            var result = reply.GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out var isErr) && isErr.ValueKind == System.Text.Json.JsonValueKind.True,
                result.GetRawText());
            return ReadIndex(McpToolText.FromStdioResult(result));
        }

        async Task<string> CallToolTextAsync(string name, object arguments)
        {
            var reply = await server.Client.SendAsync("tools/call", new { name, arguments }, timeout);
            return McpToolText.FromStdioResult(reply.GetProperty("result"));
        }

        var status = ReadStatus(await CallToolTextAsync("lurp_status", new { }));
        Assert.False(status.Indexed);
        Assert.Null(status.SnapshotId);
        Assert.Contains("lurp_index", status.Note);

        var searchReply = await server.Client.SendAsync("tools/call", new { name = "lurp_search", arguments = new { query = "A" } }, timeout);
        Assert.True(searchReply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("lurp_index", searchReply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        using var deadline = new CancellationTokenSource(timeout);
        var start = await CallIndexAsync(new { strategy = "full" }, deadline.Token);
        var operationId = start.OperationId;
        IndexFacts final;
        do
        {
            await Task.Delay(100, deadline.Token);
            final = await CallIndexAsync(new { operation_id = operationId }, deadline.Token);
        }
        while (final.Status == "running");
        Assert.Equal("completed", final.Status);
        var builtSnapshotId = final.ResultSnapshotId;

        var search = ReadSearch(await CallToolTextAsync("lurp_search", new { query = "A" }));
        Assert.Equal(builtSnapshotId, search.SnapshotId);
        Assert.Null(search.Transition!.From12);
        Assert.Equal(builtSnapshotId![..12], search.Transition.To12);
        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task Cancel_DuringWrite_MarksSnapshotFailedAndKeepsPreviousCompleteSnapshot()
    {
        var snapshot1 = await IndexInitialAsync();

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

        var start = ReadIndex(tool.LurpIndex(strategy: "full"));
        var opId = start.OperationId;

        Assert.True(holdingStore.WaitForDisposeEntered(TimeSpan.FromSeconds(60)),
            "the background run never disposed its writer store");
        Assert.Equal("running", ReadIndex(tool.LurpIndex(operation_id: opId)).Status);

        holdingStore.Release();
        var finalFacts = await WaitForCompletionAsync(tool, opId);
        Assert.Equal("completed", finalFacts.Status);
        foreach (var path in new[] { SolutionPath, DbPath })
        {
            using var runLock = IndexRunLock.TryAcquire(IndexRunLock.NormalizeKey(Path.GetFullPath(path)));
            Assert.True(runLock != null, $"the completed run still holds the index run lock of {path}");
        }
    }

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

    private sealed class GatedStoreFactory : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);

        public bool WaitForEntered(TimeSpan timeout) => _entered.Wait(timeout);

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
