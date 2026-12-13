using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class SourceSearchSnippetTests : IntegrationTestBase
{
    private async Task IndexSnippetFixtureAsync()
    {
        CreateProject("SnipProj", new Dictionary<string, string>
        {
            ["Text.cs"] = "// alpha beta gamma delta epsilon zeta eta theta iota kappa needle lambda mu\nnamespace SnipProj { static class T { } }\n",
            ["Twice.cs"] = "// needle one two three four five six seven needle needle eight\n",
            ["Shapes.cs"] = "namespace SnipProj { static class R { } }\n"
        });
        await RunFullIndexAsync(DbPath);
    }

    private async Task<Dictionary<string, string>> RunSourceSearchAsync(string query, int snippetTokens = 64)
    {
        var stdout = await CliModeRunner.RunAsync("search", [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--type=source",
            $"--query={query}",
            $"--snippet-tokens={snippetTokens}"
        ]);
        using var doc = JsonDocument.Parse(stdout);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            Assert.Equal("source", item.GetProperty("type").GetString());
            var path = item.GetProperty("document_path").GetString()!;
            var snippet = item.GetProperty("snippet").GetString()!;
            map[path] = snippet;
        }
        return map;
    }

    private static string SnippetForFile(Dictionary<string, string> snippets, string fileName) =>
        snippets.Single(kvp => kvp.Key.EndsWith("/" + fileName, StringComparison.Ordinal)).Value;

    [Fact]
    public async Task Snippet_ShowsTheMatchInAWindow()
    {
        await IndexSnippetFixtureAsync();
        var snippets = await RunSourceSearchAsync("needle", snippetTokens: 5);
        Assert.Equal("…iota kappa <mark>needle</mark> lambda mu…", SnippetForFile(snippets, "Text.cs"));
    }

    [Fact]
    public async Task Snippet_WindowHoldsTheFirstMatch()
    {
        await IndexSnippetFixtureAsync();
        var snippets = await RunSourceSearchAsync("needle", snippetTokens: 3);
        Assert.Equal("<mark>needle</mark> one two…", SnippetForFile(snippets, "Twice.cs"));
        Assert.Equal("…kappa <mark>needle</mark> lambda…", SnippetForFile(snippets, "Text.cs"));
    }

    [Fact]
    public async Task Snippet_PhraseIsOneMarkedSpan()
    {
        await IndexSnippetFixtureAsync();
        var snippets = await RunSourceSearchAsync("kappa needle", snippetTokens: 5);
        Assert.Equal("…iota <mark>kappa needle</mark> lambda mu…", SnippetForFile(snippets, "Text.cs"));
    }

    [Fact]
    public async Task Snippet_SourceControlCharacters_DoNotMoveTheMark()
    {
        await IndexFullAsync("App", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace App;\n// \u0002decoy\u0003 needle\npublic class A { }\n"
        });

        var snippets = await RunSourceSearchAsync("needle", snippetTokens: 1);
        Assert.Equal("…<mark>needle</mark>…", SnippetForFile(snippets, "A.cs"));
    }

    [Fact]
    public async Task Snippet_UnpairedSourceMarker_DoesNotWidenTheMark()
    {
        await IndexFullAsync("App", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace App;\n// \u0002 lead needle tail\npublic class B { }\n"
        });

        var snippets = await RunSourceSearchAsync("needle", snippetTokens: 1);
        Assert.Equal("…<mark>needle</mark>…", SnippetForFile(snippets, "B.cs"));
    }

    [Fact]
    public async Task Snippet_SourceMarkersNextToMatch_StayOutsideTheMark()
    {
        await IndexFullAsync("App", new Dictionary<string, string>
        {
            ["Adjacent.cs"] = "namespace App;\n// lead \u0002needle\u0003\u0003 tail\npublic class A { }\n"
        });

        var snippets = await RunSourceSearchAsync("needle", snippetTokens: 3);
        Assert.Equal("…lead \u0002<mark>needle</mark>\u0003\u0003 tail…", SnippetForFile(snippets, "Adjacent.cs"));
    }

    [Fact]
    public async Task Snippet_MatchLongerThanTheLimit_KeepsTheWholeMatch()
    {
        await IndexFullAsync("App", new Dictionary<string, string>
        {
            ["C.cs"] = "namespace App;\n// gamma alpha beta delta\npublic class C { }\n"
        });

        var snippets = await RunSourceSearchAsync("alpha beta", snippetTokens: 1);
        Assert.Equal("…<mark>alpha beta</mark>…", SnippetForFile(snippets, "C.cs"));
    }

    [Fact]
    public async Task Snippet_FragmentFallbackHasTheSameFormat()
    {
        await IndexSnippetFixtureAsync();
        var snippets = await RunSourceSearchAsync("eedl", snippetTokens: 5);
        Assert.Equal("…iota kappa n<mark>eedl</mark>e lambda mu…", SnippetForFile(snippets, "Text.cs"));
    }

    [Fact]
    public async Task SourceSearch_DoesNotMatchThePath()
    {
        await IndexSnippetFixtureAsync();
        var snippets = await RunSourceSearchAsync("Shapes");
        Assert.Empty(snippets);
    }

    private SqliteConnection OpenSeededConnection()
    {
        using (var store = OpenStore(DbPath))
        {
            store.Close();
        }

        var connection = OpenDbConnection();
        TextCaseMatching.Register(connection);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys=OFF;";
            pragma.ExecuteNonQuery();
        }

        return connection;
    }

    private static void InsertSourceDoc(
        SqliteConnection connection,
        string snapshotId,
        string relPath,
        string content,
        string docId,
        string versionId,
        bool isGenerated = false,
        bool seedFts = true)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var lineStarts = LineBreaks.ComputeLineStartsJson(bytes);
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "INSERT OR IGNORE INTO documents (document_id, relative_path) VALUES (@did, @path);";
            cmd.Parameters.AddWithValue("@did", docId);
            cmd.Parameters.AddWithValue("@path", relPath);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated) VALUES (@vid, @did, @hash, @content, 'utf-8', @bc, @ls, @gen);";
            cmd.Parameters.AddWithValue("@vid", versionId);
            cmd.Parameters.AddWithValue("@did", docId);
            cmd.Parameters.AddWithValue("@hash", hash);
            cmd.Parameters.AddWithValue("@content", bytes);
            cmd.Parameters.AddWithValue("@bc", bytes.Length);
            cmd.Parameters.AddWithValue("@ls", lineStarts);
            cmd.Parameters.AddWithValue("@gen", isGenerated ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES (@sid, @vid);";
            cmd.Parameters.AddWithValue("@sid", snapshotId);
            cmd.Parameters.AddWithValue("@vid", versionId);
            cmd.ExecuteNonQuery();
        }
        if (seedFts)
        {
            using var ftsCmd = connection.CreateCommand();
            ftsCmd.CommandText = "INSERT INTO source_fts (document_path, content, snapshot_id, document_version_id) VALUES (@path, @content, @sid, @vid);";
            ftsCmd.Parameters.AddWithValue("@path", relPath);
            ftsCmd.Parameters.AddWithValue("@content", content);
            ftsCmd.Parameters.AddWithValue("@sid", snapshotId);
            ftsCmd.Parameters.AddWithValue("@vid", versionId);
            ftsCmd.ExecuteNonQuery();
        }
    }

    private const string OrderSnapshot = "snap-source-matrix";

    private static void SeedOrderMatrix(SqliteConnection connection)
    {
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Exact.cs", "class Order { Order Alpha() { } }\n", "doc-exact", "ver-exact");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Exact.cs", "Order beta filler filler filler\n", "doc-exact", "ver-exact2");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Dup.cs", "class PreOrderDup { }\n", "doc-dup", "ver-dup-a");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Dup.cs", "class PreOrderSecond { }\n", "doc-dup", "ver-dup-b");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Generated.g.cs", "class OrderGenerated { }\n", "doc-gen", "ver-gen", isGenerated: true);
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Interior.cs", "class PreOrderItem { }\n", "doc-interior", "ver-interior");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Later.cs", "class PreOrderTail { }\n", "doc-later", "ver-later");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Short.cs", "Ord\n", "doc-short", "ver-short");
        InsertSourceDoc(connection, OrderSnapshot, "src/App/Unrelated.cs", "nothing here\n", "doc-unrelated", "ver-unrelated");
    }

    private static string[] Paths(List<SourceSearchResult> results) =>
        results.Select(r => r.DocumentPath).ToArray();

    [Fact]
    public void SourceSearch_MixedFtsAndFallbackResults_AreDeduplicatedAndOrdered()
    {
        using var connection = OpenSeededConnection();
        SeedOrderMatrix(connection);
        var store = new SearchSourceStore(connection);

        var results = store.SearchSource("Order", OrderSnapshot, limit: 10, includeGenerated: false);
        Assert.Equal(
            ["src/App/Exact.cs", "src/App/Dup.cs", "src/App/Interior.cs", "src/App/Later.cs"],
            Paths(results));
        Assert.Contains("<mark>Order</mark>", results[0].Snippet, StringComparison.Ordinal);
        Assert.Contains("Pre<mark>Order</mark>Dup", results[1].Snippet, StringComparison.Ordinal);
        Assert.Contains("Pre<mark>Order</mark>Item", results[2].Snippet, StringComparison.Ordinal);

        var limited = store.SearchSource("Order", OrderSnapshot, limit: 2, includeGenerated: false);
        Assert.Equal(["src/App/Exact.cs", "src/App/Dup.cs"], Paths(limited));

        var withGenerated = store.SearchSource("Order", OrderSnapshot, limit: 10, includeGenerated: true);
        Assert.Equal(
            ["src/App/Exact.cs", "src/App/Dup.cs", "src/App/Generated.g.cs", "src/App/Interior.cs", "src/App/Later.cs"],
            Paths(withGenerated));
    }

    [Fact]
    public void SourceSearch_Fallback_IsCaseInsensitiveAndSkippedWhenFullNonIdentifierOrEmpty()
    {
        using var connection = OpenSeededConnection();
        SeedOrderMatrix(connection);
        var store = new SearchSourceStore(connection);

        var folded = store.SearchSource("order", OrderSnapshot, limit: 10, includeGenerated: false);
        Assert.Equal(
            ["src/App/Exact.cs", "src/App/Dup.cs", "src/App/Interior.cs", "src/App/Later.cs"],
            Paths(folded));

        var full = store.SearchSource("Order", OrderSnapshot, limit: 1, includeGenerated: false);
        Assert.Equal(["src/App/Exact.cs"], Paths(full));

        var nonIdentifier = store.SearchSource("Order!", OrderSnapshot, limit: 10, includeGenerated: false);
        Assert.Equal(["src/App/Exact.cs"], Paths(nonIdentifier));

        Assert.Empty(store.SearchSource("Ord\"er", OrderSnapshot, limit: 10, includeGenerated: false));
        Assert.Empty(store.SearchSource("Zzzqqq", OrderSnapshot, limit: 10, includeGenerated: false));
        Assert.Empty(store.SearchSource("", OrderSnapshot, limit: 10, includeGenerated: false));
        Assert.Empty(store.SearchSource("   ", OrderSnapshot, limit: 10, includeGenerated: false));
    }

    [Fact]
    public void SourceSearch_Fallback_DoesNotEvaluateCorpusFunctionInSql()
    {
        using var connection = OpenSeededConnection();
        const string snapshotId = "snap-source-count";
        InsertSourceDoc(connection, snapshotId, "src/Count/a.cs", "filler one two three\n", "doc-c1", "ver-c1");
        InsertSourceDoc(connection, snapshotId, "src/Count/b.cs", "filler four five six\n", "doc-c2", "ver-c2");
        InsertSourceDoc(connection, snapshotId, "src/Count/c.cs", "class Order { }\n", "doc-c3", "ver-c3");
        InsertSourceDoc(connection, snapshotId, "src/Count/d.cs", "class PreOrderItem { }\n", "doc-c4", "ver-c4");
        InsertSourceDoc(connection, snapshotId, "src/Count/e.cs", "class PreOrderTail { }\n", "doc-c5", "ver-c5");
        InsertSourceDoc(connection, snapshotId, "src/Count/f.cs", "filler seven eight\n", "doc-c6", "ver-c6");

        var evaluated = new List<string?>();
        connection.CreateFunction<string?, string?, bool>(
            TextCaseMatching.SqlFunctionName,
            (text, query) =>
            {
                evaluated.Add(text);
                return TextCaseMatching.ContainsIgnoreCase(text, query);
            },
            isDeterministic: true);
        var store = new SearchSourceStore(connection);

        var results = store.SearchSource("Order", snapshotId, limit: 2, includeGenerated: false);
        Assert.Equal(["src/Count/c.cs", "src/Count/d.cs"], Paths(results));
        Assert.Empty(evaluated);

        var full = store.SearchSource("Order", snapshotId, limit: 1, includeGenerated: false);
        Assert.Equal(["src/Count/c.cs"], Paths(full));
        Assert.Empty(evaluated);
    }

    [Fact]
    public void SourceSearch_RankTieForSamePath_PicksLowerRowIdOnce()
    {
        using var connection = OpenSeededConnection();
        const string snapshotId = "snap-source-tie";
        InsertSourceDoc(connection, snapshotId, "src/Tie.cs", "Order alpha\n", "doc-tie", "ver-tie1");
        InsertSourceDoc(connection, snapshotId, "src/Tie.cs", "Order gamma\n", "doc-tie", "ver-tie2");
        var store = new SearchSourceStore(connection);

        var results = store.SearchSource("Order", snapshotId, limit: 5, includeGenerated: false);
        var result = Assert.Single(results);
        Assert.Equal("src/Tie.cs", result.DocumentPath);
        Assert.Equal("<mark>Order</mark> alpha", result.Snippet);
    }

    [Fact]
    public void SourceSearch_UnicodeFallbackAndPathOrder_ArePreserved()
    {
        using var connection = OpenSeededConnection();
        const string snapshotId = "snap-source-uni";
        InsertSourceDoc(connection, snapshotId, "src/Uni/Exact.cs", "Übung alpha beta\n", "doc-uexact", "ver-uexact");
        InsertSourceDoc(connection, snapshotId, "src/Uni/Interior.cs", "// ÜBELWEG marker\nclass X { }\n", "doc-uinterior", "ver-uinterior");
        InsertSourceDoc(connection, snapshotId, "src/Uni/\uFFFD.cs", "PreOrderItem\n", "doc-urepl", "ver-urepl");
        InsertSourceDoc(connection, snapshotId, "src/Uni/\U0001F600.cs", "PreOrderItem\n", "doc-uemoji", "ver-uemoji");
        var store = new SearchSourceStore(connection);

        var exact = Assert.Single(store.SearchSource("Übung", snapshotId, limit: 10, includeGenerated: false));
        Assert.Equal("src/Uni/Exact.cs", exact.DocumentPath);
        Assert.Equal("<mark>Übung</mark> alpha beta", exact.Snippet);

        var interior = Assert.Single(store.SearchSource("übel", snapshotId, limit: 10, includeGenerated: false));
        Assert.Equal("src/Uni/Interior.cs", interior.DocumentPath);
        Assert.Contains("<mark>ÜBEL</mark>", interior.Snippet, StringComparison.Ordinal);

        var ordered = store.SearchSource("Order", snapshotId, limit: 10, includeGenerated: false);
        Assert.Equal(["src/Uni/\uFFFD.cs", "src/Uni/\U0001F600.cs"], Paths(ordered));
    }

    [Fact]
    public void SourceSearchSql_FtsWindowBreaksRankTiesByRowId()
    {
        Assert.Contains("ORDER BY source_fts.rank, source_fts.rowid", SearchSourceStore.FtsMatchSql(false), StringComparison.Ordinal);
    }

    [Fact]
    public void FallbackSql_SelectsNarrowKeysWithoutCorpusFunction()
    {
        var sql = SearchSourceStore.FallbackSql(false);
        Assert.DoesNotContain(TextCaseMatching.SqlFunctionName, sql, StringComparison.Ordinal);
        Assert.DoesNotContain("CAST(dv.content AS TEXT)", sql, StringComparison.Ordinal);
        Assert.Contains("length(CAST(dv.content AS BLOB))", sql, StringComparison.Ordinal);
    }
}
