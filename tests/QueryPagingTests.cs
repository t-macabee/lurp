using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Shared;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class QueryPagingTests : QueryFixture
{
    private const string FingerprintMismatch =
        "ERROR: Cursor does not match the current query filters or order; request a fresh page instead of resuming with a different query.";

    private static List<JsonElement> RowsOf(JsonElement root) =>
        root.GetProperty("rows").EnumerateArray().Select(static row => row.Clone()).ToList();

    private static string RowKey(JsonElement row) => string.Join('\u001f',
        row.GetProperty("direction").GetString()!,
        row.GetProperty("dispatch_route").GetString()!,
        row.GetProperty("relation").GetString()!,
        row.GetProperty("symbol").GetProperty("symbol_id").GetString()!,
        row.GetProperty("relationship_source_id").GetString()!,
        row.GetProperty("relationship_target_id").GetString()!);

    private static string[] RowKeyParts(JsonElement row) =>
    [
        row.GetProperty("direction").GetString()!,
        row.GetProperty("dispatch_route").GetString()!,
        row.GetProperty("relation").GetString()!,
        row.GetProperty("symbol").GetProperty("symbol_id").GetString()!,
        row.GetProperty("relationship_source_id").GetString()!,
        row.GetProperty("relationship_target_id").GetString()!
    ];

    private async Task<(JsonElement Root, string Stdout)> FetchAsync(params string[] extra)
    {
        var raw = await QueryRawAsync(extra);
        Assert.Null(raw.Failure);
        using var document = JsonDocument.Parse(raw.Stdout);
        return (document.RootElement.Clone(), raw.Stdout);
    }

    private async Task<(JsonElement Meta, List<JsonElement> Rows, string Stdout)> FetchJsonlAsync(params string[] extra)
    {
        var entry = Program.FindMode("query")!;
        var args = new List<string> { $"--output-dir={TestDir}", "--output=jsonl" };
        args.AddRange(extra);
        var argArray = args.ToArray();
        var raw = await CapturingOutputSink.CaptureAsync(async sink =>
        {
            CliFlagValidation.Validate(entry, argArray);
            await entry.Handler(argArray, sink);
        });
        Assert.Null(raw.Failure);
        var lines = raw.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        using var metaDocument = JsonDocument.Parse(lines[0]);
        var meta = metaDocument.RootElement.GetProperty("meta").Clone();
        var rows = new List<JsonElement>();
        foreach (var line in lines.Skip(1))
        {
            using var record = JsonDocument.Parse(line);
            rows.Add(record.RootElement.GetProperty("item").Clone());
        }
        return (meta, rows, raw.Stdout);
    }

    private static string CursorOf(JsonElement root)
    {
        var cursor = root.GetProperty("page").GetProperty("next_cursor");
        Assert.Equal(JsonValueKind.String, cursor.ValueKind);
        return cursor.GetString()!;
    }

    private async Task<List<(JsonElement Root, string Stdout)>> WalkAsync(string[] extra, int maxPages = 500)
    {
        var pages = new List<(JsonElement Root, string Stdout)>();
        string? cursor = null;
        do
        {
            var args = new List<string>(extra);
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var page = await FetchAsync([.. args]);
            pages.Add(page);
            cursor = page.Root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : page.Root.GetProperty("page").GetProperty("next_cursor").GetString();
            Assert.True(pages.Count <= maxPages, "cursor does not advance");
        } while (cursor != null);

        return pages;
    }

    private static string ManualCursor(string snapshotId, string fingerprint, string[] lastKey)
    {
        var json = JsonSerializer.Serialize(new
        {
            SnapshotId = snapshotId,
            Fingerprint = fingerprint,
            LastKey = lastKey,
            ResumePartIndex = (int?)null,
            ResumeLine = (int?)null
        });
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static (string SnapshotId, string Fingerprint) CursorBinding(string encoded)
    {
        using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
        return (document.RootElement.GetProperty("SnapshotId").GetString()!,
            document.RootElement.GetProperty("Fingerprint").GetString()!);
    }

    private async Task AssertFailureAsync(string[] args, string message)
    {
        var result = await QueryRawAsync(args);
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal(message, result.Failure.Message);
    }

    [Fact]
    public async Task FullWalk()
    {
        var callers = string.Join('\n', Enumerable.Range(0, 51).Select(index =>
            $"    public static void I{index:D3}(IGo g) => g.Go();"));
        var source = string.Join('\n',
            "namespace Q;",
            "public interface IGo { void Go(); }",
            "public class Anchor : IGo { public void Go() { } }",
            "public static class Callers",
            "{",
            callers,
            "}",
            "");
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string> { ["Hub.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var assembly = AssemblyOf(anchor);

        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", anchor)));
        Assert.Equal(51L, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @src AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", igoGo)));

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Direct", index, assembly), anchor)).ToList(),
            assembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @dst AND kind = 'Calls' AND source_symbol_id LIKE '%Direct.S%';",
            ("@s", snapshotId), ("@dst", anchor)));

        var expected = new Dictionary<string, (string Source, string Target, string Route)>(StringComparer.Ordinal);
        using (var connection = OpenDbConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT source_symbol_id, target_symbol_id FROM edges
                WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id IN (@a, @i)
                  AND source_symbol_id NOT IN (@a, @i);
                """;
            command.Parameters.AddWithValue("@s", snapshotId);
            command.Parameters.AddWithValue("@a", anchor);
            command.Parameters.AddWithValue("@i", igoGo);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var sourceId = reader.GetString(0);
                var targetId = reader.GetString(1);
                var route = targetId == anchor ? "direct" : "via_contract";
                var key = string.Join('\u001f', "incoming", route, "Calls", sourceId, sourceId, targetId);
                expected[key] = (sourceId, targetId, route);
            }
        }

        Assert.Equal(4052, expected.Count);
        Assert.Equal(4001 + 51, expected.Count);

        var pages = new List<(JsonElement Meta, List<JsonElement> Rows, string Stdout)>();
        string? cursor = null;
        do
        {
            var args = new List<string> { $"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--limit=50" };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var page = await FetchJsonlAsync([.. args]);
            pages.Add(page);
            cursor = page.Meta.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : page.Meta.GetProperty("page").GetProperty("next_cursor").GetString();
            Assert.True(pages.Count <= 500, "cursor does not advance");
        } while (cursor != null);
        Assert.Equal(82, pages.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var allRows = new List<JsonElement>();
        var consumed = 0;
        for (var index = 0; index < pages.Count; index++)
        {
            var meta = pages[index].Meta;
            var rows = pages[index].Rows;
            Assert.Equal(index == pages.Count - 1 ? 2 : 50, rows.Count);
            foreach (var row in rows)
            {
                var key = RowKey(row);
                Assert.True(seen.Add(key), $"duplicate row key {key}");
                var fields = RowKeyParts(row);
                Assert.Equal(expected[key], (fields[3], fields[5], fields[1]));
            }
            allRows.AddRange(rows);
            consumed += rows.Count;

            var counts = meta.GetProperty("counts");
            Assert.Equal(4052, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(rows.Count, counts.GetProperty("relationships").GetProperty("shown").GetInt32());
            Assert.Equal(4052 - consumed, counts.GetProperty("relationships").GetProperty("remaining").GetInt32());
            Assert.Equal(4052 - consumed, counts.GetProperty("symbols").GetProperty("remaining").GetInt32());
            Assert.Equal(4052 - consumed, counts.GetProperty("sites").GetProperty("remaining").GetInt32());
            if (index < pages.Count - 1)
            {
                Assert.Equal(JsonValueKind.String, meta.GetProperty("page").GetProperty("next_cursor").ValueKind);
                Assert.Equal("limit", meta.GetProperty("page").GetProperty("page_end").GetString());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, meta.GetProperty("page").GetProperty("next_cursor").ValueKind);
                Assert.Equal(JsonValueKind.Null, meta.GetProperty("page").GetProperty("page_end").ValueKind);
            }
        }

        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(4052, allRows.Count);
        Assert.Equal(4052, allRows.Select(RowKey).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task UniqueKeyset()
    {
        var diamondSnapshot = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Diamond.cs"] = string.Join('\n',
                "namespace Q;",
                "public interface I1 { void M(); }",
                "public interface I2 { void M(); }",
                "public class Impl : I1, I2 { public void M() { } }",
                "public class A { public void Run(I1 a, I2 b) { a.M(); b.M(); } }",
                "")
        });
        var run = ResolveSymbolId(diamondSnapshot, "global::Q.A.Run");
        var i1m = ResolveSymbolId(diamondSnapshot, "global::Q.I1.M");
        var i2m = ResolveSymbolId(diamondSnapshot, "global::Q.I2.M");
        var impl = ResolveSymbolId(diamondSnapshot, "global::Q.Impl.M");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", diamondSnapshot), ("@src", run), ("@dst", i1m)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", diamondSnapshot), ("@src", run), ("@dst", i2m)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", diamondSnapshot), ("@src", i1m), ("@dst", impl)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", diamondSnapshot), ("@src", i2m), ("@dst", impl)));

        var diamondExpected = new HashSet<string>(StringComparer.Ordinal)
        {
            string.Join('\u001f', "outgoing", "via_contract", "Calls", impl, run, i1m),
            string.Join('\u001f', "outgoing", "via_contract", "Calls", impl, run, i2m)
        };
        var diamondPages = await WalkAsync([$"--symbol={run}", "--direction=outgoing", "--relations=Calls", "--dispatch=polymorphic", "--limit=1"]);
        Assert.Equal(2, diamondPages.Count);
        var diamondRows = diamondPages.SelectMany(page => RowsOf(page.Root)).ToList();
        Assert.Equal(2, diamondRows.Count);
        Assert.Equal(diamondExpected.Order(StringComparer.Ordinal),
            diamondRows.Select(RowKey).Order(StringComparer.Ordinal));
        Assert.Equal(JsonValueKind.String, diamondPages[0].Root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, diamondPages[1].Root.GetProperty("page").GetProperty("next_cursor").ValueKind);

        var (bindingSnapshot, bindingFingerprint) = CursorBinding(CursorOf(diamondPages[0].Root));
        var lastKey = RowKeyParts(diamondPages[1].Root.GetProperty("rows")[0]);
        var atLast = await FetchAsync($"--symbol={run}", "--direction=outgoing", "--relations=Calls", "--dispatch=polymorphic", "--limit=1",
            $"--cursor={ManualCursor(bindingSnapshot, bindingFingerprint, lastKey)}");
        Assert.Empty(RowsOf(atLast.Root));
        Assert.Equal(JsonValueKind.Null, atLast.Root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, atLast.Root.GetProperty("page").GetProperty("page_end").ValueKind);
        Assert.Equal(0, atLast.Root.GetProperty("counts").GetProperty("relationships").GetProperty("shown").GetInt32());
        Assert.Equal(0, atLast.Root.GetProperty("counts").GetProperty("relationships").GetProperty("remaining").GetInt32());

        using var otherFixture = new PropertyPagingFixture();
        var propertySnapshot = await otherFixture.IndexAsync();
        var propertyAnchor = otherFixture.ResolveSymbolId(propertySnapshot, "global::Q.Derived.P");
        var baseProperty = otherFixture.ResolveSymbolId(propertySnapshot, "global::Q.Base.P");
        var baseGet = otherFixture.ResolveSymbolId(propertySnapshot, "global::Q.Base.P.get");
        var derivedGet = otherFixture.ResolveSymbolId(propertySnapshot, "global::Q.Derived.P.get");
        var derivedSet = otherFixture.ResolveSymbolId(propertySnapshot, "global::Q.Derived.P.set");
        Assert.Equal(1L, otherFixture.Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", propertySnapshot), ("@src", baseProperty), ("@dst", propertyAnchor)));
        Assert.Equal(1L, otherFixture.Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", propertySnapshot), ("@src", baseGet), ("@dst", derivedGet)));

        var propertyExpected = new HashSet<string>(StringComparer.Ordinal);
        using (var connection = otherFixture.OpenDbConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT DISTINCT e.source_symbol_id, e.target_symbol_id, e.kind
                FROM edges e
                WHERE e.snapshot_id = @s AND e.target_symbol_id IN (@p, @g, @st)
                  AND e.kind NOT IN ('Declares', 'Contains', 'TestedBy', 'StaticallyCalls')
                  AND e.source_symbol_id NOT IN (@p, @g, @st)
                  AND e.source_symbol_id <> @p;
                """;
            command.Parameters.AddWithValue("@s", propertySnapshot);
            command.Parameters.AddWithValue("@p", propertyAnchor);
            command.Parameters.AddWithValue("@g", derivedGet);
            command.Parameters.AddWithValue("@st", derivedSet);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var sourceId = reader.GetString(0);
                var targetId = reader.GetString(1);
                var kind = reader.GetString(2);
                var route = kind == "MayDispatchTo" ? "via_override" : "direct";
                propertyExpected.Add(string.Join('\u001f', "incoming", route, kind, sourceId, sourceId, targetId));
            }
        }

        Assert.Contains(propertyExpected, key => key.Contains(baseProperty, StringComparison.Ordinal));
        Assert.Contains(propertyExpected, key => key.Contains(baseGet, StringComparison.Ordinal));
        var propertyPages = await otherFixture.WalkIncomingAsync(propertyAnchor, "--limit=1");
        var propertyRows = propertyPages.SelectMany(page => RowsOf(page.Root)).ToList();
        Assert.Equal(propertyExpected.Order(StringComparer.Ordinal),
            propertyRows.Select(RowKey).Order(StringComparer.Ordinal));
        Assert.Equal(propertyRows.Count, propertyRows.Select(RowKey).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task StaleCursor()
    {
        var snapshot1 = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Cursors.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Anchor { public void Go() { } }",
                "public class Other { public void Go() { } }",
                "public class Callers",
                "{",
                "    public void Alpha1(Anchor a) => a.Go();",
                "    public void Alpha2(Anchor a) => a.Go();",
                "    public void Beta1(Anchor a) => a.Go();",
                "    public void Gamma1(Other o) => o.Go();",
                "    public void Gamma2(Other o) => o.Go();",
                "}",
                "")
        });
        var anchor = SymbolIdOf(snapshot1, "M:Q.Anchor.Go");
        var other = SymbolIdOf(snapshot1, "M:Q.Other.Go");
        var anchorArgs = new[] { $"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--limit=2" };
        var first = await FetchAsync(anchorArgs);
        var anchorCursor = CursorOf(first.Root);

        var resumed = await FetchAsync([.. anchorArgs, $"--cursor={anchorCursor}"]);
        Assert.Single(RowsOf(resumed.Root));
        Assert.Equal(JsonValueKind.Null, resumed.Root.GetProperty("page").GetProperty("next_cursor").ValueKind);

        var alphaArgs = new[] { $"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--name-contains=Alpha", "--limit=1" };
        var alphaFirst = await FetchAsync(alphaArgs);
        var alphaCursor = CursorOf(alphaFirst.Root);
        var alphaResumed = await FetchAsync([.. alphaArgs, $"--cursor={alphaCursor}"]);
        var alphaRow = Assert.Single(RowsOf(alphaResumed.Root));
        Assert.Contains("Alpha2", alphaRow.GetProperty("symbol").GetProperty("fqn").GetString());
        await AssertFailureAsync(
            [$"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--name-contains=Beta", "--limit=1", $"--cursor={alphaCursor}"],
            FingerprintMismatch);
        var betaFresh = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--name-contains=Beta", "--limit=1");
        Assert.Single(RowsOf(betaFresh.Root));

        await AssertFailureAsync([$"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--name-contains=Alpha", "--limit=1", $"--cursor={alphaCursor}", "--projects=Q"], FingerprintMismatch);

        var otherArgs = new[] { $"--symbol={other}", "--direction=incoming", "--relations=Calls", "--limit=1" };
        await AssertFailureAsync([.. otherArgs, $"--cursor={anchorCursor}"], FingerprintMismatch);
        var otherFirst = await FetchAsync(otherArgs);
        var otherCursor = CursorOf(otherFirst.Root);
        var otherResumed = await FetchAsync([.. otherArgs, $"--cursor={otherCursor}"]);
        var otherRow = Assert.Single(RowsOf(otherResumed.Root));
        Assert.Contains("Gamma2", otherRow.GetProperty("symbol").GetProperty("fqn").GetString());

        await AssertFailureAsync([.. anchorArgs, "--cursor=!!!not-base64!!!"],
            "ERROR: --cursor is not a valid continuation token.");

        WriteFile(ProjectName, "Cursors.cs", string.Join('\n',
            "namespace Q;",
            "public class Anchor { public void Go() { } }",
            "public class Other { public void Go() { } }",
            "public class Callers",
            "{",
            "    public void Alpha1(Anchor a) => a.Go();",
            "    public void Alpha2(Anchor a) => a.Go();",
            "    public void Beta1(Anchor a) => a.Go();",
            "    public void Gamma1(Other o) => o.Go();",
            "    public void Gamma2(Other o) => o.Go();",
            "}",
            "// snapshot two",
            ""));
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);
        Assert.Equal(2L, Sql<long>("SELECT COUNT(*) FROM snapshots WHERE status = 'complete';"));
        await AssertFailureAsync([.. anchorArgs, $"--snapshot={snapshot2}", $"--cursor={anchorCursor}"],
            $"ERROR: Cursor was issued for snapshot '{snapshot1}', not '{snapshot2}'. Omit cursor to start again on this snapshot.");
        var oldResumed = await FetchAsync([.. anchorArgs, $"--snapshot={snapshot1}", $"--cursor={anchorCursor}"]);
        Assert.Single(RowsOf(oldResumed.Root));
        var snapshot2First = await FetchAsync([.. anchorArgs, $"--snapshot={snapshot2}"]);
        var snapshot2Cursor = CursorOf(snapshot2First.Root);
        var snapshot2Resumed = await FetchAsync([.. anchorArgs, $"--snapshot={snapshot2}", $"--cursor={snapshot2Cursor}"]);
        Assert.Single(RowsOf(snapshot2Resumed.Root));
    }

    [Fact]
    public async Task SizeEnd()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Q; public class Anchor { public void Go() { } }"
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var assembly = AssemblyOf(anchor);
        var prefix = new string('X', 6200);
        SeedCalls(snapshotId,
            Enumerable.Range(0, 5).Select(index => (SyntheticId(prefix, index, assembly), anchor)).ToList(),
            assembly);
        Assert.Equal(5L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));

        var pages = await WalkAsync([$"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--dispatch=direct", "--limit=500"]);
        Assert.Equal(5, pages.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < pages.Count; index++)
        {
            var (root, stdout) = pages[index];
            Assert.True(PageByteCap.Utf8Bytes(stdout) <= 40_000, $"page {index + 1} is {PageByteCap.Utf8Bytes(stdout)} bytes");
            var rows = RowsOf(root);
            var row = Assert.Single(rows);
            Assert.True(seen.Add(RowKey(row)));
            var counts = root.GetProperty("counts");
            Assert.Equal(5, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(1, counts.GetProperty("relationships").GetProperty("shown").GetInt32());
            Assert.Equal(5 - (index + 1), counts.GetProperty("relationships").GetProperty("remaining").GetInt32());
            if (index < pages.Count - 1)
            {
                Assert.Equal("size", root.GetProperty("page").GetProperty("page_end").GetString());
                Assert.Equal(JsonValueKind.String, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            }
        }

        Assert.Equal(5, seen.Count);
    }

    [Fact]
    public async Task ManySitesFinalPage()
    {
        var calls = string.Join('\n', Enumerable.Repeat("        a.Go();", 25));
        var source = string.Join('\n',
            "namespace Q;",
            "public class Anchor { public void Go() { } }",
            "public class Caller",
            "{",
            "    public void Run(Anchor a)",
            "    {",
            calls,
            "    }",
            "}",
            "");
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string> { ["Many.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var caller = SymbolIdOf(snapshotId, "M:Q.Caller.Run(Q.Anchor)");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", caller), ("@dst", anchor)));
        var siteCount = Sql<long>("""
            SELECT COUNT(*) FROM (
                SELECT DISTINCT es.document_path, es.start_line, es.start_column, es.end_line, es.end_column
                FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
                WHERE e.snapshot_id = @s AND e.source_symbol_id = @src AND e.target_symbol_id = @dst
                  AND e.kind = 'Calls' AND es.provenance = e.provenance AND es.is_cross_generated = 0);
            """, ("@s", snapshotId), ("@src", caller), ("@dst", anchor));
        Assert.Equal(25L, siteCount);

        var ungrouped = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--dispatch=direct", "--limit=50");
        var row = Assert.Single(RowsOf(ungrouped.Root));
        Assert.Equal(25, row.GetProperty("site_count").GetInt32());
        Assert.Equal(20, row.GetProperty("sites").GetArrayLength());
        var ungroupedSites = ungrouped.Root.GetProperty("counts").GetProperty("sites");
        Assert.Equal(25, ungroupedSites.GetProperty("matched").GetInt32());
        Assert.Equal(25, ungroupedSites.GetProperty("shown").GetInt32());
        Assert.Equal(0, ungroupedSites.GetProperty("remaining").GetInt32());
        Assert.Equal(JsonValueKind.Null, ungrouped.Root.GetProperty("page").GetProperty("next_cursor").ValueKind);

        var grouped = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--dispatch=direct", "--group-by=project", "--limit=50");
        var group = Assert.Single(grouped.Root.GetProperty("groups").EnumerateArray());
        Assert.Equal(25, group.GetProperty("sites").GetInt32());
        var groupedSites = grouped.Root.GetProperty("counts").GetProperty("sites");
        Assert.Equal(25, groupedSites.GetProperty("matched").GetInt32());
        Assert.Equal(25, groupedSites.GetProperty("shown").GetInt32());
        Assert.Equal(0, groupedSites.GetProperty("remaining").GetInt32());
        Assert.Equal(JsonValueKind.Null, grouped.Root.GetProperty("page").GetProperty("next_cursor").ValueKind);
    }

    [Fact]
    public async Task EvidenceNameFilterKeepsCounts()
    {
        var source = string.Join('\n',
            "namespace Q;",
            "public class Anchor { public void Go() { } }",
            "public class Alpha { public void AlphaGo(Anchor a) => a.Go(); }",
            "public class Beta { public void BetaGo(Anchor a) => a.Go(); }",
            "public class Gamma { public void GammaGo(Anchor a) => a.Go(); }",
            "");
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string> { ["Callers.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        Assert.Equal(3L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@dst", anchor)));

        var basePage = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--dispatch=direct", "--evidence=signature", "--limit=50");
        var filtered = await FetchAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--dispatch=direct", "--evidence=signature", "--evidence-name-contains=BetaGo", "--limit=50");
        var rows = RowsOf(filtered.Root);
        var row = Assert.Single(rows);
        Assert.Contains("BetaGo", row.GetProperty("symbol").GetProperty("fqn").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, filtered.Root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, filtered.Root.GetProperty("page").GetProperty("page_end").ValueKind);
        var baseCounts = basePage.Root.GetProperty("counts");
        var filteredCounts = filtered.Root.GetProperty("counts");
        foreach (var unit in new[] { "symbols", "relationships", "sites" })
        {
            Assert.Equal(3, filteredCounts.GetProperty(unit).GetProperty("matched").GetInt32());
            Assert.Equal(0, filteredCounts.GetProperty(unit).GetProperty("excluded").GetInt32());
            Assert.Equal(3, filteredCounts.GetProperty(unit).GetProperty("shown").GetInt32());
            Assert.Equal(0, filteredCounts.GetProperty(unit).GetProperty("remaining").GetInt32());
            Assert.Equal(baseCounts.GetProperty(unit).GetProperty("shown").GetInt32(),
                filteredCounts.GetProperty(unit).GetProperty("shown").GetInt32());
            Assert.Equal(baseCounts.GetProperty(unit).GetProperty("remaining").GetInt32(),
                filteredCounts.GetProperty(unit).GetProperty("remaining").GetInt32());
        }

        var cursor = (string?)null;
        var pages = 0;
        var listedBeta = 0;
        do
        {
            var args = new List<string>
            {
                $"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
                "--dispatch=direct", "--evidence=signature", "--evidence-name-contains=BetaGo", "--limit=1"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var page = await FetchAsync([.. args]);
            var pageRows = RowsOf(page.Root);
            listedBeta += pageRows.Count;
            Assert.All(pageRows, candidate =>
                Assert.Contains("BetaGo", candidate.GetProperty("symbol").GetProperty("fqn").GetString(), StringComparison.Ordinal));
            var pageCounts = page.Root.GetProperty("counts").GetProperty("relationships");
            Assert.Equal(3, pageCounts.GetProperty("matched").GetInt32());
            Assert.Equal(1, pageCounts.GetProperty("shown").GetInt32());
            Assert.Equal(2 - pages, pageCounts.GetProperty("remaining").GetInt32());
            cursor = page.Root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : page.Root.GetProperty("page").GetProperty("next_cursor").GetString();
            pages++;
            Assert.True(pages <= 5, "cursor does not advance");
        } while (cursor != null);
        Assert.Equal(3, pages);
        Assert.Equal(1, listedBeta);
    }

    private sealed class PropertyPagingFixture : QueryFixture
    {
        internal async Task<string> IndexAsync()
        {
            var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
            {
                ["Property.cs"] = string.Join('\n',
                    "namespace Q;",
                    "public class Base { public virtual int P { get; set; } }",
                    "public class Derived : Base { public override int P { get; set; } }",
                    "public class Caller",
                    "{",
                    "    public int Read(Derived d) => d.P;",
                    "    public void Write(Derived d) => d.P = 1;",
                    "}",
                    "")
            });
            return snapshotId;
        }

        internal async Task<List<(JsonElement Root, string Stdout)>> WalkIncomingAsync(string anchor, string limitArg)
        {
            var pages = new List<(JsonElement Root, string Stdout)>();
            string? cursor = null;
            do
            {
                var args = new List<string> { $"--symbol={anchor}", "--direction=incoming", limitArg };
                if (cursor != null)
                    args.Add($"--cursor={cursor}");
                var raw = await QueryRawAsync([.. args]);
                Assert.Null(raw.Failure);
                using var document = JsonDocument.Parse(raw.Stdout);
                var root = document.RootElement.Clone();
                pages.Add((root, raw.Stdout));
                cursor = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                    ? null
                    : root.GetProperty("page").GetProperty("next_cursor").GetString();
                Assert.True(pages.Count <= 100, "cursor does not advance");
            } while (cursor != null);

            return pages;
        }
    }
}
