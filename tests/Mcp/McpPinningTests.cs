using System.Text.Json;
using Lurp.Mcp;
using Lurp.Handlers;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests.Mcp;

public sealed class McpPinningTests : IntegrationTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Phase1B_RetiredRentalCannotPopulateCurrentCache(bool diff)
    {
        var id = await IndexFullAsync("GenerationProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace GenerationProj; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"], timeProvider: new FakeTimeProvider());
        using var retired = session.OpenReadStore();
        File.SetLastWriteTimeUtc(DbPath, File.GetLastWriteTimeUtc(DbPath).AddMinutes(-5));
        using var current = session.OpenReadStore();
        if (diff)
        {
            var previous = session.GetCompleteDiff(retired, id, id, CancellationToken.None);
            var active = session.GetCompleteDiff(current, id, id, CancellationToken.None);
            Assert.NotSame(previous, active);
            Assert.Same(active, session.GetCompleteDiff(current, id, id, CancellationToken.None));
            return;
        }

        Assert.Equal("fresh", session.GetFreshness(retired, id).State);
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "GenerationProj", "A.cs"), DateTime.UtcNow.AddMinutes(5));
        var stamp = session.GetFreshness(current, id);
        Assert.Equal("stale", stamp.State);
        Assert.Equal(1, stamp.ChangedDocumentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Phase1B_MismatchWaitHonorsCancellation(bool useAsync)
    {
        await IndexFullAsync("QueueProj", new Dictionary<string, string> { ["A.cs"] = "public class A {}" });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"]);
        using var first = session.OpenReadStore();
        using var second = session.OpenReadStore();
        using var cancellation = new CancellationTokenSource();
        var pending = Task.Run(async () => useAsync
            ? await session.RunReadToolAsync("other", (_, id) => Task.FromResult(id), cancellation.Token)
            : session.RunReadTool("other", (_, id) => id, cancellation.Token));
        var waiting = typeof(McpSessionContext).GetField("_waitingReadStores",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.True(SpinWait.SpinUntil(() => (int)waiting.GetValue(session)! == 1, TimeSpan.FromSeconds(10)));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task AutoAdvance_OnExternalSnapshot_AdvancesOnceAndOmitsSignalOnSteadyState()
    {
        var snapshot1 = await IndexFullAsync("AutoAdvanceProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace AutoAdvanceProj; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        Assert.Equal(snapshot1, session.ActiveSnapshotId);

        WriteFile("AutoAdvanceProj", "A.cs", "namespace AutoAdvanceProj; public class A { public int X; }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        var tool = new SearchTool(session);
        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(snapshot2, session.ActiveSnapshotId);

        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }

        foreach (var alias in new[] { "latest", "LATEST" })
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A", snapshot_id: alias)));
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
    }

    [Fact]
    public async Task AutoAdvance_HonorsPersistentDatabasePin_AddMoveAndClear()
    {
        var snapshot1 = await IndexFullAsync("PinProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinProj; public class A {}"
        });
        CreateProject("PinProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace PinProj2; public class B {}"
        });
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        CreateProject("PinProj3", new Dictionary<string, string>
        {
            ["C.cs"] = "namespace PinProj3; public class C {}"
        });
        var snapshot3 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.Equal(3, new HashSet<string> { snapshot1, snapshot2, snapshot3 }.Count);

        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        Assert.Equal(snapshot3, session.ActiveSnapshotId);
        var tool = new SearchTool(session);

        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshot1);
        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(snapshot3, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(snapshot1, session.ActiveSnapshotId);

        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshot2);
        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(snapshot2, session.ActiveSnapshotId);

        using (var store = OpenStore(DbPath))
            store.ClearPinnedSnapshot();
        using (var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot3, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(snapshot3, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(snapshot3, session.ActiveSnapshotId);
    }

    [Fact]
    public async Task ExplicitSnapshotId_ReadsHistoricalSnapshot_WithoutMutatingActiveSnapshot_AndRejectsIncompleteOrPruned()
    {
        var snapshot1 = await IndexFullAsync("HistoricalProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace HistoricalProj; public class A {}"
        });
        CreateProject("HistoricalProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace HistoricalProj2; public class B {}"
        });
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        Assert.Equal(snapshot2, session.ActiveSnapshotId);
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();

        using (var doc = JsonDocument.Parse(McpToolText.Of(new ContextTool(session).LurpContext(symbol: "HistoricalProj.A", snapshot_id: snapshot1))))
        {
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.GetProperty("pinned").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
        using (var doc = JsonDocument.Parse(McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(file: docPath, snapshot_id: snapshot1))))
        {
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.GetProperty("pinned").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
        using (var doc = JsonDocument.Parse(McpToolText.Of(new SearchTool(session).LurpSearch(query: "A", snapshot_id: snapshot1))))
        {
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.GetProperty("pinned").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
        using (var doc = JsonDocument.Parse(McpToolText.Of(new ImpactTool(session).LurpImpact(symbol: "HistoricalProj.A", snapshot_id: snapshot1))))
        {
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.GetProperty("pinned").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
        using (var doc = JsonDocument.Parse(McpToolText.Of(await new StatusTool(session).LurpStatus(snapshot_id: snapshot1, sections: "manifest"))))
        {
            Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(doc.RootElement.GetProperty("pinned").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
        Assert.Equal(snapshot2, session.ActiveSnapshotId);

        using (var store = OpenStore(DbPath))
            store.DeleteSnapshotData(snapshot1);
        var missing = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(new SearchTool(session).LurpSearch(query: "A", snapshot_id: snapshot1)));
        Assert.Equal(McpErrorCode.InvalidParams, missing.ErrorCode);
        Assert.Equal($"snapshot '{snapshot1}' not found.", missing.Message);

        const string snapshot3 = "snap-incomplete-historical";
        using (var store = OpenStore(DbPath))
        {
            var existing = store.LoadSnapshotMetadata(snapshot2)!;
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshot3,
                WorkspaceId = existing.WorkspaceId,
                GitRoot = existing.GitRoot,
                SolutionPath = existing.SolutionPath,
                CreatedAtUtc = DateTime.UtcNow
            });
            store.MarkSnapshotFailed(snapshot3, "test", "test");
        }
        var failed = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(new SearchTool(session).LurpSearch(query: "A", snapshot_id: snapshot3)));
        Assert.Equal(McpErrorCode.InvalidParams, failed.ErrorCode);
        Assert.Contains("status 'failed'", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrunedPreviousActiveSnapshot_AutoAdvancesToSurvivingLatest()
    {
        var snapshot1 = await IndexFullAsync("PrunedPin", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PrunedPin; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        WriteFile("PrunedPin", "A.cs", "namespace PrunedPin; public class A { public int X; }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
            store.DeleteSnapshotData(snapshot1);

        using var doc = JsonDocument.Parse(McpToolText.Of(new SearchTool(session).LurpSearch(query: "A")));
        Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
        Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        Assert.Equal(snapshot2, doc.RootElement.GetProperty("freshness").GetProperty("snapshot_id").GetString());
        Assert.Equal(snapshot2, session.ActiveSnapshotId);
    }

    [Fact]
    public async Task PaginationCursor_AcrossSnapshotAdvance_RejectsStaleCursor_PreservesTransition_AndAllowsExplicitOldSnapshotResume()
    {
        var snapshot1 = await IndexFullAsync("CursorProj", new Dictionary<string, string>
        {
            ["Items.cs"] = "namespace CursorProj; public class ItemHolder { public void ItemOne() {} public void ItemTwo() {} public void ItemThree() {} }"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        var tool = new SearchTool(session);
        string cursor1;
        using (var firstDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "Item", type: "symbol", limit: 1))))
        {
            Assert.Equal(snapshot1, firstDoc.RootElement.GetProperty("snapshot_id").GetString());
            cursor1 = firstDoc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString()!;
            Assert.False(string.IsNullOrEmpty(cursor1));
        }

        WriteFile("CursorProj", "Items.cs", "namespace CursorProj; public class ItemHolder { public void ItemOne() {} public void ItemTwo() {} public void ItemThree() {} public void ItemFour() {} }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        var stale = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpSearch(query: "Item", type: "symbol", limit: 1, cursor: cursor1)));
        Assert.Equal(McpErrorCode.InvalidParams, stale.ErrorCode);
        Assert.Equal($"Cursor was issued for snapshot '{snapshot1}', not '{snapshot2}'. Omit cursor to start again on this snapshot.", stale.Message);

        using (var oldPage = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "Item", type: "symbol", limit: 1, cursor: cursor1, snapshot_id: snapshot1))))
        {
            Assert.Equal(snapshot1, oldPage.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(oldPage.RootElement.TryGetProperty("snapshot_updated", out _));
        }

        using (var restarted = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "Item", type: "symbol", limit: 1))))
        {
            Assert.Equal(snapshot2, restarted.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(snapshot1, restarted.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(snapshot2, restarted.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
    }

    [Fact]
    public async Task Transition_FailedMaxBytes_PreservesPendingNotice_AndRespectsBudgetWhenDelivered()
    {
        var snapshot1 = await IndexFullAsync("BudgetTransitionProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace BudgetTransitionProj; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        WriteFile("BudgetTransitionProj", "A.cs", "namespace BudgetTransitionProj; public class A { public int X; }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);
        var tool = new SearchTool(session);

        var rejected = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpSearch(query: "A", max_bytes: 1)));
        Assert.Equal(McpErrorCode.InvalidParams, rejected.ErrorCode);
        Assert.Contains("1-byte ceiling", rejected.Message, StringComparison.Ordinal);

        var text = McpToolText.Of(tool.LurpSearch(query: "A", max_bytes: 40_000));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 40_000);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(snapshot1, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
        Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
    }

    [Fact]
    public async Task Diff_RejectsIncompleteSnapshot()
    {
        var first = await IndexFullAsync("FailedDiff", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace FailedDiff; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        using (var store = OpenStore(DbPath))
            store.MarkSnapshotFailed(first, "test", "test");

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(new DiffTool(session).LurpDiff(first, first)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("failed", ex.Message);
        var output = new CapturingOutputSink();
        var args = new[] { $"--output-dir={TestDir}", $"--snapshot={first}" };
        var grep = Assert.Throws<CliExitException>(() => GrepHandler.Run([.. args, "--query=A"], output));
        Assert.Contains("status 'failed'", grep.Message);
        var annotate = Assert.Throws<CliExitException>(() => AnnotationHandler.RunAnnotate(
            [.. args, "--symbol=FailedDiff.A", "--annotation-kind=note", "--value=test"], output));
        Assert.Contains("status 'failed'", annotate.Message);
        using var check = OpenStore(DbPath);
        Assert.Empty(check.GetAnnotations(first));
    }

    [Fact]
    public async Task Freshness_UsesSnapshotCapturedByReadBody()
    {
        var first = await IndexFullAsync("FreshnessPin", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace FreshnessPin; public class A {}"
        });
        WriteFile("FreshnessPin", "A.cs", "namespace FreshnessPin; public class A { public int X; }");
        var second = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(first);

        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        Assert.Equal(first, session.ActiveSnapshotId);
        var json = session.RunReadTool(null, (store, snapshotId) =>
        {
            Assert.Equal(first, snapshotId);
            using (var writer = OpenStore(DbPath))
                writer.ClearPinnedSnapshot();
            session.ObserveDefaultSnapshot(second);
            return JsonSerializer.Serialize(session.GetFreshnessJson(store, snapshotId));
        }, CancellationToken.None);
        using (var result = JsonDocument.Parse(json))
            Assert.Equal(first, result.RootElement.GetProperty("snapshot_id").GetString());

        using var doc = JsonDocument.Parse(McpToolText.Of(new SearchTool(session).LurpSearch(query: "A")));
        Assert.Equal(second, doc.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(first, doc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
        Assert.Equal(second, doc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
    }

    [Fact]
    public async Task UnknownSnapshotId_ReturnsNotFound_ForAllTools()
    {
        CreateProject("PinnedMismatchProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinnedMismatchProj { public class A { public void Foo() {} } }"
        });
        var snapshot1 = await RunFullIndexAsync(DbPath);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);

        // Every tool that accepts snapshot_id must reject an id that is not in the database with -32602
        var contextTool = new Lurp.Mcp.Tools.ContextTool(session);
        var ex1 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(contextTool.LurpContext(symbol: "PinnedMismatchProj.A", snapshot_id: "mismatch")));
        Assert.Equal(McpErrorCode.InvalidParams, ex1.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex1.Message);

        var sourceTool = new Lurp.Mcp.Tools.GetSymbolTool(session);
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();
        var ex2 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(sourceTool.LurpGetSymbol(file: docPath, snapshot_id: "mismatch")));
        Assert.Equal(McpErrorCode.InvalidParams, ex2.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex2.Message);

        var statusTool = new Lurp.Mcp.Tools.StatusTool(session);
        var ex3 = await Assert.ThrowsAsync<McpProtocolException>(async () => McpToolText.Of(await statusTool.LurpStatus(snapshot_id: "mismatch")));
        Assert.Equal(McpErrorCode.InvalidParams, ex3.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex3.Message);
    }

    [Fact]
    public async Task StaleData_ServedWithFlag_NotRefused()
    {
        CreateProject("PinnedStaleProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinnedStaleProj { public class A { public void Foo() {} } }"
        });
        var snapshot1 = await RunFullIndexAsync(DbPath);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);

        // Make file stale
        var projFile = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "PinnedStaleProj", "A.cs");
        File.WriteAllText(projFile, "namespace PinnedStaleProj { public class A { public void Foo(int x) {} } }");
        File.SetLastWriteTimeUtc(projFile, DateTime.UtcNow.AddSeconds(10));

        var tool = new Lurp.Mcp.Tools.GetSymbolTool(session);
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();
        var json = McpToolText.Of(tool.LurpGetSymbol(file: docPath, start_line: 1));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var state = doc.RootElement.GetProperty("freshness").GetProperty("state").GetString();
        Assert.Equal("stale", state);
        // Still returns payload
        Assert.True(doc.RootElement.TryGetProperty("source", out var src));
        Assert.False(string.IsNullOrEmpty(src.GetString()));
    }

    [Fact]
    public async Task ChangedDocumentsSample_CappedAtTen_UnlessDetail()
    {
        CreateProject("PinnedCapProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinnedCapProj { public class A { public void Foo() {} } }"
        });
        await RunFullIndexAsync(DbPath);
        // Add many files and then touch them to create >10 changed docs
        for (int i = 0; i < 15; i++)
        {
            CreateProject($"CapExtra{i}", new Dictionary<string, string>
            {
                [$"F{i}.cs"] = $"namespace CapExtra{i} {{ public class C{i} {{}} }}"
            });
        }
        await RunFullIndexNoDeleteAsync(DbPath);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        using (var freshnessStore = session.OpenReadStore())
        {
            var freshness = session.GetFreshness(freshnessStore, session.ActiveSnapshotId!);
            Assert.True(freshness.ChangedDocumentsSample.Count <= 10);
        }
        var tool = new Lurp.Mcp.Tools.SearchTool(session);
        var json = McpToolText.Of(tool.LurpSearch(query: "A", type: "symbol"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var sample = doc.RootElement.GetProperty("freshness").GetProperty("changed_documents_sample");
        Assert.True(sample.GetArrayLength() <= 10);
    }

    [Fact]
    public async Task OrdinaryReads_ReuseCheapFreshnessWithinWindow()
    {
        var snapshot = await IndexFullAsync("FreshReuseProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace FreshReuseProj; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        var projFile = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "FreshReuseProj", "A.cs");

        // An edit made after startup but before the first read is seen by that read:
        // the startup check does not seed a cache.
        File.WriteAllText(projFile, "namespace FreshReuseProj; public class A { public int X; }");
        File.SetLastWriteTimeUtc(projFile, DateTime.UtcNow.AddMinutes(5));

        var tool = new SearchTool(session);
        using var first = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A")));
        var firstFreshness = first.RootElement.GetProperty("freshness");
        Assert.Equal(snapshot, firstFreshness.GetProperty("snapshot_id").GetString());
        Assert.Equal("stale", firstFreshness.GetProperty("state").GetString());
        Assert.Equal(1, firstFreshness.GetProperty("changed_document_count").GetInt32());
        var firstSample = firstFreshness.GetProperty("changed_documents_sample").EnumerateArray().Select(e => e.GetString()).ToArray();
        var firstCheckedAt = firstFreshness.GetProperty("checked_at_utc").GetDateTime();

        // A burst of ordinary reads reuses the completed check instead of
        // rescanning: a further tracked edit and a new untracked file made
        // inside the window do not change the reported stamp.
        var newFile = Path.Combine(Path.GetDirectoryName(projFile)!, "New.cs");
        File.WriteAllText(newFile, "namespace FreshReuseProj; public class NewFile {}");
        File.SetLastWriteTimeUtc(newFile, DateTime.UtcNow.AddMinutes(5));

        using var second = JsonDocument.Parse(McpToolText.Of(tool.LurpSearch(query: "A")));
        var secondFreshness = second.RootElement.GetProperty("freshness");
        Assert.Equal("stale", secondFreshness.GetProperty("state").GetString());
        Assert.Equal(1, secondFreshness.GetProperty("changed_document_count").GetInt32());
        Assert.Equal(firstSample, secondFreshness.GetProperty("changed_documents_sample").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(firstCheckedAt, secondFreshness.GetProperty("checked_at_utc").GetDateTime());
    }

    [Fact]
    public async Task CheapFreshness_ExpiresAfterOneSecond_AndStatusChecksImmediately()
    {
        var snapshot = await IndexFullAsync("FreshExpProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace FreshExpProj; public class A {}"
        });
        var clock = new FakeTimeProvider();
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"], timeProvider: clock);
        var projDir = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "FreshExpProj");
        var projFile = Path.Combine(projDir, "A.cs");
        var timings = new SearchTool(session);

        JsonElement FreshnessOf(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("freshness").Clone();
        }

        void TouchNewFile(string name)
        {
            var path = Path.Combine(projDir, name);
            File.WriteAllText(path, "namespace FreshExpProj; public class NewFile {}");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        }

        var first = FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")));
        Assert.Equal(snapshot, first.GetProperty("snapshot_id").GetString());
        Assert.Equal("fresh", first.GetProperty("state").GetString());
        Assert.Equal(0, first.GetProperty("changed_document_count").GetInt32());
        var firstCheckedAt = first.GetProperty("checked_at_utc").GetDateTime();

        File.WriteAllText(projFile, "namespace FreshExpProj; public class A { public int X; }");
        File.SetLastWriteTimeUtc(projFile, DateTime.UtcNow.AddMinutes(5));
        TouchNewFile("New1.cs");

        var burst = FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")));
        Assert.Equal("fresh", burst.GetProperty("state").GetString());
        Assert.Equal(0, burst.GetProperty("changed_document_count").GetInt32());
        Assert.Equal(firstCheckedAt, burst.GetProperty("checked_at_utc").GetDateTime());

        var parallel = await Task.WhenAll(
            Task.Run(() => FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")))),
            Task.Run(() => FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")))));
        foreach (var stamp in parallel)
            Assert.Equal(firstCheckedAt, stamp.GetProperty("checked_at_utc").GetDateTime());

        clock.Advance(TimeSpan.FromMilliseconds(999));
        var beforeExpiry = FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")));
        Assert.Equal(0, beforeExpiry.GetProperty("changed_document_count").GetInt32());
        Assert.Equal(firstCheckedAt, beforeExpiry.GetProperty("checked_at_utc").GetDateTime());

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var atExpiry = FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")));
        Assert.Equal("stale", atExpiry.GetProperty("state").GetString());
        Assert.Equal(2, atExpiry.GetProperty("changed_document_count").GetInt32());
        Assert.NotEqual(firstCheckedAt, atExpiry.GetProperty("checked_at_utc").GetDateTime());

        TouchNewFile("New2.cs");
        using (var statusDoc = JsonDocument.Parse(McpToolText.Of(await new StatusTool(session).LurpStatus())))
        {
            var statusFreshness = statusDoc.RootElement.GetProperty("freshness");
            Assert.Equal("stale", statusFreshness.GetProperty("state").GetString());
            Assert.Equal(3, statusFreshness.GetProperty("changed_document_count").GetInt32());
        }

        TouchNewFile("New3.cs");
        var afterStatus = FreshnessOf(McpToolText.Of(timings.LurpSearch(query: "A")));
        Assert.Equal(4, afterStatus.GetProperty("changed_document_count").GetInt32());
    }

    [Fact]
    public async Task CheapFreshness_RoutesDiffDestinationThroughCache_AndAutoAdvanceInvalidates()
    {
        var snapshot1 = await IndexFullAsync("DiffFreshProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace DiffFreshProj; public class A {}"
        });
        var projFile = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "DiffFreshProj", "A.cs");
        var clock = new FakeTimeProvider();
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"], timeProvider: clock);
        Assert.Equal(snapshot1, session.ActiveSnapshotId);

        File.WriteAllText(projFile, "namespace DiffFreshProj; public class A { public void M() {} }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);
        var diff = new DiffTool(session);

        JsonElement DiffFreshness()
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(diff.LurpDiff(snapshot1, snapshot2)));
            return doc.RootElement.GetProperty("freshness").Clone();
        }

        var first = DiffFreshness();
        Assert.Equal(snapshot2, first.GetProperty("snapshot_id").GetString());
        Assert.Equal("fresh", first.GetProperty("state").GetString());
        var firstCheckedAt = first.GetProperty("checked_at_utc").GetDateTime();

        File.WriteAllText(projFile, "namespace DiffFreshProj; public class A { public void M(int x) {} }");
        File.SetLastWriteTimeUtc(projFile, DateTime.UtcNow.AddMinutes(5));

        var cached = DiffFreshness();
        Assert.Equal("fresh", cached.GetProperty("state").GetString());
        Assert.Equal(0, cached.GetProperty("changed_document_count").GetInt32());
        Assert.Equal(firstCheckedAt, cached.GetProperty("checked_at_utc").GetDateTime());

        clock.Advance(TimeSpan.FromSeconds(1));
        var expired = DiffFreshness();
        Assert.Equal("stale", expired.GetProperty("state").GetString());
        Assert.Equal(1, expired.GetProperty("changed_document_count").GetInt32());

        var timings = new SearchTool(session);
        using (var doc = JsonDocument.Parse(McpToolText.Of(timings.LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot2, doc.RootElement.GetProperty("snapshot_id").GetString());
        }
        var checkedAt = FreshnessOfTimings(timings);

        var newFile = Path.Combine(Path.GetDirectoryName(projFile)!, "New.cs");
        File.WriteAllText(newFile, "namespace DiffFreshProj; public class NewFile {}");
        File.SetLastWriteTimeUtc(newFile, DateTime.UtcNow.AddMinutes(5));

        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshot1);

        using var afterDoc = JsonDocument.Parse(McpToolText.Of(timings.LurpSearch(query: "A")));
        Assert.Equal(snapshot1, afterDoc.RootElement.GetProperty("snapshot_id").GetString());
        var afterPinFreshness = afterDoc.RootElement.GetProperty("freshness");
        Assert.Equal(snapshot1, afterPinFreshness.GetProperty("snapshot_id").GetString());
        Assert.NotEqual(checkedAt, afterPinFreshness.GetProperty("checked_at_utc").GetDateTime());
        Assert.True(afterPinFreshness.GetProperty("changed_document_count").GetInt32() > 1);
    }

    private static DateTime FreshnessOfTimings(SearchTool timings)
    {
        using var doc = JsonDocument.Parse(McpToolText.Of(timings.LurpSearch(query: "A")));
        return doc.RootElement.GetProperty("freshness").GetProperty("checked_at_utc").GetDateTime();
    }

    [Fact]
    public async Task CheapFreshness_FormatsSamplePerCallerFromOneStamp()
    {
        var snapshot = await IndexFullAsync("SampleFmtProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace SampleFmtProj; public class A {}",
            ["B.cs"] = "namespace SampleFmtProj; public class B {}",
            ["C.cs"] = "namespace SampleFmtProj; public class C {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        foreach (var name in new[] { "A.cs", "B.cs", "C.cs" })
        {
            var path = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "SampleFmtProj", name);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        }

        using var store = session.OpenReadStore();
        using var cut = JsonDocument.Parse(JsonSerializer.Serialize(session.GetFreshnessJson(store, snapshot, maxDocuments: 2)));
        var cutFreshness = cut.RootElement;
        Assert.Equal(3, cutFreshness.GetProperty("changed_document_count").GetInt32());
        Assert.Equal(2, cutFreshness.GetProperty("changed_documents_sample").GetArrayLength());
        Assert.True(cutFreshness.GetProperty("changed_documents_sample_truncated").GetBoolean());

        using var whole = JsonDocument.Parse(JsonSerializer.Serialize(session.GetFreshnessJson(store, snapshot, maxDocuments: 3)));
        var wholeFreshness = whole.RootElement;
        Assert.Equal(3, wholeFreshness.GetProperty("changed_documents_sample").GetArrayLength());
        Assert.False(wholeFreshness.GetProperty("changed_documents_sample_truncated").GetBoolean());
        Assert.Equal(cutFreshness.GetProperty("checked_at_utc").GetDateTime(), wholeFreshness.GetProperty("checked_at_utc").GetDateTime());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnindexedStartup_WithWriteTools_MissingDbAndEmptyDb_BootstrapsCleanly(bool existingEmptyDb)
    {
        CreateProject("BootstrapProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace BootstrapProj; public class A {}"
        });
        var dir = Path.Combine(TestDir, existingEmptyDb ? "empty-output" : "missing-output");
        var dbPath = Path.Combine(dir, "index.db");
        if (existingEmptyDb)
        {
            Directory.CreateDirectory(dir);
            new MigrationRunner(dbPath).RunMigrations();
        }

        var sink = new CapturingOutputSink();
        await using var session = McpSessionContext.Create(
            ["--enable-write-tools", $"--solution={SolutionPath}", $"--output-dir={dir}"], sink);
        Assert.Null(session.ActiveSnapshotId);
        Assert.Contains("mcp: unindexed workspace", sink.Stderr);
        if (!existingEmptyDb)
            Assert.False(File.Exists(dbPath));

        var statusTool = new StatusTool(session);
        foreach (var sections in new string?[] { null, "manifest" })
        {
            using var statusDoc = JsonDocument.Parse(McpToolText.Of(await statusTool.LurpStatus(sections: sections)));
            var root = statusDoc.RootElement;
            Assert.False(root.GetProperty("indexed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("snapshot_id").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("freshness").ValueKind);
            Assert.False(root.GetProperty("pinned").GetBoolean());
            Assert.Contains("lurp_index", root.GetProperty("note").GetString());
        }

        var semanticCalls = new (string Name, Func<CallToolResult> Call)[]
        {
            ("search", () => new SearchTool(session).LurpSearch(query: "A")),
            ("get_symbol", () => new GetSymbolTool(session).LurpGetSymbol(symbol: "BootstrapProj.A")),
            ("query", () => new QueryTool(session).LurpQuery(symbol: "BootstrapProj.A")),
            ("impact", () => new ImpactTool(session).LurpImpact(symbol: "BootstrapProj.A")),
            ("context", () => new ContextTool(session).LurpContext(symbol: "BootstrapProj.A")),
            ("diff", () => new DiffTool(session).LurpDiff(from_snapshot: "latest", to_snapshot: "latest")),
            ("diagnostics", () => new DiagnosticsTool(session).LurpDiagnostics()),
            ("dead_candidates", () => new DeadCandidatesTool(session).LurpDeadCandidates())
        };
        foreach (var (name, call) in semanticCalls)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(call()));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("No snapshots exist yet in this workspace. Call lurp_index first to build the initial snapshot.", ex.Message);
        }
        if (!existingEmptyDb)
            Assert.False(File.Exists(dbPath));

        var indexTool = new IndexTool(session, new McpIndexSessionState());
        using var startDoc = JsonDocument.Parse(McpToolText.Of(indexTool.LurpIndex()));
        Assert.Equal(JsonValueKind.Null, startDoc.RootElement.GetProperty("previous_snapshot_id").ValueKind);
        var operationId = startDoc.RootElement.GetProperty("operation_id").GetString()!;
        string? snapshot1 = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            using var poll = JsonDocument.Parse(McpToolText.Of(indexTool.LurpIndex(operation_id: operationId)));
            var status = poll.RootElement.GetProperty("status").GetString();
            if (status == "completed")
            {
                snapshot1 = poll.RootElement.GetProperty("result_snapshot_id").GetString();
                break;
            }
            if (status is "failed" or "cancelled")
                throw new InvalidOperationException($"lurp_index {status}: {poll.RootElement}");
        }
        Assert.False(string.IsNullOrEmpty(snapshot1));

        using (var firstDoc = JsonDocument.Parse(McpToolText.Of(new SearchTool(session).LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot1, firstDoc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(JsonValueKind.Null, firstDoc.RootElement.GetProperty("snapshot_updated").GetProperty("from").ValueKind);
            Assert.Equal(snapshot1, firstDoc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(snapshot1, session.ActiveSnapshotId);
        using (var secondDoc = JsonDocument.Parse(McpToolText.Of(new SearchTool(session).LurpSearch(query: "A"))))
        {
            Assert.Equal(snapshot1, secondDoc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.False(secondDoc.RootElement.TryGetProperty("snapshot_updated", out _));
        }
    }

    [Fact]
    public void UnindexedStartup_WithoutWriteTools_FailsFastOnMissingAndEmptyDb()
    {
        var missingDir = Path.Combine(TestDir, "readonly-missing");
        var missing = Assert.Throws<CliExitException>(() =>
            McpSessionContext.Create([$"--output-dir={missingDir}"]));
        Assert.Contains("Index database not found", missing.Message, StringComparison.Ordinal);

        var emptyDir = Path.Combine(TestDir, "readonly-empty");
        Directory.CreateDirectory(emptyDir);
        new MigrationRunner(Path.Combine(emptyDir, "index.db")).RunMigrations();
        var empty = Assert.Throws<CliExitException>(() =>
            McpSessionContext.Create([$"--output-dir={emptyDir}"]));
        Assert.Equal("ERROR: No snapshots found in the database.", empty.Message);
    }

    [Fact]
    public void FreshnessCache_HitsBeforeExpiryAndMissesExactlyAtExpiryWithoutSliding()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var cache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            calls++;
            return CacheStamp("fresh");
        });

        var first = cache.Get(null!, "snap", 1);
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Same(first, cache.Get(null!, "snap", 1));
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var second = cache.Get(null!, "snap", 1);
        Assert.NotSame(first, second);
        Assert.Equal(2, calls);

        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Same(second, cache.Get(null!, "snap", 1));
        Assert.Equal(2, calls);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        cache.Get(null!, "snap", 1);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void FreshnessCache_KeysBySnapshotAndGenerationWithOneEntry()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var cache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            calls++;
            return CacheStamp("fresh");
        });

        cache.Get(null!, "snap-a", 1);
        cache.Get(null!, "snap-a", 1);
        Assert.Equal(1, calls);

        cache.Get(null!, "snap-b", 1);
        Assert.Equal(2, calls);

        cache.Get(null!, "snap-b", 2);
        Assert.Equal(3, calls);

        cache.Get(null!, "snap-b", 1);
        Assert.Equal(4, calls);
    }

    [Fact]
    public void FreshnessCache_DoesNotRetainUnknownFailedOrCancelledChecks()
    {
        var clock = new FakeTimeProvider();
        var unknownCalls = 0;
        var unknownCache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            unknownCalls++;
            return CacheStamp(unknownCalls == 1 ? "unknown" : "fresh");
        });
        Assert.Equal("unknown", unknownCache.Get(null!, "snap", 1).State);
        Assert.Equal("fresh", unknownCache.Get(null!, "snap", 1).State);
        Assert.Equal(2, unknownCalls);
        unknownCache.Get(null!, "snap", 1);
        Assert.Equal(2, unknownCalls);

        var failCalls = 0;
        var failCache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            failCalls++;
            return failCalls == 1 ? throw new InvalidOperationException("check failed") : CacheStamp("fresh");
        });
        Assert.Throws<InvalidOperationException>(() => failCache.Get(null!, "snap", 1));
        Assert.Equal("fresh", failCache.Get(null!, "snap", 1).State);
        Assert.Equal(2, failCalls);
        failCache.Get(null!, "snap", 1);
        Assert.Equal(2, failCalls);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelCalls = 0;
        var cancelCache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            cancelCalls++;
            return CacheStamp("fresh");
        });
        Assert.ThrowsAny<OperationCanceledException>(() => cancelCache.Get(null!, "snap", 1, cancelled.Token));
        Assert.Equal(0, cancelCalls);

        using var duringScan = new CancellationTokenSource();
        var duringCalls = 0;
        var duringCache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            duringCalls++;
            if (duringCalls == 1)
                duringScan.Cancel();
            return CacheStamp("fresh");
        });
        Assert.ThrowsAny<OperationCanceledException>(() => duringCache.Get(null!, "snap", 1, duringScan.Token));
        Assert.Equal("fresh", duringCache.Get(null!, "snap", 1).State);
        Assert.Equal(2, duringCalls);
        duringCache.Get(null!, "snap", 1);
        Assert.Equal(2, duringCalls);
    }

    [Fact]
    public async Task FreshnessCache_CoalescesConcurrentMissesAndHonorsWaiterCancellation()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var cache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return CacheStamp("fresh");
        });

        var leader = Task.Run(() => cache.Get(null!, "snap", 1));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var waiterStarted = new ManualResetEventSlim(false);
        var waiter = Task.Run(() =>
        {
            waiterStarted.Set();
            return cache.Get(null!, "snap", 1);
        });
        Assert.True(waiterStarted.Wait(TimeSpan.FromSeconds(10)));
        Thread.Sleep(200);
        Assert.False(waiter.IsCompleted);

        release.Set();
        var leaderStamp = await leader;
        Assert.Same(leaderStamp, await waiter);
        Assert.Equal(1, calls);
        Assert.Same(leaderStamp, cache.Get(null!, "snap", 1));
        Assert.Equal(1, calls);

        var secondCalls = 0;
        var secondEntered = new ManualResetEventSlim(false);
        var secondRelease = new ManualResetEventSlim(false);
        var secondCache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            Interlocked.Increment(ref secondCalls);
            secondEntered.Set();
            secondRelease.Wait(TimeSpan.FromSeconds(30));
            return CacheStamp("fresh");
        });
        var secondLeader = Task.Run(() => secondCache.Get(null!, "snap", 1));
        Assert.True(secondEntered.Wait(TimeSpan.FromSeconds(10)));

        using var waiterToken = new CancellationTokenSource();
        var cancelledWaiter = Task.Run(() => secondCache.Get(null!, "snap", 1, waiterToken.Token));
        Thread.Sleep(200);
        waiterToken.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledWaiter);

        secondRelease.Set();
        var published = await secondLeader;
        Assert.Equal(1, secondCalls);
        Assert.Same(published, secondCache.Get(null!, "snap", 1));
        Assert.Equal(1, secondCalls);
    }

    [Fact]
    public async Task FreshnessCache_InvalidateDuringScanPreventsLatePublication()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var cache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return CacheStamp("fresh");
        });

        var leader = Task.Run(() => cache.Get(null!, "snap", 1));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        cache.Invalidate();

        var waiterStarted = new ManualResetEventSlim(false);
        var waiter = Task.Run(() =>
        {
            waiterStarted.Set();
            return cache.Get(null!, "snap", 1);
        });
        Assert.True(waiterStarted.Wait(TimeSpan.FromSeconds(10)));
        Thread.Sleep(200);

        release.Set();

        var leaderStamp = await leader;
        var waiterStamp = await waiter;
        Assert.NotSame(leaderStamp, waiterStamp);
        Assert.Equal(2, calls);
        Assert.Same(waiterStamp, cache.Get(null!, "snap", 1));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void FreshnessCache_ShutdownStopsRetention()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var cache = new SessionFreshnessCache(clock, (store, snapshotId) =>
        {
            calls++;
            return CacheStamp("fresh");
        });

        cache.Get(null!, "snap", 1);
        cache.Get(null!, "snap", 1);
        Assert.Equal(1, calls);

        cache.Shutdown();
        cache.Get(null!, "snap", 1);
        Assert.Equal(2, calls);
        cache.Get(null!, "snap", 1);
        Assert.Equal(3, calls);
    }

    private static FreshnessStamp CacheStamp(string state)
    {
        return new FreshnessStamp(state, "stat", 0, [], new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "snap", "documents_only");
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private long _elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _elapsedTicks);

        public override DateTimeOffset GetUtcNow() => Epoch + TimeSpan.FromTicks(Interlocked.Read(ref _elapsedTicks));

        public void Advance(TimeSpan amount) => Interlocked.Add(ref _elapsedTicks, amount.Ticks);
    }
}
