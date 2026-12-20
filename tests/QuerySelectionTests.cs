using System.Text.Json;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class QuerySelectionTests : QueryFixture
{
    private async Task<(string SnapshotId, string AnchorId, string[] ProjectNames)> IndexNodeFilterAsync()
    {
        CreateProject("A", new Dictionary<string, string>
        {
            ["A.cs"] = string.Join('\n',
                "namespace A",
                "{",
                "    public class Anchor { public void Go() { } }",
                "    public class Local { public void Run(Anchor a) => a.Go(); }",
                "    namespace CountSpace { public class Plain { public void PlainName(global::A.Anchor a) => a.Go(); } }",
                "}",
                "")
        });
        CreateProject("B", new Dictionary<string, string>
        {
            ["B.cs"] = string.Join('\n',
                "namespace B;",
                "public class CountWriter { public void Count(A.Anchor a) => a.Go(); }",
                "public class Other { public void Run(A.Anchor a) => a.Go(); }",
                "")
        }, projectReferences: ["A"]);
        CreateProject("Tests", new Dictionary<string, string>
        {
            ["T.cs"] = string.Join('\n',
                "namespace Tests;",
                "public class TestCaller { public void Call(A.Anchor a) => a.Go(); }",
                "")
        }, projectReferences: ["A"], metadataReferences: [Path.Combine(AppContext.BaseDirectory, "xunit.core.dll")]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchor = SymbolIdOf(snapshotId, "M:A.Anchor.Go");
        return (snapshotId, anchor, ["A", "B", "Tests"]);
    }

    private static List<JsonElement> RowsOf(JsonElement root) =>
        root.GetProperty("rows").EnumerateArray().Select(static row => row.Clone()).ToList();

    private static string FarId(JsonElement row) =>
        row.GetProperty("symbol").GetProperty("symbol_id").GetString()!;

    [Fact]
    public async Task NodeFilter()
    {
        var (snapshotId, anchor, _) = await IndexNodeFilterAsync();
        Assert.Equal(5L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls' AND source_symbol_id <> @a;",
            ("@s", snapshotId), ("@a", anchor)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls' AND source_symbol_id = @a;",
            ("@s", snapshotId), ("@a", anchor)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM projects WHERE snapshot_id = @s AND name = 'Tests' AND metadata_reference_identities LIKE '%xunit.core%';",
            ("@s", snapshotId)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM projects WHERE snapshot_id = @s AND name IN ('A','B') AND metadata_reference_identities LIKE '%xunit.core%';",
            ("@s", snapshotId)));

        var failure = await QueryRawAsync($"--symbol={anchor}", "--direction=incoming", "--projects=Missing");
        Assert.NotNull(failure.Failure);
        Assert.Equal(1, failure.Failure!.ExitCode);
        Assert.Equal("ERROR: Unknown project 'Missing' in --projects. Use one of: A, B, Tests (case-insensitive).",
            failure.Failure.Message);

        using (var all = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--limit=500"))
        {
            var root = all.RootElement;
            var rows = RowsOf(root);
            Assert.Equal(5, rows.Count);
            var counts = root.GetProperty("counts");
            Assert.Equal(5, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(0, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
            Assert.Equal(5, counts.GetProperty("relationships").GetProperty("shown").GetInt32());

            foreach (var row in rows)
            {
                var id = FarId(row);
                var expectedFqn = Sql<string>(
                    "SELECT fqn FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id = @id;",
                    ("@s", snapshotId), ("@id", id));
                var expectedKind = Sql<string>(
                    "SELECT kind FROM symbols WHERE symbol_id = @id;", ("@id", id));
                var expectedSignature = Sql<string>(
                    "SELECT json_extract(metadata_json, '$.signature') FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id = @id;",
                    ("@s", snapshotId), ("@id", id));
                var symbol = row.GetProperty("symbol");
                Assert.Equal(expectedFqn, symbol.GetProperty("fqn").GetString());
                Assert.Equal(expectedKind, symbol.GetProperty("kind").GetString());
                Assert.Equal(expectedSignature, symbol.GetProperty("signature").GetString());
                Assert.Equal(MetadataReferenceIdentity.SimpleName(AssemblyOf(id)), symbol.GetProperty("project").GetString());
                Assert.Equal(1, row.GetProperty("site_count").GetInt32());
                Assert.False(row.GetProperty("unlocated").GetBoolean());
                Assert.Equal(1, row.GetProperty("sites").GetArrayLength());
                Assert.Equal(0, row.GetProperty("evidence").GetArrayLength());
            }
        }

        using (var b = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--projects=b", "--limit=500"))
        {
            var root = b.RootElement;
            var rows = RowsOf(root);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Equal("B", row.GetProperty("symbol").GetProperty("project").GetString()));
            var counts = root.GetProperty("counts");
            Assert.Equal(2, counts.GetProperty("symbols").GetProperty("matched").GetInt32());
            Assert.Equal(3, counts.GetProperty("symbols").GetProperty("excluded").GetInt32());
            Assert.Equal(2, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(3, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
            Assert.Equal(2, counts.GetProperty("sites").GetProperty("matched").GetInt32());
            Assert.Equal(3, counts.GetProperty("sites").GetProperty("excluded").GetInt32());
        }

        using (var noTests = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--exclude-tests", "--limit=500"))
        {
            var root = noTests.RootElement;
            var rows = RowsOf(root);
            Assert.Equal(4, rows.Count);
            Assert.DoesNotContain(rows, row => row.GetProperty("symbol").GetProperty("project").GetString() == "Tests");
            var counts = root.GetProperty("counts");
            Assert.Equal(4, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(1, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
        }

        using (var name = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--name-contains=count", "--limit=500"))
        {
            var root = name.RootElement;
            var rows = RowsOf(root);
            var only = Assert.Single(rows);
            Assert.Contains("CountWriter.Count", only.GetProperty("symbol").GetProperty("fqn").GetString());
            var counts = root.GetProperty("counts");
            Assert.Equal(1, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(4, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
            Assert.DoesNotContain(rows, row => row.GetProperty("symbol").GetProperty("fqn").GetString()!.Contains("PlainName"));
            Assert.Equal(1L, Sql<long>(
                "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @s AND fqn = 'global::A.CountSpace.Plain.PlainName';",
                ("@s", snapshotId)));
        }

        using (var noMatch = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
                         "--projects=Tests", "--name-contains=zzz", "--limit=500"))
        {
            var root = noMatch.RootElement;
            Assert.Empty(RowsOf(root));
            var counts = root.GetProperty("counts");
            Assert.Equal(0, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
            Assert.Equal(5, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
            Assert.Equal(0, counts.GetProperty("relationships").GetProperty("shown").GetInt32());
            Assert.Equal(0, counts.GetProperty("relationships").GetProperty("remaining").GetInt32());
            Assert.True(counts.GetProperty("relationships").GetProperty("exact").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
        }
    }

    [Fact]
    public async Task IncomingPolymorphicMatchedSymbolNotExcluded()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Incoming.cs"] = string.Join('\n',
                "namespace Q;",
                "public interface IGo { void Go(); }",
                "public class Impl : IGo { public void Go() { } }",
                "public class DualCaller { public void Both(Impl impl, IGo i) { impl.Go(); i.Go(); } }",
                "")
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Impl.Go");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var dual = SymbolIdOf(snapshotId, "M:Q.DualCaller.Both(Q.Impl,Q.IGo)");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", dual), ("@dst", anchor)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", dual), ("@dst", igoGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", anchor)));

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
            "--name-contains=Both", "--dispatch=polymorphic", "--limit=500");
        var root = document.RootElement;
        var only = Assert.Single(RowsOf(root));
        Assert.Equal(dual, FarId(only));
        var counts = root.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("symbols").GetProperty("matched").GetInt32());
        Assert.Equal(0, counts.GetProperty("symbols").GetProperty("excluded").GetInt32());
        Assert.Equal(1, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(1, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
        Assert.Equal(1, counts.GetProperty("sites").GetProperty("matched").GetInt32());
        Assert.Equal(1, counts.GetProperty("sites").GetProperty("excluded").GetInt32());
    }

    [Fact]
    public async Task SelectionValidation()
    {
        var (_, anchor, _) = await IndexNodeFilterAsync();
        async Task AssertFailure(string[] args, string message)
        {
            var result = await QueryRawAsync(args);
            Assert.NotNull(result.Failure);
            Assert.Equal(1, result.Failure!.ExitCode);
            Assert.Equal(message, result.Failure.Message);
        }

        await AssertFailure([$"--symbol={anchor}", "--relations=Calls"],
            "ERROR: --relations requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--dispatch=direct"],
            "ERROR: --dispatch requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--projects=A"],
            "ERROR: --projects requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--exclude-tests"],
            "ERROR: --exclude-tests requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--name-contains=x"],
            "ERROR: --name-contains requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--limit=5"],
            "ERROR: --limit requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--cursor="],
            "ERROR: --cursor requires --direction.");
        await AssertFailure([$"--symbol={anchor}", "--direction=upstream"],
            "ERROR: --direction must be one of: incoming, outgoing, both.");
        await AssertFailure([$"--symbol={anchor}", "--direction=incoming", "--relations=Banana"],
            "ERROR: Unknown edge kind 'Banana' in --relations. Use one of: " +
            string.Join(", ", Enum.GetNames<EdgeKind>()) + " (case-insensitive).");
        await AssertFailure([$"--symbol={anchor}", "--direction=incoming", "--relations=Calls,"],
            "ERROR: --relations contains an empty item.");
        await AssertFailure([$"--symbol={anchor}", "--direction=incoming", "--dispatch=banana"],
            "ERROR: Unknown dispatch mode 'banana' in --dispatch. Use one of: direct, polymorphic (case-insensitive).");
        await AssertFailure([$"--symbol={anchor}", "--direction=incoming", "--limit=501"],
            "ERROR: --limit must be <= 500.");
    }

    [Fact]
    public async Task EmptyScopeWithoutDirectionIsRejected()
    {
        var (_, anchor, _) = await IndexNodeFilterAsync();
        var result = await QueryRawAsync($"--symbol={anchor}", "--scope=");
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal("ERROR: --scope requires --direction.", result.Failure.Message);
    }

    [Fact]
    public async Task EmptyScopeWithDirectionIsRejected()
    {
        var (_, anchor, _) = await IndexNodeFilterAsync();
        var result = await QueryRawAsync($"--symbol={anchor}", "--direction=incoming", "--scope=");
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal("ERROR: --scope must name a document path prefix.", result.Failure.Message);
    }

    [Fact]
    public async Task RootScopeIsRejected()
    {
        var (_, anchor, _) = await IndexNodeFilterAsync();
        var result = await QueryRawAsync($"--symbol={anchor}", "--direction=incoming", "--scope=/");
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal("ERROR: --scope must name a document path prefix.", result.Failure.Message);
    }
}
