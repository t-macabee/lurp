using Lurp.Storage;
using Microsoft.Data.Sqlite;
using System.Text;

namespace Lurp.Tests;

public sealed class TextSearchStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteIndexStore _store;
    private const string SnapshotId = "test-snap-1";

    public TextSearchStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"lurp_textsearch_{Guid.NewGuid():N}.db");
        _store = new SqliteIndexStore(_dbPath);
        _store.Open();
        _store.RunMigrations();
        Seed();
    }

    public void Dispose()
    {
        _store.Close();
        TestDatabase.Delete(_dbPath);
        GC.SuppressFinalize(this);
    }

    private void Seed()
    {
        using var conn = TestDatabase.Open(_dbPath);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys=OFF;";
            pragma.ExecuteNonQuery();
        }

        InsertDoc(conn, "src/TestProject/Foo.cs", "namespace TestProject;\n\npublic class Foo\n{\n    public void Bar()\n    {\n        var x = (string?)null;\n        var y = \"Newpassword1!\";\n        var z = \"Newpassword1!\";\n        // comment with (string?)null\n        var w = \"hello\";\n    }\n}\n", "doc-foo", "ver-foo", isGenerated: false);
        InsertDoc(conn, "src/TestProject/Baz.cs", "namespace TestProject;\n\npublic class Baz\n{\n    public string Password => \"Newpassword1!\";\n    public void Qux()\n    {\n        var a = (string?)null;\n    }\n}\n", "doc-baz", "ver-baz", isGenerated: false);
        InsertDoc(conn, "src/TestProject/Generated.g.cs", "namespace TestProject;\n\npublic class Generated\n{\n    public void M() { }\n}\n", "doc-gen", "ver-gen", isGenerated: true);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES ('S:gen', 'T:TestProject.Generated', 'TestProject, Version=1.0.0.0', 'Type');";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO declarations (symbol_id, document_version_id, full_start, full_end, is_generated) VALUES ('S:gen', 'ver-gen', 0, 10, 1);";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    private static void InsertDoc(SqliteConnection conn, string relPath, string content, string docId, string versionId, bool isGenerated = false, string snapshotId = SnapshotId)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var lineStarts = LineBreaks.ComputeLineStartsJson(bytes);
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = "INSERT OR IGNORE INTO documents (document_id, relative_path) VALUES (@did, @path);";
        cmd2.Parameters.AddWithValue("@did", docId);
        cmd2.Parameters.AddWithValue("@path", relPath);
        cmd2.ExecuteNonQuery();
        using var cmd3 = conn.CreateCommand();
        cmd3.CommandText = "INSERT OR IGNORE INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated) VALUES (@vid, @did, @hash, @content, 'utf-8', @bc, @ls, @gen);";
        cmd3.Parameters.AddWithValue("@vid", versionId);
        cmd3.Parameters.AddWithValue("@did", docId);
        cmd3.Parameters.AddWithValue("@hash", hash);
        cmd3.Parameters.AddWithValue("@content", bytes);
        cmd3.Parameters.AddWithValue("@bc", bytes.Length);
        cmd3.Parameters.AddWithValue("@ls", lineStarts);
        cmd3.Parameters.AddWithValue("@gen", isGenerated ? 1 : 0);
        cmd3.ExecuteNonQuery();
        using var cmd4 = conn.CreateCommand();
        cmd4.CommandText = "INSERT OR IGNORE INTO snapshot_documents (snapshot_id, document_version_id) VALUES (@sid, @vid);";
        cmd4.Parameters.AddWithValue("@sid", snapshotId);
        cmd4.Parameters.AddWithValue("@vid", versionId);
        cmd4.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Phase1B_ShortPageDoesNotDecodeUnusedVersionKeys(bool grep)
    {
        const int tail = 128;
        const int width = 4096;
        using var connection = TestDatabase.Open(_dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=OFF;";
        command.ExecuteNonQuery();
        foreach (var snap in new[] { "short", "long" })
        {
            for (var i = 0; i < tail + 2; i++)
            {
                var key = snap + i;
                var suffix = i >= 2 && snap == "long" ? new string('x', width) : "";
                InsertDoc(connection, $"{i:D4}.cs", "PreOrderItem", key, key + suffix, snapshotId: snap);
            }
        }

        void Read(string snap)
        {
            if (grep)
            {
                var page = _store.SearchTextPage("Order", snap, 1, true, false, null);
                Assert.Equal(tail + 2, page.TotalCount);
                Assert.Equal("0000.cs", Assert.Single(page.Items).DocumentPath);
            }
            else
                Assert.Equal("0000.cs", Assert.Single(_store.SearchSource("Order", snap, 1, true)).DocumentPath);
        }

        Read("short");
        Read("long");
        var baseline = AllocationProbe.Measure(() => Read("short"));
        var actual = AllocationProbe.Measure(() => Read("long"));
        Assert.True(actual - baseline < tail * width, $"Extra bytes for unused keys: {actual - baseline}");
    }

    [Fact]
    public void Grep_FindsExactStringWithLineNumbers()
    {
        var page = _store.SearchTextPage("(string?)null", SnapshotId, 50, false, false, null);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(3, page.Items.Count);
        // Ordered by path then offset: Baz.cs before Foo.cs? Actually Foo.cs path "src/TestProject/Foo.cs" < "src/TestProject/Baz.cs"? Wait alphabetical: Baz < Foo? Let's check: "Baz" vs "Foo": B < F, so Baz.cs first.
        // Our store orders by relative_path ascending, so Baz.cs first, Foo.cs second.
        // Baz has 1, Foo has 2 => total 3, ordering: Baz first, Foo next two
        var first = page.Items[0];
        Assert.Equal("src/TestProject/Baz.cs", first.DocumentPath);
        Assert.Equal(8, first.StartLine);
        // Column 0-based: "        var a = " is 8 spaces + "var a = " (8) = 16
        Assert.Equal(16, first.StartColumn);
        Assert.Equal(8, first.EndLine);
        // Check line_text
        Assert.Contains("(string?)null", first.LineText);
    }

    [Fact]
    public void Grep_CaseSensitive_RespectsIgnoreCaseFlag()
    {
        var sensitive = _store.SearchTextPage("newpassword1!", SnapshotId, 50, false, false, null);
        Assert.Equal(0, sensitive.TotalCount);
        var insensitive = _store.SearchTextPage("newpassword1!", SnapshotId, 50, false, true, null);
        Assert.Equal(3, insensitive.TotalCount);
    }

    [Fact]
    public void Grep_IgnoreCase_MatchesNonAsciiLetters()
    {
        const string snap = "snap-uni";
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=OFF;"; pragma.ExecuteNonQuery(); }
            InsertDoc(conn, "P/Uni.cs", "namespace Ns;\n// ÜNÏCODE marker\nclass Uni { }\n", "doc-uni", "ver-uni", snapshotId: snap);
        }

        var page = _store.SearchTextPage("ünïcode", snap, 50, includeGenerated: false, ignoreCase: true, cursor: null);
        Assert.Equal(1, page.TotalCount);
        var item = Assert.Single(page.Items);
        Assert.Equal("P/Uni.cs", item.DocumentPath);
        Assert.Equal(2, item.StartLine);
        Assert.Equal(3, item.StartColumn);
        Assert.Equal(2, item.EndLine);
        Assert.Equal(10, item.EndColumn);
        Assert.Equal("// ÜNÏCODE marker", item.LineText);
    }

    [Fact]
    public void Grep_Pagination_ReturnsEachPageInOrder()
    {
        const string snap = "snap-page";
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=OFF;"; pragma.ExecuteNonQuery(); }
            InsertDoc(conn, "a/One.cs", "Foo Foo\nFoo\n", "doc-one", "ver-one", snapshotId: snap);
            InsertDoc(conn, "b/Two.cs", "Foo\n", "doc-two", "ver-two", snapshotId: snap);
        }

        var page1 = _store.SearchTextPage("Foo", snap, 2, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Equal(4, page1.TotalCount);
        Assert.Equal(2, page1.Items.Count);
        Assert.NotNull(page1.NextCursor);
        Assert.Equal(("a/One.cs", 1, 0), (page1.Items[0].DocumentPath, page1.Items[0].StartLine, page1.Items[0].StartColumn));
        Assert.Equal(("a/One.cs", 1, 4), (page1.Items[1].DocumentPath, page1.Items[1].StartLine, page1.Items[1].StartColumn));

        var cursor = TextSearchCursor.TryDecode(page1.NextCursor!);
        Assert.NotNull(cursor);
        var page2 = _store.SearchTextPage("Foo", snap, 2, includeGenerated: false, ignoreCase: false, cursor: cursor);
        Assert.Equal(4, page2.TotalCount);
        Assert.Equal(2, page2.Items.Count);
        Assert.Null(page2.NextCursor);
        Assert.Equal(("a/One.cs", 2, 0), (page2.Items[0].DocumentPath, page2.Items[0].StartLine, page2.Items[0].StartColumn));
        Assert.Equal(("b/Two.cs", 1, 0), (page2.Items[1].DocumentPath, page2.Items[1].StartLine, page2.Items[1].StartColumn));
    }

    [Fact]
    public void Grep_IncludeGenerated_FiltersCorrectly()
    {
        var without = _store.SearchTextPage("Generated", SnapshotId, 50, false, false, null);
        Assert.Equal(0, without.TotalCount);
        var with = _store.SearchTextPage("Generated", SnapshotId, 50, true, false, null);
        Assert.True(with.TotalCount > 0);
        Assert.Contains(with.Items, r => r.DocumentPath == "src/TestProject/Generated.g.cs");
    }

    [Fact]
    public void Grep_IncludeGenerated_FiltersDeclarationLessGeneratedDocument()
    {
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys=OFF;";
                pragma.ExecuteNonQuery();
            }

            InsertDoc(
                conn,
                "src/TestProject/OnlyUsings.g.cs",
                "// <auto-generated/>\nglobal using System;\n// Generated marker comment\n",
                "doc-only-usings",
                "ver-only-usings",
                isGenerated: true);
        }

        var without = _store.SearchTextPage("Generated", SnapshotId, 50, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Equal(0, without.TotalCount);

        var with = _store.SearchTextPage("Generated", SnapshotId, 50, includeGenerated: true, ignoreCase: false, cursor: null);
        Assert.Contains(with.Items, r => r.DocumentPath == "src/TestProject/Generated.g.cs");
        Assert.Contains(with.Items, r => r.DocumentPath == "src/TestProject/OnlyUsings.g.cs");
    }

    [Fact]
    public void Grep_Occurrences_DoNotOverlap()
    {
        const string snap = "snap-overlap";
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=OFF;"; pragma.ExecuteNonQuery(); }
            InsertDoc(conn, "P/A.cs", "var s = \"aaa\";\n", "doc-pa", "ver-pa", snapshotId: snap);
            InsertDoc(conn, "P/B.cs", "var t = \"aaaa\";\n", "doc-pb", "ver-pb", snapshotId: snap);
        }

        var page = _store.SearchTextPage("aa", snap, 50, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(
            [("P/A.cs", 1, 9), ("P/B.cs", 1, 9), ("P/B.cs", 1, 11)],
            page.Items.Select(i => (i.DocumentPath, i.StartLine, i.StartColumn)).ToArray());
    }

    [Fact]
    public void Grep_Cursor_InvalidFingerprint_Throws()
    {
        var page1 = _store.SearchTextPage("Newpassword1!", SnapshotId, 2, false, false, null);
        Assert.NotNull(page1.NextCursor);
        var bad = TextSearchCursor.TryDecode(
            new TextSearchCursor(SnapshotId, "badfp", page1.Items[0].DocumentPath, page1.Items[0].StartOffset).Encode());
        Assert.Throws<ArgumentException>(() => _store.SearchTextPage("Newpassword1!", SnapshotId, 2, false, false, bad));
    }

    private static void InsertDocWithLineStarts(SqliteConnection conn, string relPath, string content, string docId, string versionId, string lineStartsJson, string snapshotId)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = "INSERT OR IGNORE INTO documents (document_id, relative_path) VALUES (@did, @path);";
        cmd2.Parameters.AddWithValue("@did", docId);
        cmd2.Parameters.AddWithValue("@path", relPath);
        cmd2.ExecuteNonQuery();
        using var cmd3 = conn.CreateCommand();
        cmd3.CommandText = "INSERT OR IGNORE INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated) VALUES (@vid, @did, @hash, @content, 'utf-8', @bc, @ls, 0);";
        cmd3.Parameters.AddWithValue("@vid", versionId);
        cmd3.Parameters.AddWithValue("@did", docId);
        cmd3.Parameters.AddWithValue("@hash", hash);
        cmd3.Parameters.AddWithValue("@content", bytes);
        cmd3.Parameters.AddWithValue("@bc", bytes.Length);
        cmd3.Parameters.AddWithValue("@ls", lineStartsJson);
        cmd3.ExecuteNonQuery();
        using var cmd4 = conn.CreateCommand();
        cmd4.CommandText = "INSERT OR IGNORE INTO snapshot_documents (snapshot_id, document_version_id) VALUES (@sid, @vid);";
        cmd4.Parameters.AddWithValue("@sid", snapshotId);
        cmd4.Parameters.AddWithValue("@vid", versionId);
        cmd4.ExecuteNonQuery();
    }

    [Fact]
    public void Grep_TwoFiles_PagingOneByOne_KeepsExactTotalPastEnd()
    {
        const string snap = "snap-grep-stream";
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=OFF;"; pragma.ExecuteNonQuery(); }
            InsertDoc(conn, "a/First.cs", "aaaa", "doc-first", "ver-first", snapshotId: snap);
            InsertDoc(conn, "b/Second.cs", "aa", "doc-second", "ver-second", snapshotId: snap);
        }

        var walked = new List<(string Path, int Offset)>();
        TextSearchCursor? cursor = null;
        var pages = 0;
        do
        {
            var page = _store.SearchTextPage("aa", snap, 1, includeGenerated: false, ignoreCase: false, cursor: cursor);
            Assert.Equal(3, page.TotalCount);
            walked.AddRange(page.Items.Select(i => (i.DocumentPath, i.StartOffset)));
            cursor = page.NextCursor is null ? null : TextSearchCursor.TryDecode(page.NextCursor);
            pages++;
            Assert.True(pages <= 3);
        } while (cursor is not null);

        Assert.Equal([("a/First.cs", 0), ("a/First.cs", 2), ("b/Second.cs", 0)], walked);
        Assert.Equal(3, pages);

        var fingerprint = TextSearchCursor.ComputeFingerprint("aa", false, false);
        var beyond = _store.SearchTextPage(
            "aa", snap, 1, includeGenerated: false, ignoreCase: false,
            TextSearchCursor.TryDecode(new TextSearchCursor(snap, fingerprint, "b/Second.cs", 0).Encode()));
        Assert.Empty(beyond.Items);
        Assert.Equal(3, beyond.TotalCount);
        Assert.Null(beyond.NextCursor);
    }

    [Fact]
    public void Grep_InvalidLineStartsBeyondReturnedPage_DoNotThrowUntilNeeded()
    {
        const string snap = "snap-grep-lazy-map";
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=OFF;"; pragma.ExecuteNonQuery(); }
            InsertDoc(conn, "a/Good.cs", "needle\n", "doc-good", "ver-good", snapshotId: snap);
            InsertDocWithLineStarts(conn, "b/Bad.cs", "needle needle\n", "doc-bad", "ver-bad", "not-json", snap);
        }

        var page1 = _store.SearchTextPage("needle", snap, 1, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Equal(3, page1.TotalCount);
        var first = Assert.Single(page1.Items);
        Assert.Equal("a/Good.cs", first.DocumentPath);
        Assert.NotNull(page1.NextCursor);

        var cursor = TextSearchCursor.TryDecode(page1.NextCursor!);
        Assert.NotNull(cursor);
        Assert.Throws<InvalidOperationException>(() =>
            _store.SearchTextPage("needle", snap, 1, includeGenerated: false, ignoreCase: false, cursor));
    }

    [Fact]
    public void Grep_MatrixExactTotalsOffsetsAndOrdering()
    {
        const string snap = "snap-grep-matrix";
        using (var conn = TestDatabase.Open(_dbPath))
        {
            using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=OFF;"; pragma.ExecuteNonQuery(); }
            InsertDoc(conn, "m/Multi.cs", "foo\nbar foo\nbar\n", "doc-multi", "ver-multi", snapshotId: snap);
            InsertDoc(conn, "m/Emoji.cs", "\U0001F600 needle\nsecond needle\n", "doc-emoji", "ver-emoji", snapshotId: snap);
            InsertDoc(conn, "m/Crlf.cs", "one\r\nneedle\r\nthree\r\n", "doc-crlf", "ver-crlf", snapshotId: snap);
            InsertDoc(conn, "m/Count.cs", "count Count COUNT\n", "doc-count", "ver-count", snapshotId: snap);
            InsertDoc(conn, "m/Gen.cs", "needle\n", "doc-genmatrix", "ver-genmatrix", isGenerated: true, snapshotId: snap);
            InsertDoc(conn, "x/\U0001F600.cs", "needle\n", "doc-xemoji", "ver-xemoji", snapshotId: snap);
            InsertDoc(conn, "x/\uFFFD.cs", "needle\n", "doc-xrepl", "ver-xrepl", snapshotId: snap);
        }

        var needle = _store.SearchTextPage("needle", snap, 50, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Equal(5, needle.TotalCount);
        Assert.Equal(
            [("m/Crlf.cs", 5), ("m/Emoji.cs", 3), ("m/Emoji.cs", 17), ("x/\U0001F600.cs", 0), ("x/\uFFFD.cs", 0)],
            needle.Items.Select(i => (i.DocumentPath, i.StartOffset)).ToArray());

        var crlf = Assert.Single(needle.Items, i => i.DocumentPath == "m/Crlf.cs");
        Assert.Equal((2, 0, 2, 6), (crlf.StartLine, crlf.StartColumn, crlf.EndLine, crlf.EndColumn));
        Assert.Equal("needle", crlf.LineText);

        var emojiHits = needle.Items.Where(i => i.DocumentPath == "m/Emoji.cs").ToArray();
        Assert.Equal(2, emojiHits.Length);
        Assert.Equal((1, 3, 1, 9), (emojiHits[0].StartLine, emojiHits[0].StartColumn, emojiHits[0].EndLine, emojiHits[0].EndColumn));
        Assert.Equal("\U0001F600 needle", emojiHits[0].LineText);
        Assert.Equal((2, 7, 2, 13), (emojiHits[1].StartLine, emojiHits[1].StartColumn, emojiHits[1].EndLine, emojiHits[1].EndColumn));
        Assert.Equal("second needle", emojiHits[1].LineText);

        var withGenerated = _store.SearchTextPage("needle", snap, 50, includeGenerated: true, ignoreCase: false, cursor: null);
        Assert.Equal(6, withGenerated.TotalCount);
        Assert.Equal("m/Gen.cs", withGenerated.Items[3].DocumentPath);

        var walked = new List<(string Path, int Offset)>();
        TextSearchCursor? walkCursor = null;
        do
        {
            var page = _store.SearchTextPage("needle", snap, 2, includeGenerated: false, ignoreCase: false, cursor: walkCursor);
            Assert.Equal(5, page.TotalCount);
            walked.AddRange(page.Items.Select(i => (i.DocumentPath, i.StartOffset)));
            walkCursor = page.NextCursor is null ? null : TextSearchCursor.TryDecode(page.NextCursor);
        } while (walkCursor is not null);
        Assert.Equal(
            [("m/Crlf.cs", 5), ("m/Emoji.cs", 3), ("m/Emoji.cs", 17), ("x/\U0001F600.cs", 0), ("x/\uFFFD.cs", 0)],
            walked);

        var multiline = _store.SearchTextPage("foo\nbar", snap, 50, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Equal(2, multiline.TotalCount);
        Assert.Equal(
            [(1, 0, 2, 3, 0), (2, 4, 3, 3, 8)],
            multiline.Items.Select(i => (i.StartLine, i.StartColumn, i.EndLine, i.EndColumn, i.StartOffset)).ToArray());
        Assert.Equal("foo", multiline.Items[0].LineText);
        Assert.Equal("bar foo", multiline.Items[1].LineText);

        var folded = _store.SearchTextPage("COUNT", snap, 50, includeGenerated: false, ignoreCase: true, cursor: null);
        Assert.Equal(3, folded.TotalCount);
        Assert.Equal([0, 6, 12], folded.Items.Select(i => i.StartOffset).ToArray());
        Assert.All(folded.Items, i => Assert.Equal("m/Count.cs", i.DocumentPath));

        var absent = _store.SearchTextPage("absent-needle", snap, 50, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Empty(absent.Items);
        Assert.Equal(0, absent.TotalCount);
        Assert.Null(absent.NextCursor);

        var absentFolded = _store.SearchTextPage("ABSENT-NEEDLE", snap, 50, includeGenerated: false, ignoreCase: true, cursor: null);
        Assert.Equal(0, absentFolded.TotalCount);

        var emptyQuery = _store.SearchTextPage("", snap, 50, includeGenerated: false, ignoreCase: false, cursor: null);
        Assert.Empty(emptyQuery.Items);
        Assert.Equal(0, emptyQuery.TotalCount);
        Assert.Null(emptyQuery.NextCursor);

        var fingerprint = TextSearchCursor.ComputeFingerprint("needle", false, false);
        Assert.Throws<ArgumentException>(() => _store.SearchTextPage(
            "needle", snap, 5, includeGenerated: false, ignoreCase: false,
            TextSearchCursor.TryDecode(new TextSearchCursor("snap-grep-other", fingerprint, "m/Crlf.cs", 5).Encode())));
    }
}
