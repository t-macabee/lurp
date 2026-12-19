using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Tests.Mcp;

/// <summary>
///     MCP boundary and concurrency contract tests (audit B5 burst tests 1, 1b,
///     2, 3 and A1 <c>McpBoundaryTests</c>): per-call read-only connections must
///     survive parallel calls, the pin must stay coherent under a concurrent
///     refresh, reads must keep working while a writer is running, inputs above
///     the documented caps must be rejected, and <c>lurp_index</c> must refuse to
///     run without a session solution.
/// </summary>
public sealed class McpBoundaryTests : IntegrationTestBase
{
    private const string Source =
        """
        namespace BurstProj {
            public class Foo {
                public void Bar() {}
                public void Caller() { Bar(); }
            }
        }
        """;

    private async Task<(string SnapshotId, string SymbolId, string DocumentPath)> IndexAsync()
    {
        CreateProject("BurstProj", new Dictionary<string, string> { ["Models.cs"] = Source });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        var symbolId = store.GetSymbolIdsInSnapshot(snapshotId).First(id =>
            store.GetSymbolInfo(id, snapshotId)?.FullyQualifiedName?.Contains("BurstProj.Foo") == true &&
            store.GetSymbolInfo(id, snapshotId)?.Kind == IndexedSymbolKind.Type);
        var documentPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First();
        store.Close();
        return (snapshotId, symbolId, documentPath);
    }

    private McpSessionContext CreateSession()
    {
        return McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
    }

    [Fact]
    public void RequirePositiveAtMost_ValidatesDefaultLowerAndUpperBounds()
    {
        Assert.Equal(3, McpLimits.RequirePositiveAtMost(null, 3, 5, "x"));
        Assert.Equal(1, McpLimits.RequirePositiveAtMost(1, 3, 5, "x"));
        Assert.Equal(5, McpLimits.RequirePositiveAtMost(5, 3, 5, "x"));

        foreach (var value in new[] { 0, -1 })
        {
            var error = Assert.Throws<McpProtocolException>(() => McpLimits.RequirePositiveAtMost(value, 3, 5, "x"));
            Assert.Equal("x must be a positive integer.", error.Message);
        }

        var aboveMax = Assert.Throws<McpProtocolException>(() => McpLimits.RequirePositiveAtMost(6, 3, 5, "x"));
        Assert.Equal("x must be <= 5.", aboveMax.Message);
    }

    [Fact]
    public void RequireOptionalPositiveAtMost_NullPasses_ZeroAndNegativeFail_AboveMaxFails()
    {
        Assert.Null(McpLimits.RequireOptionalPositiveAtMost(null, 5, "x"));
        Assert.Equal(1, McpLimits.RequireOptionalPositiveAtMost(1, 5, "x"));
        Assert.Equal(5, McpLimits.RequireOptionalPositiveAtMost(5, 5, "x"));

        foreach (var value in new[] { 0, -1 })
        {
            var error = Assert.Throws<McpProtocolException>(() => McpLimits.RequireOptionalPositiveAtMost(value, 5, "x"));
            Assert.Equal("x must be a positive integer.", error.Message);
        }

        var aboveMax = Assert.Throws<McpProtocolException>(() => McpLimits.RequireOptionalPositiveAtMost(6, 5, "x"));
        Assert.Equal("x must be <= 5.", aboveMax.Message);
    }

    [Fact]
    public void PayloadCeiling_CountsTheFinalCompactTextOnce_InUtf8Bytes()
    {
        var payload = new { text = "café 😀 \"x\" \\ <tag>" };
        const string expected = """{"text":"caf\u00E9 \uD83D\uDE00 \u0022x\u0022 \\ \u003Ctag\u003E"}""";
        var expectedBytes = Encoding.UTF8.GetByteCount(expected);

        var accepted = McpToolResult.Success(payload, expectedBytes);
        Assert.Equal(expected, McpToolText.Of(accepted));
        Assert.Equal(expected, McpToolText.StructuredOf(accepted).GetRawText());
        Assert.Equal(expected, McpToolText.Of(McpToolResult.Success(payload, expectedBytes + 1000)));
        Assert.Equal(expected, McpToolText.Of(McpToolResult.Success(payload)));

        var rejected = Assert.Throws<McpProtocolException>(() => McpToolResult.Success(payload, expectedBytes - 1));
        Assert.Equal(McpErrorCode.InvalidParams, rejected.ErrorCode);
        Assert.Contains($"payload is {expectedBytes} UTF-8 bytes", rejected.Message, StringComparison.Ordinal);
        Assert.Contains($"over the {expectedBytes - 1}-byte ceiling", rejected.Message, StringComparison.Ordinal);
        Assert.Contains("Narrow the scope or raise max_bytes", rejected.Message, StringComparison.Ordinal);

        var element = JsonSerializer.SerializeToElement(payload, LurpJsonOptions.Compact);
        Assert.Equal(expected, McpToolText.Of(McpToolResult.Success(element, expectedBytes)));
        Assert.Throws<McpProtocolException>(() => McpToolResult.Success(element, expectedBytes - 1));
    }

    private sealed class FrozenTimeProvider : TimeProvider
    {
        private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => 0;

        public override DateTimeOffset GetUtcNow() => Epoch;
    }

    private McpSessionContext CreateFrozenSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"], timeProvider: new FrozenTimeProvider());

    private static string CallReadTool(McpSessionContext session, string tool, string symbolId, string documentPath, string snapshotId, int? maxBytes) =>
        tool switch
        {
            "annotations" => McpToolText.Of(new AnnotationsTool(session).LurpGetAnnotations(max_bytes: maxBytes)),
            "context" => McpToolText.Of(new ContextTool(session).LurpContext(symbol: symbolId, max_bytes: maxBytes)),
            "dead_candidates" => McpToolText.Of(new DeadCandidatesTool(session).LurpDeadCandidates(max_bytes: maxBytes)),
            "diagnostics" => McpToolText.Of(new DiagnosticsTool(session).LurpDiagnostics(max_bytes: maxBytes)),
            "diff" => McpToolText.Of(new DiffTool(session).LurpDiff(from_snapshot: snapshotId, to_snapshot: snapshotId, max_bytes: maxBytes)),
            "get_source" => McpToolText.Of(new GetSourceTool(session).LurpGetSource(document: documentPath, max_bytes: maxBytes)),
            "get_symbol" => McpToolText.Of(new GetSymbolTool(session).LurpGetSymbol(symbol: symbolId, max_bytes: maxBytes)),
            "grep" => McpToolText.Of(new GrepTool(session).LurpGrep(query: "Bar", max_bytes: maxBytes)),
            "impact" => McpToolText.Of(new ImpactTool(session).LurpImpact(symbol: symbolId, max_bytes: maxBytes)),
            "query" => McpToolText.Of(new QueryTool(session).LurpQuery(symbol: symbolId, max_bytes: maxBytes)),
            "navigate" => McpToolText.Of(new NavigateTool(session).LurpNavigate(file: documentPath, line: 3, max_bytes: maxBytes)),
            "outline" => McpToolText.Of(new OutlineTool(session).LurpOutline(document: documentPath, max_bytes: maxBytes)),
            "search" => McpToolText.Of(new SearchTool(session).LurpSearch(query: "Foo", max_bytes: maxBytes)),
            "timings" => McpToolText.Of(new TimingsTool(session).LurpTimings(max_bytes: maxBytes)),
            _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null)
        };

    private static readonly string[] ContextSections =
        ["contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source"];

    private static int SourceLines(string? source) =>
        string.IsNullOrEmpty(source) ? 0 : source.TrimEnd('\n').Split('\n').Length;

    private static int CutUnits(string tool, string reply)
    {
        using var document = JsonDocument.Parse(reply);
        var root = document.RootElement;
        return tool switch
        {
            "navigate" or "timings" => 0,
            "get_source" => SourceLines(root.GetProperty("source").GetString()),
            "get_symbol" => SourceLines(root.GetProperty("items")[0].TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null),
            "context" => ContextSections.Sum(section => root.GetProperty("capsule").GetProperty(section).GetProperty("returned").GetInt32()),
            _ => root.GetProperty("page").GetProperty("returned").GetInt32()
        };
    }

    private static void AssertCutMarked(string tool, string reply)
    {
        using var document = JsonDocument.Parse(reply);
        var root = document.RootElement;
        switch (tool)
        {
            case "get_source":
                Assert.True(root.GetProperty("truncated").GetBoolean(), $"{tool}: the cut reply is not marked truncated.");
                break;
            case "get_symbol":
                Assert.True(root.GetProperty("items")[0].GetProperty("source_truncated").GetBoolean(), $"{tool}: the cut source is not marked.");
                break;
            case "context":
                break;
            default:
                var pageEnd = root.GetProperty("page").GetProperty("page_end").GetString();
                Assert.True(pageEnd is "size" or "truncated", $"{tool}: the cut page has page_end {pageEnd}.");
                if (pageEnd == "size")
                    Assert.False(string.IsNullOrEmpty(root.GetProperty("page").GetProperty("next_cursor").GetString()), $"{tool}: a size-ended page has no cursor.");
                break;
        }
    }

    private static readonly string[] CeilingTools =
        ["annotations", "context", "dead_candidates", "diagnostics", "diff", "get_source", "get_symbol", "grep", "impact", "query", "navigate", "outline", "search", "timings"];

    [Fact]
    public async Task MaxBytes_ExactBytesSucceedIdentically_OneBelowFails_OnEveryReadTool()
    {
        var (snapshotId, symbolId, documentPath) = await IndexAsync();
        await using var session = CreateFrozenSession();
        var tested = new List<(string Tool, int Units, bool Trimmed)>();

        foreach (var tool in CeilingTools)
        {
            var unbounded = CallReadTool(session, tool, symbolId, documentPath, snapshotId, null);
            var bytes = Encoding.UTF8.GetByteCount(unbounded);

            Assert.Equal(unbounded, CallReadTool(session, tool, symbolId, documentPath, snapshotId, bytes));
            Assert.Equal(unbounded, CallReadTool(session, tool, symbolId, documentPath, snapshotId, bytes + 1000));

            var units = CutUnits(tool, unbounded);
            string? trimmed = null;
            McpProtocolException? rejected = null;
            try
            {
                trimmed = CallReadTool(session, tool, symbolId, documentPath, snapshotId, bytes - 1);
            }
            catch (McpProtocolException ex)
            {
                rejected = ex;
            }

            if (units < 2)
            {
                Assert.True(rejected is not null, $"{tool}: a reply with {units} cut units was not rejected under max_bytes={bytes - 1}.");
                Assert.Equal(McpErrorCode.InvalidParams, rejected.ErrorCode);
                Assert.Equal($"max_bytes: the payload is {bytes} UTF-8 bytes, over the {bytes - 1}-byte ceiling. Narrow the scope or raise max_bytes.",
                    rejected.Message);
            }
            else if (trimmed is not null)
            {
                Assert.True(Encoding.UTF8.GetByteCount(trimmed) <= bytes - 1,
                    $"{tool}: a reply trimmed under max_bytes={bytes - 1} still has {Encoding.UTF8.GetByteCount(trimmed)} bytes");
                var kept = CutUnits(tool, trimmed);
                Assert.True(kept >= (tool == "context" ? 0 : 1) && kept < units, $"{tool}: kept {kept} of {units} units after the cut.");
                AssertCutMarked(tool, trimmed);
            }
            else
            {
                Assert.Equal(McpErrorCode.InvalidParams, rejected!.ErrorCode);
                var match = System.Text.RegularExpressions.Regex.Match(rejected.Message,
                    @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the (\d+)-byte ceiling\. Narrow the scope or raise max_bytes\.$");
                Assert.True(match.Success, $"{tool}: {rejected.Message}");
                Assert.True(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= bytes,
                    $"{tool}: rejected a cut page smaller than the whole reply: {rejected.Message}");
                Assert.Equal(bytes - 1, int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
            }
            tested.Add((tool, units, trimmed is not null));
        }

        Assert.Contains(("navigate", 0, false), tested);
        Assert.Contains(("timings", 0, false), tested);
        Assert.Contains(tested, static entry => entry.Trimmed);
        Assert.Contains(tested, static entry => entry.Units < 2 && entry.Tool is not ("navigate" or "timings"));

        var refresh = McpToolText.Of(new RefreshTool(session).LurpRefresh(max_bytes: 400_000));
        Assert.Contains(snapshotId, refresh, StringComparison.Ordinal);
        var refreshRejected = Assert.Throws<McpProtocolException>(() => McpToolText.Of(new RefreshTool(session).LurpRefresh(max_bytes: 1)));
        Assert.Contains("1-byte ceiling", refreshRejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxBytes_InvalidValues_AreRejectedByEveryReadToolBeforeWork()
    {
        await IndexAsync();
        await using var session = CreateFrozenSession();

        var invalidCalls = new (string Tool, Func<int?, CallToolResult> Call)[]
        {
            ("annotations", mb => new AnnotationsTool(session).LurpGetAnnotations(max_bytes: mb)),
            ("context", mb => new ContextTool(session).LurpContext(max_bytes: mb)),
            ("dead_candidates", mb => new DeadCandidatesTool(session).LurpDeadCandidates(max_bytes: mb)),
            ("diagnostics", mb => new DiagnosticsTool(session).LurpDiagnostics(max_bytes: mb)),
            ("diff", mb => new DiffTool(session).LurpDiff(max_bytes: mb)),
            ("get_source", mb => new GetSourceTool(session).LurpGetSource(max_bytes: mb)),
            ("get_symbol", mb => new GetSymbolTool(session).LurpGetSymbol(max_bytes: mb)),
            ("grep", mb => new GrepTool(session).LurpGrep(max_bytes: mb)),
            ("impact", mb => new ImpactTool(session).LurpImpact(max_bytes: mb)),
            ("query", mb => new QueryTool(session).LurpQuery(max_bytes: mb)),
            ("navigate", mb => new NavigateTool(session).LurpNavigate(max_bytes: mb)),
            ("outline", mb => new OutlineTool(session).LurpOutline(max_bytes: mb)),
            ("refresh", mb => new RefreshTool(session).LurpRefresh(max_bytes: mb)),
            ("search", mb => new SearchTool(session).LurpSearch(max_bytes: mb)),
            ("timings", mb => new TimingsTool(session).LurpTimings(max_bytes: mb)),
        };
        Assert.Equal(15, invalidCalls.Length);

        foreach (var (tool, call) in invalidCalls)
        {
            foreach (var value in new[] { 0, -3 })
            {
                var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(call(value)));
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
                Assert.Equal("max_bytes must be a positive integer.", ex.Message);
            }

            var aboveMax = Assert.Throws<McpProtocolException>(() => McpToolText.Of(call(400_001)));
            Assert.Equal(McpErrorCode.InvalidParams, aboveMax.ErrorCode);
            Assert.Equal("max_bytes must be <= 400000.", aboveMax.Message);
            _ = tool;
        }

        var status = McpToolText.Of(await new StatusTool(session).LurpStatus(sections: "freshness", max_bytes: 1));
        Assert.Contains("\"freshness\"", status, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteTools_CarryExpectedAnnotations()
    {
        // ReadOnly=false so a client can see the surface is not read-only, and
        // Destructive=true on retract so hosts can gate a hard delete behind
        // confirmation.
        var index = typeof(IndexTool).GetMethod(nameof(IndexTool.LurpIndex))!.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.False(index.ReadOnly);

        var retract = typeof(RetractAnnotationTool).GetMethod(nameof(RetractAnnotationTool.LurpRetractAnnotation))!
            .GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.False(retract.ReadOnly);
        Assert.True(retract.Destructive);
    }

    [Fact]
    public async Task Index_WithoutSessionSolution_IsRejectedWithInvalidParams()
    {
        await IndexAsync();
        // No --solution= on the session: the per-call solution parameter is gone,
        // so there is nothing to index and the tool must say so.
        await using var session = McpSessionContext.Create([$"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
        var state = new McpIndexSessionState();
        var tool = new IndexTool(session, state);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpIndex(strategy: "full")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("no solution configured", ex.Message);
        Assert.Null(state.Current);
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("snippet_tokens")]
    public async Task Search_AboveCap_IsRejected(string parameter)
    {
        await IndexAsync();
        await using var session = CreateSession();
        var tool = new SearchTool(session);

        var ex = parameter == "limit"
            ? Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpSearch(query: "Foo", limit: 501)))
            : Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpSearch(query: "Foo", snippet_tokens: 2001)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("<= ", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task Search_SnippetTokensBelowOne_IsRejected(int snippetTokens)
    {
        await IndexAsync();
        await using var session = CreateSession();
        var tool = new SearchTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpSearch(query: "Foo", snippet_tokens: snippetTokens)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("snippet_tokens must be a positive integer.", ex.Message);
    }

    [Fact]
    public async Task Context_AboveCaps_IsRejected()
    {
        var (_, symbolId, _) = await IndexAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var budget = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpContext(symbol: symbolId, content_budget: 400_001)));
        Assert.Equal(McpErrorCode.InvalidParams, budget.ErrorCode);

        var hops = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpContext(symbol: symbolId, max_hops: 21)));
        Assert.Equal(McpErrorCode.InvalidParams, hops.ErrorCode);
    }

    [Fact]
    public async Task Impact_AboveCaps_IsRejected()
    {
        var (_, symbolId, _) = await IndexAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var depth = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: symbolId, max_depth: 21)));
        Assert.Equal(McpErrorCode.InvalidParams, depth.ErrorCode);

        var limit = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: symbolId, limit: 501)));
        Assert.Equal(McpErrorCode.InvalidParams, limit.ErrorCode);
    }

    [Fact]
    public async Task Outline_AboveCap_IsRejected()
    {
        var (_, _, documentPath) = await IndexAsync();
        await using var session = CreateSession();
        var tool = new OutlineTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpOutline(document: documentPath, limit: 501)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public async Task ParallelReadCalls_AllSucceed_AndMatchSequentialResults()
    {
        var (snapshotId, symbolId, documentPath) = await IndexAsync();
        await using var session = CreateSession();

        var search = new SearchTool(session);
        var grep = new GrepTool(session);
        var getSource = new GetSourceTool(session);
        var outline = new OutlineTool(session);
        var impact = new ImpactTool(session);
        var dead = new DeadCandidatesTool(session);

        // Sequential baseline for the search shape (per-call freshness timestamps
        // differ, so compare the stable payload slice).
        var baseline = JsonDocument.Parse(McpToolText.Of(search.LurpSearch(query: "Foo", type: "symbol")))
            .RootElement.GetProperty("results").GetRawText();

        const int callCount = 200;
        var failures = new ConcurrentBag<Exception>();
        var mismatches = new ConcurrentBag<string>();

        var tasks = new List<Task>(callCount);
        for (var i = 0; i < callCount; i++)
        {
            var kind = i % 6;
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    string json = kind switch
                    {
                        0 => McpToolText.Of(search.LurpSearch(query: "Foo", type: "symbol")),
                        1 => McpToolText.Of(grep.LurpGrep(query: "Bar")),
                        2 => McpToolText.Of(getSource.LurpGetSource(document: documentPath)),
                        3 => McpToolText.Of(outline.LurpOutline(document: documentPath)),
                        4 => McpToolText.Of(impact.LurpImpact(symbol: symbolId, direction: "downstream")),
                        _ => McpToolText.Of(dead.LurpDeadCandidates())
                    };

                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.GetProperty("snapshot_id").GetString() != snapshotId)
                        mismatches.Add($"snapshot mismatch in burst call {kind}");
                    if (kind == 0)
                    {
                        var results = doc.RootElement.GetProperty("results").GetRawText();
                        if (!string.Equals(results, baseline, StringComparison.Ordinal))
                            mismatches.Add("search results differ from the sequential baseline");
                    }
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }));
        }

        await Task.WhenAll(tasks);

        Assert.Empty(failures);
        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task ParallelReadCalls_DuringRefreshAck_AllSucceed_AndPinAdvances()
    {
        var (snapshot1, _, _) = await IndexAsync();

        await using var session = CreateSession();
        Assert.Equal(snapshot1, session.PinnedSnapshotId);
        var search = new SearchTool(session);

        // Produce a second snapshot without moving the session pin.
        CreateProject("BurstProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace BurstProj2 { public class B { public void Bar() {} } }"
        });
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);
        Assert.Equal(snapshot1, session.PinnedSnapshotId);

        var failures = new ConcurrentBag<Exception>();
        var refresh = new RefreshTool(session);
        var readings = Enumerable.Range(0, 100).Select(_ => Task.Run(() =>
        {
            try { search.LurpSearch(query: "Bar", type: "symbol"); }
            catch (Exception ex) { failures.Add(ex); }
        })).ToList();

        // Advance the pin while the reads are in flight: per-call connections make
        // this safe, and every call must still return a pinned snapshot id.
        var refreshJson = McpToolText.Of(refresh.LurpRefresh(ack: snapshot2));
        using var refreshDoc = JsonDocument.Parse(refreshJson);
        Assert.True(refreshDoc.RootElement.GetProperty("pinned").GetBoolean());

        await Task.WhenAll(readings);

        Assert.Empty(failures);
        Assert.Equal(snapshot2, session.PinnedSnapshotId);
    }

    [Fact]
    public async Task ParallelReadCalls_DuringBackgroundIndex_AllSucceed()
    {
        await IndexAsync();

        CreateProject("BurstProj2", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace BurstProj2 { public class B { public void Bar() {} } }"
        });

        await using var session = CreateSession();
        var indexState = new McpIndexSessionState();
        var indexTool = new IndexTool(session, indexState);
        var search = new SearchTool(session);
        var grep = new GrepTool(session);

        var jsonStart = McpToolText.Of(indexTool.LurpIndex(strategy: "full"));
        using var startDoc = JsonDocument.Parse(jsonStart);
        Assert.Equal("running", startDoc.RootElement.GetProperty("status").GetString());

        var failures = new ConcurrentBag<Exception>();
        var tasks = new List<Task>();
        for (var i = 0; i < 100; i++)
        {
            var kind = i % 2;
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    _ = kind == 0 ? McpToolText.Of(search.LurpSearch(query: "Foo", type: "symbol")) : McpToolText.Of(grep.LurpGrep(query: "Foo"));
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }));
        }

        await Task.WhenAll(tasks);

        var background = indexState.Current?.BackgroundTask;
        Assert.NotNull(background);
        await background!;

        var snapshot = indexState.Snapshot();
        Assert.NotNull(snapshot);
        Assert.Equal("completed", snapshot!.Status);
        Assert.Empty(failures);
    }

    private static SqliteIndexStore CaptureSync(McpSessionContext session)
    {
        SqliteIndexStore? captured = null;
        session.RunReadTool(null, (store, _) =>
        {
            captured = store;
            return "\"ok\"";
        }, CancellationToken.None);
        return captured!;
    }

    private static async Task<SqliteIndexStore> CaptureAsync(McpSessionContext session)
    {
        SqliteIndexStore? captured = null;
        await session.RunReadToolAsync(null, (store, _) =>
        {
            captured = store;
            return Task.FromResult("\"ok\"");
        }, CancellationToken.None);
        return captured!;
    }

    [Fact]
    public async Task SequentialReads_ReuseOnePooledStore_AcrossSyncDirectAndAsyncPaths()
    {
        await IndexAsync();
        await using var session = CreateSession();

        var directFirst = session.OpenReadStore();
        directFirst.Dispose();
        var directSecond = session.OpenReadStore();
        try
        {
            Assert.Same(directFirst, directSecond);
        }
        finally
        {
            directSecond.Dispose();
        }

        var sync = CaptureSync(session);
        Assert.Same(directFirst, sync);

        var asyncStore = await CaptureAsync(session);
        Assert.Same(sync, asyncStore);
    }

    [Fact]
    public async Task OverlappingReads_UseAtMostTwoStores_AndThirdWaitsCancellably()
    {
        await IndexAsync();
        await using var session = CreateSession();

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqliteIndexStore? firstStore = null;
        SqliteIndexStore? secondStore = null;
        SqliteIndexStore? thirdStore = null;

        var first = session.RunReadToolAsync(null, async (store, _) =>
        {
            firstStore = store;
            firstStarted.TrySetResult();
            await release.Task;
            return "\"first\"";
        }, CancellationToken.None);
        var second = session.RunReadToolAsync(null, async (store, _) =>
        {
            secondStore = store;
            secondStarted.TrySetResult();
            await release.Task;
            return "\"second\"";
        }, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotSame(firstStore, secondStore);

        using var thirdToken = new CancellationTokenSource();
        var third = session.RunReadToolAsync(null, async (store, _) =>
        {
            thirdStore = store;
            thirdStarted.TrySetResult();
            await release.Task;
            return "\"third\"";
        }, thirdToken.Token);

        await Task.Delay(300);
        Assert.False(thirdStarted.Task.IsCompleted);

        thirdToken.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(thirdStore);

        release.TrySetResult();
        Assert.Equal("\"first\"", await first.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("\"second\"", await second.WaitAsync(TimeSpan.FromSeconds(30)));

        var retryStore = await CaptureAsync(session);
        Assert.True(ReferenceEquals(retryStore, firstStore) || ReferenceEquals(retryStore, secondStore));
    }

    [Fact]
    public async Task ReadAfterSqliteError_DiscardsTheStore()
    {
        await IndexAsync();
        await using var session = CreateSession();

        var before = CaptureSync(session);
        Assert.Same(before, CaptureSync(session));

        var ex = Assert.Throws<McpProtocolException>(() => session.RunReadTool(null, (store, _) =>
        {
            var field = typeof(SqliteIndexStore).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic);
            var connection = Assert.IsType<SqliteConnection>(field!.GetValue(store));
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM table_that_does_not_exist_1b16;";
            command.ExecuteScalar();
            return "\"unreachable\"";
        }, CancellationToken.None));
        Assert.Equal(McpErrorCode.InternalError, ex.ErrorCode);

        Assert.NotSame(before, CaptureSync(session));
        Assert.Same(CaptureSync(session), CaptureSync(session));
    }

    [Fact]
    public async Task ReadAfterCancellation_DiscardsTheStore()
    {
        await IndexAsync();
        await using var session = CreateSession();

        var before = CaptureSync(session);

        Assert.ThrowsAny<OperationCanceledException>(() => session.RunReadTool<string>(null, (_, _) =>
            throw new OperationCanceledException(), CancellationToken.None));

        Assert.NotSame(before, CaptureSync(session));
        Assert.Same(CaptureSync(session), CaptureSync(session));
    }

    [Fact]
    public async Task SessionDisposal_CancelsWaiters_DrainsActiveCalls_AndClosesAdmission()
    {
        await IndexAsync();
        await using var session = CreateSession();
        var search = new SearchTool(session);
        _ = search.LurpSearch(query: "Foo", type: "symbol");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var first = session.RunReadToolAsync(null, async (_, _) =>
            {
                firstStarted.TrySetResult();
                await release.Task;
                return "\"first\"";
            }, CancellationToken.None);
            var second = session.RunReadToolAsync(null, async (_, _) =>
            {
                secondStarted.TrySetResult();
                await release.Task;
                return "\"second\"";
            }, CancellationToken.None);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var third = session.RunReadToolAsync(null, async (_, _) =>
            {
                thirdStarted.TrySetResult();
                await release.Task;
                return "\"third\"";
            }, CancellationToken.None);
            Assert.False(thirdStarted.Task.IsCompleted);

            var disposal = session.DisposeAsync().AsTask();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(disposal.IsCompleted);

            release.TrySetResult();
            Assert.Equal("\"first\"", await first.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal("\"second\"", await second.WaitAsync(TimeSpan.FromSeconds(30)));
            await disposal.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Throws<ObjectDisposedException>(() => session.OpenReadStore());
        await session.DisposeAsync();
    }

    [Fact]
    public async Task SchemaSwap_IsDetectedOnTheReusedStore_ThenRecoversWithAFreshStore()
    {
        await IndexAsync();
        await using var session = CreateSession();
        var search = new SearchTool(session);
        var before = CaptureSync(session);
        Assert.Same(before, CaptureSync(session));

        using (var connection = TestDatabase.Open(DbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO schema_metadata (version, applied_at_utc, migration_id) VALUES ({MigrationRunner.LatestVersion + 1}, '2030-01-01T00:00:00.0000000Z', 'FutureMigration');";
            command.ExecuteNonQuery();
        }

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(search.LurpSearch(query: "Foo", type: "symbol")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal($"Index database at {DbPath} uses schema v{MigrationRunner.LatestVersion + 1}, newer than this Lurp (v{MigrationRunner.LatestVersion}). Update Lurp.", ex.Message);

        using (var connection = TestDatabase.Open(DbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM schema_metadata WHERE version > {MigrationRunner.LatestVersion};";
            command.ExecuteNonQuery();
        }

        _ = search.LurpSearch(query: "Foo", type: "symbol");
        Assert.NotSame(before, CaptureSync(session));
    }

    [Fact]
    public async Task DatabaseReplacementAtSamePath_IsPickedUpOnNextRead()
    {
        var (snapshotId, _, _) = await IndexAsync();

        var replacementPath = DbPath + ".replacement";
        File.Copy(DbPath, replacementPath);
        const string replacementSnapshotId = "snap-replacement-1b16";
        using (var store = OpenStore(replacementPath))
        {
            var existing = store.LoadSnapshotMetadata(snapshotId)!;
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = replacementSnapshotId,
                WorkspaceId = existing.WorkspaceId,
                GitRoot = existing.GitRoot,
                SolutionPath = existing.SolutionPath,
                CreatedAtUtc = DateTime.UtcNow
            });
            store.MarkSnapshotComplete(replacementSnapshotId);
            store.MarkSnapshotSelected(replacementSnapshotId, DateTime.UtcNow.AddMinutes(1));
            store.Close();
        }

        await using var session = CreateSession();
        var before = CaptureSync(session);

        File.Copy(replacementPath, DbPath, overwrite: true);
        File.SetLastWriteTimeUtc(DbPath, DateTime.UtcNow.AddMinutes(5));

        using var refreshDoc = JsonDocument.Parse(McpToolText.Of(new RefreshTool(session).LurpRefresh()));
        Assert.Equal(replacementSnapshotId, refreshDoc.RootElement.GetProperty("new_snapshot_id").GetString());
        Assert.NotSame(before, CaptureSync(session));
    }

    [SkippableFact]
    public async Task DatabaseDeletion_FailsNextRead_AndRecoveryUsesAFreshStore()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows refuses to delete a database file an open session holds.");

        await IndexAsync();
        await using var session = CreateSession();
        var search = new SearchTool(session);
        var before = CaptureSync(session);

        var backupPath = DbPath + ".bak";
        File.Copy(DbPath, backupPath);
        TestFiles.DeleteWhileOpen(DbPath);
        TestFiles.DeleteWhileOpen(DbPath + "-wal");
        TestFiles.DeleteWhileOpen(DbPath + "-shm");

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(search.LurpSearch(query: "Foo", type: "symbol")));
        Assert.Equal(McpErrorCode.InternalError, ex.ErrorCode);
        Assert.Contains("unable to open", ex.Message, StringComparison.OrdinalIgnoreCase);

        TestFiles.DeleteWhileOpen(DbPath + "-wal");
        TestFiles.DeleteWhileOpen(DbPath + "-shm");
        File.Copy(backupPath, DbPath, overwrite: true);
        _ = search.LurpSearch(query: "Foo", type: "symbol");
        Assert.NotSame(before, CaptureSync(session));
    }
}
