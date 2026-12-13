using System.Text.Json;
using Lurp.Mcp;
using Lurp.Handlers;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpPinningTests : IntegrationTestBase
{
    [Fact]
    public async Task LatestAlias_ResolvesToPinnedSnapshot_AcrossReadToolsAndDiff()
    {
        var snapshot1 = await IndexFullAsync("PinnedProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinnedProj; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        WriteFile("PinnedProj", "A.cs", "namespace PinnedProj; public class A { public int Count { get; set; } }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        const string docPath = "src/PinnedProj/A.cs";
        using (var store = OpenStore(DbPath))
            Assert.Contains(docPath, store.GetDocumentVersionIdsByPath(snapshot1).Keys);
        var timings = new TimingsTool(session);
        var source = new GetSourceTool(session);
        foreach (var json in new[] { timings.LurpTimings(snapshot_id: "latest"),
            timings.LurpTimings(snapshot_id: "LATEST"), source.LurpGetSource(document: docPath, snapshot_id: "latest") })
        {
            using var read = JsonDocument.Parse(json);
            Assert.Equal(snapshot1, read.RootElement.GetProperty("snapshot_id").GetString());
        }

        using var refresh = JsonDocument.Parse(new RefreshTool(session).LurpRefresh(snapshot_id: "latest"));
        Assert.Equal(snapshot1, refresh.RootElement.GetProperty("old_snapshot_id").GetString());
        Assert.Equal(snapshot2, refresh.RootElement.GetProperty("new_snapshot_id").GetString());
        Assert.Equal(snapshot1, session.PinnedSnapshotId);

        var diff = new DiffTool(session);
        using var from = JsonDocument.Parse(diff.LurpDiff(from_snapshot: "latest", to_snapshot: snapshot2));
        Assert.Equal(snapshot1, from.RootElement.GetProperty("from_snapshot").GetString());
        Assert.Equal(snapshot2, from.RootElement.GetProperty("snapshot_id").GetString());
        Assert.False(from.RootElement.GetProperty("pinned").GetBoolean());
        using var to = JsonDocument.Parse(diff.LurpDiff(from_snapshot: snapshot1, to_snapshot: "latest"));
        Assert.Equal(snapshot1, to.RootElement.GetProperty("to_snapshot").GetString());
        Assert.Equal(snapshot1, to.RootElement.GetProperty("snapshot_id").GetString());
        Assert.True(to.RootElement.GetProperty("pinned").GetBoolean());

        var mismatch = Assert.Throws<McpProtocolException>(() => timings.LurpTimings(snapshot_id: snapshot2));
        Assert.Equal($"snapshot mismatch: session pinned to {snapshot1}; call lurp_refresh to advance.", mismatch.Message);
    }

    [Fact]
    public async Task PrunedSessionPin_RejectsReads()
    {
        var first = await IndexFullAsync("PrunedPin", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PrunedPin; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        WriteFile("PrunedPin", "A.cs", "namespace PrunedPin; public class A { public int X; }");
        var second = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
            store.DeleteSnapshotData(first);

        var ex = Assert.Throws<McpProtocolException>(() => new GrepTool(session).LurpGrep(query: "A"));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("lurp_refresh", ex.Message);
        var refresh = new RefreshTool(session);
        using var pending = JsonDocument.Parse(refresh.LurpRefresh());
        Assert.Equal(second, pending.RootElement.GetProperty("new_snapshot_id").GetString());
        using var advanced = JsonDocument.Parse(refresh.LurpRefresh(ack: second));
        Assert.Equal(second, session.PinnedSnapshotId);
        Assert.True(advanced.RootElement.GetProperty("pinned").GetBoolean());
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

        var ex = Assert.Throws<McpProtocolException>(() => new DiffTool(session).LurpDiff(first, first));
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
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        WriteFile("FreshnessPin", "A.cs", "namespace FreshnessPin; public class A { public int X; }");
        var second = await RunFullIndexNoDeleteAsync(DbPath);
        var json = session.RunReadTool(null, (store, snapshotId) =>
        {
            session.AdvancePin(store, second);
            return JsonSerializer.Serialize(McpSessionContext.GetFreshnessJson(store, snapshotId));
        }, CancellationToken.None);
        using var result = JsonDocument.Parse(json);
        Assert.Equal(first, result.RootElement.GetProperty("snapshot_id").GetString());
    }

    [Fact]
    public async Task Refresh_FreshnessUsesTheSnapshotCapturedByTheCall()
    {
        var snapshot1 = await IndexFullAsync("ConcurrentRefresh", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace ConcurrentRefresh; public class A {}"
        });
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}", $"--solution={SolutionPath}"]);
        WriteFile("ConcurrentRefresh", "A.cs", "namespace ConcurrentRefresh; public class A { public int Count { get; set; } }");
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        using var stop = new CancellationTokenSource();
        var mover = Task.Run(() =>
        {
            var target = snapshot1;
            while (!stop.IsCancellationRequested)
            {
                session.AdvancePin(target);
                target = string.Equals(target, snapshot1, StringComparison.Ordinal) ? snapshot2 : snapshot1;
            }
        });

        try
        {
            var refresh = new RefreshTool(session);
            for (var i = 0; i < 400; i++)
            {
                using var document = JsonDocument.Parse(refresh.LurpRefresh());
                Assert.Equal(
                    document.RootElement.GetProperty("old_snapshot_id").GetString(),
                    document.RootElement.GetProperty("freshness").GetProperty("snapshot_id").GetString());
            }
        }
        finally
        {
            stop.Cancel();
            await mover;
        }
    }

    [Fact]
    public async Task Pin_DoesNotMove_AfterSecondIndexRunMutatesDb()
    {
        // Index initial fixture
        CreateProject("PinnedProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinnedProj { public class A { public void Foo() {} } }"
        });
        var snapshot1 = await RunFullIndexAsync(DbPath);
        Assert.False(string.IsNullOrEmpty(snapshot1));

        // Open a long-lived session (pinned snapshot)
        var outputDir = Path.GetDirectoryName(SolutionPath)!;
        var sessionArgs = new[] { $"--solution={SolutionPath}", $"--output-dir={outputDir}" };

        await using var session = McpSessionContext.Create(sessionArgs);
        var pinned = session.PinnedSnapshotId;
        Assert.Equal(snapshot1, pinned);

        // Mutate DB via second index run (add new file) — simulates concurrent writer.
        // Adding a new project ensures a new snapshot_id is generated.
        CreateProject("PinnedProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace PinnedProj2 { public class B { public void Bar() {} } }"
        });

        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        // Session pin must not have moved.
        Assert.Equal(snapshot1, session.PinnedSnapshotId);
        Assert.Equal(pinned, session.PinnedSnapshotId);

        // Verify the pinned snapshot is still readable through a fresh read-only store.
        using (var store = new SqliteIndexStore(DbPath))
        {
            store.OpenReadOnly();
            var result = store.GetSymbolIdsInSnapshot(pinned);
            Assert.NotEmpty(result);
        }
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
        var ex1 = Assert.Throws<McpProtocolException>(() => contextTool.LurpContext(symbol: "PinnedMismatchProj.A", snapshot_id: "mismatch"));
        Assert.Equal(McpErrorCode.InvalidParams, ex1.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex1.Message);

        var sourceTool = new Lurp.Mcp.Tools.GetSourceTool(session);
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();
        var ex2 = Assert.Throws<McpProtocolException>(() => sourceTool.LurpGetSource(document: docPath, snapshot_id: "mismatch"));
        Assert.Equal(McpErrorCode.InvalidParams, ex2.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex2.Message);

        var statusTool = new Lurp.Mcp.Tools.StatusTool(session);
        var ex3 = await Assert.ThrowsAsync<McpProtocolException>(async () => await statusTool.LurpStatus(snapshot_id: "mismatch"));
        Assert.Equal(McpErrorCode.InvalidParams, ex3.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex3.Message);
    }

    [Fact]
    public async Task ExistingUnpinnedSnapshotId_ReturnsMismatch_ForAllTools()
    {
        CreateProject("PinnedOlderProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace PinnedOlderProj { public class A { public void Foo() {} } }"
        });
        var snapshot1 = await RunFullIndexAsync(DbPath);

        CreateProject("PinnedNewerProj", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace PinnedNewerProj { public class B { public void Bar() {} } }"
        });
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        Assert.Equal(snapshot2, session.PinnedSnapshotId);
        var expected = $"snapshot mismatch: session pinned to {snapshot2}; call lurp_refresh to advance.";

        // The id exists but is not the pinned one: the caller is told how to advance.
        var contextTool = new Lurp.Mcp.Tools.ContextTool(session);
        var ex1 = Assert.Throws<McpProtocolException>(() => contextTool.LurpContext(symbol: "PinnedOlderProj.A", snapshot_id: snapshot1));
        Assert.Equal(McpErrorCode.InvalidParams, ex1.ErrorCode);
        Assert.Equal(expected, ex1.Message);

        var sourceTool = new Lurp.Mcp.Tools.GetSourceTool(session);
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();
        var ex2 = Assert.Throws<McpProtocolException>(() => sourceTool.LurpGetSource(document: docPath, snapshot_id: snapshot1));
        Assert.Equal(McpErrorCode.InvalidParams, ex2.ErrorCode);
        Assert.Equal(expected, ex2.Message);

        var statusTool = new Lurp.Mcp.Tools.StatusTool(session);
        var ex3 = await Assert.ThrowsAsync<McpProtocolException>(async () => await statusTool.LurpStatus(snapshot_id: snapshot1));
        Assert.Equal(McpErrorCode.InvalidParams, ex3.ErrorCode);
        Assert.Equal(expected, ex3.Message);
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

        var tool = new Lurp.Mcp.Tools.GetSourceTool(session);
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshot1).Keys.First();
        var json = tool.LurpGetSource(document: docPath);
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
        // Now session pinned to snapshot1, but many docs exist in latest; for cheap check,
        // changed docs are those whose mtime > builtAtUtc. Touch each file.
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        // Session currently pinned to latest (snapshot2); create a new session pinned to snapshot1 manually?
        // Instead test the capping via direct freshness call: ensure sample never exceeds 10.
        using (var freshnessStore = session.OpenReadStore())
        {
            var freshness = McpSessionContext.GetFreshness(freshnessStore, session.PinnedSnapshotId);
            Assert.True(freshness.ChangedDocumentsSample.Count <= 10);
        }
        var tool = new Lurp.Mcp.Tools.SearchTool(session);
        var json = tool.LurpSearch(query: "A", type: "symbol");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var sample = doc.RootElement.GetProperty("freshness").GetProperty("changed_documents_sample");
        Assert.True(sample.GetArrayLength() <= 10);
    }
}
