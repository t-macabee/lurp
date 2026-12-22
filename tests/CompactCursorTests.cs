using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Tests.Mcp;
using Lurp.Workspace;
using ModelContextProtocol;

namespace Lurp.Tests;

public sealed class CompactCursorTests : QueryFixture
{
    private const string Mismatch =
        "Cursor does not match the current query filters or order; request a fresh page instead of resuming with a different query.";

    private static string? NextCursor(JsonElement root) =>
        root.GetProperty("page").GetProperty("next_cursor").GetString();

    private static string SymbolOf(JsonElement row) =>
        row.GetProperty("symbol").GetProperty("symbol_id").GetString()!;

    private static string[] CallsArgs(string anchor, params string[] extra) =>
        [$"--symbol={anchor}", "--direction=incoming", "--relations=Calls", .. extra];

    private async Task<JsonElement> PageAsync(string[] args, string? cursor = null)
    {
        using var document = await QueryJsonAsync(cursor == null ? args : [.. args, $"--cursor={cursor}"]);
        return document.RootElement.Clone();
    }

    private async Task AssertCliRejectsAsync(string[] args, string cursor)
    {
        var result = await QueryRawAsync([.. args, $"--cursor={cursor}"]);
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal("ERROR: " + Mismatch, result.Failure.Message);
    }

    private static string Edit(string cursor, Action<JsonObject> change)
    {
        var node = CursorText.Decode(cursor);
        change(node);
        return CursorText.Encode(node);
    }

    private static string ExpectedHash(string fingerprint) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)).AsSpan(0, 16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public async Task QueryCursorIsShort()
    {
        var longName = "Hub" + new string('H', 150);
        var body = string.Join('\n', Enumerable.Range(0, 4200).Select(static index => $"        v += {index};"));
        var source = $$"""
            namespace Compact;
            public static class {{longName}} { public static void Go() { } }
            public class Callers
            {
                public void BigCaller()
                {
                    var v = 0;
            {{body}}
                    {{longName}}.Go();
                }
                public void Small() => {{longName}}.Go();
            }
            """;
        var snapshotId = await IndexFullAsync("Compact", new Dictionary<string, string> { ["Compact.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, $"M:Compact.{longName}.Go");
        Assert.True(anchor.Length >= 150);
        var bound = (int)Math.Ceiling(4.0 / 3.0 * (snapshotId.Length + 96));

        var plain = NextCursor(await PageAsync(CallsArgs(anchor, "--limit=1")));
        Assert.NotNull(plain);
        Assert.True(plain!.Length <= bound, $"{plain.Length} > {bound}");

        var split = NextCursor(await PageAsync(CallsArgs(anchor, "--group-by=project", "--evidence=member_body",
            "--evidence-name-contains=Big", "--limit=1")));
        Assert.NotNull(split);
        Assert.True(split!.Length <= bound, $"{split.Length} > {bound}");
        var decoded = CursorText.Decode(split);
        Assert.Equal(["s", "f", "p", "r", "k", "a", "b"], decoded.Select(static property => property.Key));
        Assert.Equal(snapshotId, decoded["s"]!.GetValue<string>());
        Assert.Equal(22, decoded["f"]!.GetValue<string>().Length);
        Assert.Equal(11, decoded["k"]!.GetValue<string>().Length);
    }

    [Fact]
    public async Task WalkReturnsEveryRowOnce()
    {
        var contractCallers = string.Join('\n', Enumerable.Range(0, 52).Select(static index =>
            $"    public static void I{index:D3}(IGo go) => go.Go();"));
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Hub.cs"] = $$"""
                namespace Q;
                public interface IGo { void Go(); }
                public class Anchor : IGo { public void Go() { } }
                public static class Callers
                {
                {{contractCallers}}
                }
                """
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var contract = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var assembly = AssemblyOf(anchor);
        SeedCalls(snapshotId,
            Enumerable.Range(0, 703).Select(index => (SyntheticId("Direct", index, assembly), anchor)).ToList(),
            assembly);
        Assert.Equal(755L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id IN (@a, @c);",
            ("@s", snapshotId), ("@a", anchor), ("@c", contract)));

        var seen = new List<string>();
        var pages = 0;
        string? cursor = null;
        do
        {
            var root = await PageAsync(CallsArgs(anchor, "--limit=30"), cursor);
            pages++;
            seen.AddRange(root.GetProperty("rows").EnumerateArray().Select(SymbolOf));
            Assert.Equal(755, root.GetProperty("page").GetProperty("total").GetInt32());
            Assert.Equal(755 - seen.Count, root.GetProperty("page").GetProperty("remaining").GetInt32());
            Assert.Equal(755 - seen.Count,
                root.GetProperty("counts").GetProperty("relationships").GetProperty("remaining").GetInt32());
            cursor = NextCursor(root);
            if (cursor != null)
                Assert.Equal(seen.Count - 1, CursorText.Decode(cursor)["p"]?.GetValue<int>());
            Assert.True(pages <= 26, "cursor does not advance");
        } while (cursor != null);

        Assert.Equal(26, pages);
        Assert.Equal(755, seen.Count);
        Assert.Equal(755, seen.Distinct(StringComparer.Ordinal).Count());
    }

    private async Task<string> IndexSplitGroupAsync()
    {
        CreateProject("Hub", new Dictionary<string, string>
        {
            ["Hub.cs"] = "namespace Hub;\npublic static class Anchor { public static void Go() { } }\n"
        });
        var padding = new string('x', 7_000);
        var methods = string.Join('\n', Enumerable.Range(0, 9).Select(index =>
            $"    public void Run{index}() {{ var text = \"{padding}\"; Hub.Anchor.Go(); }}\n" +
            $"    public void Other{index}() {{ Hub.Anchor.Go(); }}"));
        CreateProject("Alpha", new Dictionary<string, string>
        {
            ["Alpha.cs"] = $"namespace Alpha;\npublic class Callers\n{{\n{methods}\n}}\n"
        }, projectReferences: ["Hub"]);
        CreateProject("Beta", new Dictionary<string, string>
        {
            ["Beta.cs"] = "namespace Beta;\npublic class Callers { public void RunLast() { Hub.Anchor.Go(); } }\n"
        }, projectReferences: ["Hub"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        return SymbolIdOf(snapshotId, "M:Hub.Anchor.Go");
    }

    private static string[] SplitGroupArgs(string anchor) => CallsArgs(anchor,
        "--group-by=project", "--evidence=member_body", "--evidence-name-contains=Run", "--limit=50");

    [Fact]
    public async Task SplitGroupWalkReturnsEveryRowOnce()
    {
        var anchor = await IndexSplitGroupAsync();
        var rows = new List<string>();
        var rowsPerPage = new List<int>();
        string? cursor = null;
        do
        {
            var root = await PageAsync(SplitGroupArgs(anchor), cursor);
            var pageRows = root.GetProperty("groups").EnumerateArray()
                .SelectMany(static group => group.GetProperty("rows").EnumerateArray().Select(row =>
                    group.GetProperty("project").GetString() + ":" +
                    SymbolOf(row).Split('|')[0].Split('.')[^1]))
                .ToList();
            rows.AddRange(pageRows);
            rowsPerPage.Add(pageRows.Count);
            cursor = NextCursor(root);
            if (cursor != null)
            {
                var decoded = CursorText.Decode(cursor);
                Assert.Equal(0, decoded["p"]?.GetValue<int>());
                Assert.Equal(rows.Count - 1, decoded["r"]?.GetValue<int>());
            }
            Assert.True(rowsPerPage.Count <= 10, "cursor does not advance");
        } while (cursor != null);

        Assert.Equal([4, 4, 2], rowsPerPage);
        Assert.Equal(
            [.. Enumerable.Range(0, 9).Select(static index => $"Alpha:Run{index}"), "Beta:RunLast"],
            rows);
    }

    [Fact]
    public async Task ChangedFilterIsRejected()
    {
        var snapshotId = await IndexFullAsync(ProjectName, FacetSources());
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var cursor = NextCursor(await PageAsync(CallsArgs(anchor, "--limit=1")));
        Assert.NotNull(cursor);
        await AssertCliRejectsAsync(
            [$"--symbol={anchor}", "--direction=incoming", "--relations=Reads", "--limit=1"], cursor!);
    }

    [Fact]
    public async Task ChangedRowAtPositionIsRejected()
    {
        var snapshotId = await IndexFullAsync(ProjectName, FacetSources());
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var args = CallsArgs(anchor, "--limit=1");
        var cursor = NextCursor(await PageAsync(args))!;
        Assert.Contains("k", CursorText.Decode(cursor).Select(static property => property.Key));

        string[] changed =
        [
            Edit(cursor, static node => node["k"] = "AAAAAAAAAAA"),
            Edit(cursor, static node => node["p"] = 1),
            Edit(cursor, static node => node["p"] = 999_999),
            Edit(cursor, static node => node["r"] = 0)
        ];
        await using var session = McpSessionContext.Create(
            [$"--solution={SolutionPath}", $"--output-dir={TestDir}"], timeProvider: new FrozenTimeProvider());
        foreach (var altered in changed)
        {
            await AssertCliRejectsAsync(args, altered);
            var error = Assert.Throws<McpProtocolException>(() => new QueryTool(session).LurpQuery(
                symbol: anchor, direction: "incoming", relations: ["Calls"], limit: 1, cursor: altered));
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Equal(Mismatch, error.Message);
        }

        var groupArgs = CallsArgs(anchor, "--group-by=relation,dispatch_route", "--limit=1");
        var groupCursor = NextCursor(await PageAsync(groupArgs))!;
        await AssertCliRejectsAsync(groupArgs, Edit(groupCursor, static node => node["k"] = "AAAAAAAAAAA"));
        await AssertCliRejectsAsync(groupArgs, Edit(groupCursor, static node => node["p"] = 999_999));
    }

    [Fact]
    public async Task ChangedRowInsideSplitGroupIsRejected()
    {
        var anchor = await IndexSplitGroupAsync();
        var cursor = NextCursor(await PageAsync(SplitGroupArgs(anchor)))!;
        await AssertCliRejectsAsync(SplitGroupArgs(anchor), Edit(cursor, static node => node["r"] = 4));
        await AssertCliRejectsAsync(SplitGroupArgs(anchor), Edit(cursor, static node => node["r"] = 9));
        await AssertCliRejectsAsync(SplitGroupArgs(anchor), Edit(cursor, static node => node.Remove("r")));
    }

    [Fact]
    public async Task CapsuleZeroRowSectionHasNoCursor()
    {
        var padding = new string('x', 30_000);
        var methods = string.Join('\n', Enumerable.Range(0, 3).Select(index =>
            $"    public void C{index}(Target t) {{ var text = \"{padding}\"; t.Hit(); }}"));
        var snapshotId = await IndexFullAsync("Zero", new Dictionary<string, string>
        {
            ["Zero.cs"] = $"namespace Zero;\npublic class Target {{ public void Hit() {{ }} }}\npublic class Callers\n{{\n{methods}\n}}\n"
        });
        var anchor = SymbolIdOf(snapshotId, "M:Zero.Target.Hit");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8_000, 1), store, store);
        Assert.Equal(3, capsule.DirectCallers.Total);
        Assert.Empty(capsule.DirectCallers.Rows);
        var arguments = Assert.Single(capsule.DirectCallers.ContinueWith).Arguments;
        Assert.False(arguments.ContainsKey("cursor"));

        var root = await PageAsync(
        [
            $"--symbol={arguments["symbol"]}",
            $"--direction={arguments["direction"]}",
            $"--relations={string.Join(',', (IEnumerable<string>)arguments["relations"]!)}",
            $"--dispatch={string.Join(',', (IEnumerable<string>)arguments["dispatch"]!)}",
            $"--evidence={arguments["evidence"]}"
        ]);
        var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
        Assert.StartsWith("M:Zero.Callers.C0(", SymbolOf(row), StringComparison.Ordinal);
        Assert.Equal(3, root.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal(2, root.GetProperty("page").GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task AllNineTypesBindFingerprintHash()
    {
        const string snapshot = "snap";
        const string fingerprint = "plain-fingerprint";
        var cases = new (string Name, string Encoded, Action<string, string> Validate)[]
        {
            ("search", new SearchCursor(snapshot, fingerprint, 1, 0, 0, 0, "fqn", "id").Encode(),
                (encoded, current) => SearchCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("text", new TextSearchCursor(snapshot, fingerprint, "a.cs", 3) { Consumed = 2 }.Encode(),
                (encoded, current) => TextSearchCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("annotation", new AnnotationCursor(snapshot, fingerprint, 4) { Consumed = 2 }.Encode(),
                (encoded, current) => AnnotationCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("diagnostics", new DiagnosticsCursor(snapshot, fingerprint, 5) { Consumed = 2 }.Encode(),
                (encoded, current) => DiagnosticsCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("outline", new OutlineCursor(snapshot, fingerprint, 6, "id", 7) { Consumed = 2 }.Encode(),
                (encoded, current) => OutlineCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("dead", new DeadCandidateCursor(snapshot, fingerprint, "id").Encode(),
                (encoded, current) => DeadCandidateCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("batch", new SymbolBatchCursor(snapshot, fingerprint, "key").Encode(),
                (encoded, current) => SymbolBatchCursor.TryDecode(encoded)!.Validate(snapshot, current)),
            ("sequence", new SequenceCursor(snapshot, fingerprint, "impact", 8).Encode(),
                (encoded, current) => SequenceCursor.TryDecode(encoded)!.Validate(snapshot, current, "impact"))
        };
        Assert.All(cases, item =>
        {
            var node = CursorText.Decode(item.Encoded);
            Assert.DoesNotContain(fingerprint, node.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(ExpectedHash(fingerprint), node["Fingerprint"]!.GetValue<string>());
            Assert.Equal(snapshot, node["SnapshotId"]!.GetValue<string>());
            item.Validate(item.Encoded, fingerprint);
            Assert.Throws<ArgumentException>(() => item.Validate(item.Encoded, "other"));
        });

        var snapshotId = await IndexFullAsync(ProjectName, FacetSources());
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var args = CallsArgs(anchor, "--limit=1");
        var queryCursor = NextCursor(await PageAsync(args))!;
        var queryFingerprint = QueryRequest.ComputeFingerprint(
            anchor, "incoming", ["Calls"], true, true, null, false, null, null, [], false);
        var queryNode = CursorText.Decode(queryCursor);
        Assert.DoesNotContain("M:Q.", queryNode.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(ExpectedHash(queryFingerprint), queryNode["f"]!.GetValue<string>());
        Assert.Single((await PageAsync(args, queryCursor)).GetProperty("rows").EnumerateArray());
    }
}
