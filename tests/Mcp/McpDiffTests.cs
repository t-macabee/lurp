using System.Text.Json.Nodes;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpDiffTests : IntegrationTestBase
{
    private async Task<string> IndexInitialAsync()
    {
        return await IndexFullAsync("DiffProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace DiffProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                }
                """
        });
    }

    private async Task<string> IndexSecondAsync()
    {
        WriteFile("DiffProj", "Models.cs", """
            namespace DiffProj {
                public class Foo {
                    public void Bar(int x) {}
                    public void Caller() { Bar(1); }
                    // A different return type keeps the differ from reading Bar -> NewMethod as a rename.
                    public int NewMethod() => 1;
                }
            }
            """);
        return await RunIncrementalIndexAsync();
    }

    private async Task<string> IndexThirdAsync()
    {
        WriteFile("DiffProj", "Models.cs", """
            namespace DiffProj {
                public class Foo {
                    public void Bar(int x) {}
                    public void Caller() { Bar(2); }
                    public int Extra() => 1;
                }
            }
            """);
        return await RunIncrementalIndexAsync();
    }

    private McpSessionContext CreateSession() => McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    private static List<(string ChangeId, string ChangeType, string SymbolId, string CreatedAtUtc)> ReadAllPages(DiffTool tool, string from, string to, int limit, out int changeCount, out int skipped)
    {
        var rows = new List<(string, string, string, string)>();
        changeCount = -1;
        skipped = -1;
        string? cursor = null;
        do
        {
            using var page = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from, to, limit: limit, cursor: cursor)));
            var root = page.RootElement;
            var count = root.GetProperty("page").GetProperty("total").GetInt32();
            var skip = root.GetProperty("skipped_comparisons").GetInt32();
            if (changeCount < 0)
            {
                changeCount = count;
                skipped = skip;
            }
            Assert.Equal(changeCount, count);
            Assert.Equal(skipped, skip);
            foreach (var row in root.GetProperty("changes").EnumerateArray())
                rows.Add((row.GetProperty("change_id").GetString()!, row.GetProperty("change_type").GetString()!,
                    row.GetProperty("symbol_id").GetString()!, row.GetProperty("created_at_utc").GetString()!));
            cursor = root.GetProperty("page").GetProperty("next_cursor").GetString();
        } while (cursor != null);
        return rows;
    }

    [Fact]
    public async Task Diff_RepeatedComputations_HaveStableChangeIds()
    {
        var from = await IndexInitialAsync();
        var to = await IndexSecondAsync();
        using var store = OpenStore(DbPath);
        var differ = new SemanticDiffer(store, store, store);
        var first = differ.ComputeDiff(from, to).Changes;
        var second = differ.ComputeDiff(from, to).Changes;
        Assert.NotEmpty(first);
        Assert.Equal(first.Select(c => c.ChangeId), second.Select(c => c.ChangeId));
    }

    [Fact]
    public async Task Diff_PagesAreStableAndBoundToBothSnapshots()
    {
        var from = await IndexInitialAsync();
        var to = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new DiffTool(session);
        List<string> ReadPages()
        {
            var ids = new List<string>();
            string? cursor = null;
            do
            {
                using var page = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from, to, limit: 2, cursor: cursor)));
                var root = page.RootElement;
                ids.AddRange(root.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("change_id").GetString()!));
                Assert.True(root.GetProperty("changes").GetArrayLength() <= 2);
                Assert.True(root.GetProperty("page").GetProperty("total").GetInt32() > 2);
                cursor = root.GetProperty("page").GetProperty("next_cursor").GetString();
            } while (cursor != null);
            return ids;
        }
        var first = ReadPages();
        Assert.Equal(first, ReadPages());
        Assert.Equal(first.Count, first.Distinct().Count());
        using var firstPage = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from, to, limit: 2)));
        var token = firstPage.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDiff(from, from, limit: 2, cursor: token)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public async Task Diff_ConsecutivePagesReuseOneComputation_AndReversePairReplacesIt()
    {
        var from = await IndexInitialAsync();
        var to = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new DiffTool(session);

        var all = ReadAllPages(tool, from, to, limit: 2, out var changeCount, out _);
        Assert.Equal(changeCount, all.Count);

        using var reread = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from, to, limit: 2)));
        var rereadRows = reread.RootElement.GetProperty("changes").EnumerateArray()
            .Select(row => (Id: row.GetProperty("change_id").GetString()!, Created: row.GetProperty("created_at_utc").GetString()!))
            .ToList();
        Assert.Equal(all.Take(2).Select(row => row.ChangeId), rereadRows.Select(row => row.Id));
        Assert.Equal(all.Take(2).Select(row => row.CreatedAtUtc), rereadRows.Select(row => row.Created));

        var reverse = ReadAllPages(tool, to, from, limit: 2, out _, out _);
        Assert.NotEmpty(reverse);
        Assert.NotEqual(all.Select(row => row.ChangeId), reverse.Select(row => row.ChangeId));

        using var forwardAgain = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from, to, limit: 2)));
        var forwardAgainRows = forwardAgain.RootElement.GetProperty("changes").EnumerateArray()
            .Select(row => (Id: row.GetProperty("change_id").GetString()!, Created: row.GetProperty("created_at_utc").GetString()!))
            .ToList();
        Assert.Equal(all.Take(2).Select(row => row.ChangeId), forwardAgainRows.Select(row => row.Id));
        Assert.NotEqual(all.Take(2).Select(row => row.CreatedAtUtc), forwardAgainRows.Select(row => row.Created));
    }

    [Fact]
    public async Task Diff_AcrossIntermediateSnapshot_HandListedAcrossPageSizes()
    {
        var a = await IndexInitialAsync();
        var b = await IndexSecondAsync();
        var c = await IndexThirdAsync();
        Assert.NotEqual(a, b);
        Assert.NotEqual(b, c);
        Assert.NotEqual(a, c);

        using (var store = OpenStore(DbPath))
        {
            Assert.NotEmpty(store.GetSemanticChanges(a, b));
            Assert.Empty(store.GetSemanticChanges(a, c));
        }

        await using var session = CreateSession();
        var tool = new DiffTool(session);

        var byOne = ReadAllPages(tool, a, c, limit: 1, out var count1, out var skipped1);
        var byTwo = ReadAllPages(tool, a, c, limit: 2, out var count2, out var skipped2);
        var byAll = ReadAllPages(tool, a, c, limit: 100, out var count100, out var skipped100);

        Assert.Equal(count1, byOne.Count);
        Assert.Equal(count1, count2);
        Assert.Equal(count1, count100);
        Assert.Equal(skipped1, skipped2);
        Assert.Equal(skipped1, skipped100);
        Assert.Equal(byOne.Select(row => (row.ChangeId, row.ChangeType, row.SymbolId)),
            byTwo.Select(row => (row.ChangeId, row.ChangeType, row.SymbolId)));
        Assert.Equal(byOne.Select(row => (row.ChangeId, row.ChangeType, row.SymbolId)),
            byAll.Select(row => (row.ChangeId, row.ChangeType, row.SymbolId)));
        Assert.Equal(byOne.Count, byOne.Select(row => row.ChangeId).Distinct().Count());

        var symbolChanges = byAll
            .Select(row => (Type: row.ChangeType, Symbol: SymbolId.DocCommentIdOf(row.SymbolId)))
            .Where(change => change.Type is "symbol_added" or "symbol_removed" or "symbol_renamed" or "symbol_moved" or "body_only_changed")
            .OrderBy(change => change.Symbol, StringComparer.Ordinal)
            .ThenBy(change => change.Type, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            [("symbol_removed", "M:DiffProj.Foo.Bar"),
             ("symbol_added", "M:DiffProj.Foo.Bar(System.Int32)"),
             ("body_only_changed", "M:DiffProj.Foo.Caller"),
             ("symbol_added", "M:DiffProj.Foo.Extra"),
             ("body_only_changed", "T:DiffProj.Foo")],
            symbolChanges);
    }

    [Fact]
    public async Task Diff_FromTo_Parity_WithDirectDiffer()
    {
        var snap1 = await IndexInitialAsync();
        var snap2 = await IndexSecondAsync();
        await using var session = CreateSession();
        var diff = new DiffTool(session);

        var json = McpToolText.Of(diff.LurpDiff(from_snapshot: snap1, to_snapshot: snap2));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(snap1, doc.RootElement.GetProperty("from_snapshot").GetString());
        Assert.Equal(snap2, doc.RootElement.GetProperty("to_snapshot").GetString());
        Assert.True(doc.RootElement.TryGetProperty("changes", out var changes));
        Assert.True(changes.GetArrayLength() > 0);
        Assert.True(doc.RootElement.TryGetProperty("page", out _));
        Assert.True(doc.RootElement.TryGetProperty("skipped_comparisons", out _));
        Assert.True(doc.RootElement.TryGetProperty("snapshot_id", out var sid) && sid.GetString() == snap2);
        Assert.True(doc.RootElement.TryGetProperty("freshness", out _));
        Assert.True(doc.RootElement.TryGetProperty("pinned", out _));

        using var store = OpenStore(DbPath);
        var differ = new SemanticDiffer(store, store, store);
        var (directChanges, _) = differ.ComputeDiff(snap1, snap2);
        Assert.Equal(directChanges.Count, changes.GetArrayLength());
        // Multiple edges can change for one symbol. Match each occurrence by key and detail.
        var remaining = directChanges.Select(change =>
            (Key: (change.ChangeType, change.SymbolId),
             Detail: change.DetailJson is { } detail ? JsonNode.Parse(detail) : null)).ToList();
        foreach (var row in changes.EnumerateArray())
        {
            var key = (row.GetProperty("change_type").GetString()!, row.GetProperty("symbol_id").GetString()!);
            var actualDetail = JsonNode.Parse(row.GetProperty("detail").GetRawText());
            var index = remaining.FindIndex(change => change.Key == key && JsonNode.DeepEquals(change.Detail, actualDetail));
            Assert.True(index >= 0, $"Unexpected change or detail for {key}: {actualDetail}");
            remaining.RemoveAt(index);
            Assert.True(row.TryGetProperty("change_id", out _));
            Assert.True(row.TryGetProperty("created_at_utc", out _));
        }
        Assert.Empty(remaining);
        Assert.Contains(directChanges, change => change.DetailJson is not null);

        var symbolChanges = changes.EnumerateArray().Select(row => (
            Type: row.GetProperty("change_type").GetString(),
            Symbol: SymbolId.DocCommentIdOf(row.GetProperty("symbol_id").GetString()!)))
            .Where(change => change.Type is "symbol_added" or "symbol_removed")
            .OrderBy(change => change.Symbol, StringComparer.Ordinal);
        Assert.Equal(
            [("symbol_removed", "M:DiffProj.Foo.Bar"),
             ("symbol_added", "M:DiffProj.Foo.Bar(System.Int32)"),
             ("symbol_added", "M:DiffProj.Foo.NewMethod")],
            symbolChanges);
    }

    [Fact]
    public void DiffCache_SameKeyComputesOnce_DifferentStampGenerationOrDirectionRecomputes()
    {
        var cache = new SessionDiffCache();
        var calls = 0;
        CachedSemanticDiff Compute()
        {
            calls++;
            return new CachedSemanticDiff([new SemanticChange { ChangeId = $"c{calls}" }], calls);
        }

        DiffCacheKey Key(string from, string to, int builtDay, long generation) => new(
            from, to,
            new SnapshotBuildStamp(from, Day(builtDay), Day(builtDay)),
            new SnapshotBuildStamp(to, Day(builtDay), Day(builtDay)),
            generation);
        static DateTime Day(int day) => new(2026, 1, day, 0, 0, 0, DateTimeKind.Utc);

        var key = Key("A", "B", 1, 1);
        var first = cache.GetOrCompute(key, Compute);
        Assert.Same(first, cache.GetOrCompute(key, Compute));
        Assert.Equal(1, calls);

        var restamped = cache.GetOrCompute(Key("A", "B", 2, 1), Compute);
        Assert.NotSame(first, restamped);
        Assert.Equal(2, calls);

        cache.GetOrCompute(Key("A", "B", 2, 2), Compute);
        Assert.Equal(3, calls);

        cache.GetOrCompute(Key("B", "A", 2, 2), Compute);
        Assert.Equal(4, calls);

        cache.GetOrCompute(Key("A", "B", 2, 2), Compute);
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task DiffCache_ConcurrentSameKeyCoalescesToOneCompute()
    {
        var cache = new SessionDiffCache();
        var key = CacheKey();
        var calls = 0;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        CachedSemanticDiff Compute()
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new CachedSemanticDiff([new SemanticChange { ChangeId = "only" }], 0);
        }

        var leader = Task.Run(() => cache.GetOrCompute(key, Compute));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var waiter = Task.Run(() => cache.GetOrCompute(key, Compute));
        Thread.Sleep(200);
        Assert.False(waiter.IsCompleted);

        release.Set();
        var leaderResult = await leader;
        Assert.Same(leaderResult, await waiter);
        Assert.Equal(1, calls);
        Assert.Same(leaderResult, cache.GetOrCompute(key, Compute));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DiffCache_WaiterCancellationLeavesLeaderToPublish()
    {
        var cache = new SessionDiffCache();
        var key = CacheKey();
        var calls = 0;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        CachedSemanticDiff Compute()
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new CachedSemanticDiff([new SemanticChange { ChangeId = "only" }], 0);
        }

        var leader = Task.Run(() => cache.GetOrCompute(key, Compute));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        using var waiterToken = new CancellationTokenSource();
        var waiter = Task.Run(() => cache.GetOrCompute(key, Compute, waiterToken.Token));
        Thread.Sleep(200);
        waiterToken.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiter);

        release.Set();
        var leaderResult = await leader;
        Assert.Equal(1, calls);
        Assert.Same(leaderResult, cache.GetOrCompute(key, Compute));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DiffCache_LeaderCancellation_WaiterRetriesAndPublishes()
    {
        var cache = new SessionDiffCache();
        var key = CacheKey();
        var calls = 0;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        using var leaderToken = new CancellationTokenSource();
        CachedSemanticDiff Compute()
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                throw new OperationCanceledException(leaderToken.Token);
            }
            return new CachedSemanticDiff([new SemanticChange { ChangeId = $"c{call}" }], call);
        }

        var leader = Task.Run(() => cache.GetOrCompute(key, Compute, leaderToken.Token));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var waiter = Task.Run(() => cache.GetOrCompute(key, Compute));
        Thread.Sleep(200);
        Assert.False(waiter.IsCompleted);

        leaderToken.Cancel();
        release.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await leader);
        var waiterResult = await waiter;
        Assert.Equal(2, calls);
        Assert.Same(waiterResult, cache.GetOrCompute(key, Compute));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DiffCache_InvalidateDuringFill_PreventsPublicationAndWaiterRecomputes()
    {
        var cache = new SessionDiffCache();
        var key = CacheKey();
        var calls = 0;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        CachedSemanticDiff Compute()
        {
            var call = Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new CachedSemanticDiff([new SemanticChange { ChangeId = $"c{call}" }], call);
        }

        var leader = Task.Run(() => cache.GetOrCompute(key, Compute));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var waiter = Task.Run(() => cache.GetOrCompute(key, Compute));
        Thread.Sleep(200);

        cache.Invalidate();
        release.Set();

        var leaderResult = await leader;
        var waiterResult = await waiter;
        Assert.NotSame(leaderResult, waiterResult);
        Assert.Equal(2, calls);
        Assert.Same(waiterResult, cache.GetOrCompute(key, Compute));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void DiffCache_CancelledComputePublishesNothing_AndShutdownStopsRetention()
    {
        var cache = new SessionDiffCache();
        var key = CacheKey();
        var calls = 0;
        CachedSemanticDiff Compute()
        {
            calls++;
            return new CachedSemanticDiff([new SemanticChange { ChangeId = $"c{calls}" }], calls);
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => cache.GetOrCompute(key, Compute, cancelled.Token));
        Assert.Equal(0, calls);

        using var during = new CancellationTokenSource();
        CachedSemanticDiff CancellingCompute()
        {
            calls++;
            during.Cancel();
            throw new OperationCanceledException(during.Token);
        }
        Assert.ThrowsAny<OperationCanceledException>(() => cache.GetOrCompute(key, CancellingCompute, during.Token));
        Assert.Equal(1, calls);

        var published = cache.GetOrCompute(key, Compute);
        Assert.Equal(2, calls);
        Assert.Same(published, cache.GetOrCompute(key, Compute));
        Assert.Equal(2, calls);

        cache.Shutdown();
        cache.GetOrCompute(key, Compute);
        Assert.Equal(3, calls);
        cache.GetOrCompute(key, Compute);
        Assert.Equal(4, calls);
    }

    private static DiffCacheKey CacheKey() => new(
        "A", "B",
        new SnapshotBuildStamp("A", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
        new SnapshotBuildStamp("B", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
        1);

    [Fact]
    public async Task Diff_EqualSnapshotsAndLatestAliasMovement()
    {
        var a = await IndexInitialAsync();
        var b = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new DiffTool(session);
        Assert.Equal(b, session.ActiveSnapshotId);

        var pinnedAB = ReadAllPages(tool, a, "latest", limit: 100, out _, out _);
        Assert.NotEmpty(pinnedAB);

        var c = await IndexThirdAsync();
        using (var advancedDoc = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from_snapshot: a, to_snapshot: "latest", limit: 100))))
        {
            Assert.Equal(c, advancedDoc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.Equal(c, advancedDoc.RootElement.GetProperty("to_snapshot").GetString());
            Assert.Equal(b, advancedDoc.RootElement.GetProperty("snapshot_updated").GetProperty("from").GetString());
            Assert.Equal(c, advancedDoc.RootElement.GetProperty("snapshot_updated").GetProperty("to").GetString());
        }
        Assert.Equal(c, session.ActiveSnapshotId);

        var movedAC = ReadAllPages(tool, a, "latest", limit: 100, out _, out _);
        var explicitAC = ReadAllPages(tool, a, c, limit: 100, out _, out _);
        Assert.Equal(explicitAC.Select(row => row.ChangeId), movedAC.Select(row => row.ChangeId));
        Assert.NotEqual(pinnedAB.Select(row => row.ChangeId), movedAC.Select(row => row.ChangeId));
        var explicitAgain = ReadAllPages(tool, a, c, limit: 100, out _, out _);
        Assert.Equal(explicitAgain.Select(row => row.ChangeId), ReadAllPages(tool, a, "latest", limit: 100, out _, out _).Select(row => row.ChangeId));

        var equalRows = ReadAllPages(tool, a, a, limit: 100, out var equalCount, out var equalSkipped);
        Assert.Equal(0, equalCount);
        Assert.Equal(0, equalSkipped);
        Assert.Empty(equalRows);

        var latestEqual = ReadAllPages(tool, "latest", "latest", limit: 100, out var latestEqualCount, out _);
        Assert.Equal(0, latestEqualCount);
        Assert.Empty(latestEqual);
    }

    [Fact]
    public async Task Diff_WrongCursorOnCachedPair_StillInvalidParamsAndCacheIntact()
    {
        var from = await IndexInitialAsync();
        var to = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new DiffTool(session);

        var all = ReadAllPages(tool, from, to, limit: 2, out _, out _);
        Assert.True(all.Count > 2);

        var badCursor = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDiff(from, to, limit: 2, cursor: "bad")));
        Assert.Equal(McpErrorCode.InvalidParams, badCursor.ErrorCode);

        using var firstPage = JsonDocument.Parse(McpToolText.Of(tool.LurpDiff(from, to, limit: 2)));
        var token = firstPage.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        var wrongPair = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDiff(to, from, limit: 2, cursor: token)));
        Assert.Equal(McpErrorCode.InvalidParams, wrongPair.ErrorCode);

        var again = ReadAllPages(tool, from, to, limit: 2, out _, out _);
        Assert.Equal(all.Select(row => row.ChangeId), again.Select(row => row.ChangeId));
        Assert.Equal(all.Select(row => row.CreatedAtUtc), again.Select(row => row.CreatedAtUtc));
    }

    [Fact]
    public async Task Diff_ForcedSameIdRebuild_StalePairRecomputes()
    {
        var from = await IndexInitialAsync();
        var to = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new DiffTool(session);

        var before = ReadAllPages(tool, from, to, limit: 100, out _, out _);
        var beforePairs = before
            .Select(row => (row.ChangeType, Symbol: SymbolId.DocCommentIdOf(row.SymbolId)))
            .ToList();
        Assert.Contains(("body_only_changed", "M:DiffProj.Foo.Caller"), beforePairs);
        Assert.DoesNotContain(before, row =>
            row.ChangeType == "signature_changed"
            && SymbolId.DocCommentIdOf(row.SymbolId) == "M:DiffProj.Foo.Caller");

        using (var connection = OpenDbConnection())
        using (var transaction = connection.BeginTransaction())
        {
            using (var stampCmd = connection.CreateCommand())
            {
                stampCmd.Transaction = transaction;
                stampCmd.CommandText = "UPDATE snapshots SET built_at_utc = @stamp WHERE snapshot_id = @snapshotId;";
                stampCmd.Parameters.AddWithValue("@stamp", "2027-01-01T00:00:00.0000000Z");
                stampCmd.Parameters.AddWithValue("@snapshotId", to);
                Assert.Equal(1, stampCmd.ExecuteNonQuery());
            }

            using (var metaCmd = connection.CreateCommand())
            {
                metaCmd.Transaction = transaction;
                metaCmd.CommandText = """
                    UPDATE snapshot_symbols
                    SET metadata_json = '{"signature":"void Caller(int x)"}'
                    WHERE snapshot_id = @snapshotId AND fqn LIKE '%Caller%';
                    """;
                metaCmd.Parameters.AddWithValue("@snapshotId", to);
                Assert.Equal(1, metaCmd.ExecuteNonQuery());
            }

            transaction.Commit();
        }

        var after = ReadAllPages(tool, from, to, limit: 100, out _, out _);
        var afterPairs = after
            .Select(row => (row.ChangeType, Symbol: SymbolId.DocCommentIdOf(row.SymbolId)))
            .OrderBy(pair => pair.ChangeType, StringComparer.Ordinal)
            .ThenBy(pair => pair.Symbol, StringComparer.Ordinal)
            .ToList();
        Assert.Contains(("signature_changed", "M:DiffProj.Foo.Caller"), afterPairs);
        Assert.DoesNotContain(("body_only_changed", "M:DiffProj.Foo.Caller"), afterPairs);
        var expectedPairs = beforePairs
            .Where(pair => pair != ("body_only_changed", "M:DiffProj.Foo.Caller"))
            .Append(("signature_changed", "M:DiffProj.Foo.Caller"))
            .OrderBy(pair => pair.Item1, StringComparer.Ordinal)
            .ThenBy(pair => pair.Item2, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(expectedPairs, afterPairs);
        Assert.Equal(before.Count, after.Count);
    }

    [Fact]
    public async Task Diff_CancelledToken_ThrowsAndNextRequestSucceeds()
    {
        var from = await IndexInitialAsync();
        var to = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new DiffTool(session);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => McpToolText.Of(tool.LurpDiff(from, to, cancellationToken: cancelled.Token)));

        var rows = ReadAllPages(tool, from, to, limit: 100, out var changeCount, out _);
        Assert.Equal(changeCount, rows.Count);
        Assert.NotEmpty(rows);
    }

    [Fact]
    public async Task Diff_MissingSnapshot_ReturnsInvalidParams()
    {
        var snap1 = await IndexInitialAsync();
        var snap2 = await IndexSecondAsync();
        await using var session = CreateSession();
        var diff = new DiffTool(session);

        var ex1 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(diff.LurpDiff(from_snapshot: "nonexistent", to_snapshot: snap2)));
        Assert.Equal(McpErrorCode.InvalidParams, ex1.ErrorCode);
        Assert.Equal("snapshot 'nonexistent' not found.", ex1.Message);
        var ex2 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(diff.LurpDiff(from_snapshot: snap1, to_snapshot: "nonexistent")));
        Assert.Equal(McpErrorCode.InvalidParams, ex2.ErrorCode);
        Assert.Equal("snapshot 'nonexistent' not found.", ex2.Message);
        var ex3 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(diff.LurpDiff(from_snapshot: null, to_snapshot: snap2)));
        Assert.Equal(McpErrorCode.InvalidParams, ex3.ErrorCode);
        Assert.Equal("from_snapshot is required.", ex3.Message);
        var ex4 = Assert.Throws<McpProtocolException>(() => McpToolText.Of(diff.LurpDiff(from_snapshot: snap1, to_snapshot: null)));
        Assert.Equal(McpErrorCode.InvalidParams, ex4.ErrorCode);
        Assert.Equal("to_snapshot is required.", ex4.Message);
    }
}
