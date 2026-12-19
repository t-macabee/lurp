using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class AnnotationCursorOrderTests : IntegrationTestBase
{
    private const string DocA = "src/AnnProj/Models.cs";
    private const string DocB = "src/AnnProj/Other.cs";

    private sealed record ExpectedRow(long Id, string Value, string Kind, string? DocumentPath, string SymbolKey);

    private static readonly ExpectedRow[] AllRows =
    [
        new(1, "w1", "note", null, "Foo"),
        new(2, "e1", "todo", DocA, "Foo"),
        new(3, "w2", "note", null, "Bar"),
        new(4, "e2", "note", DocA, "Bar"),
        new(7, "w4", "note", null, "Other"),
        new(8, "e4", "note", DocB, "Other"),
        new(10, "e5", "todo", DocB, "Foo"),
        new(11, "w6", "note", null, "Bar"),
        new(13, "w7", "note", null, "Foo"),
        new(14, "e7", "note", DocA, "Bar")
    ];

    private static readonly Dictionary<string, string[]> DeclaredByDocument = new(StringComparer.Ordinal)
    {
        [DocA] = ["Foo", "Bar"],
        [DocB] = ["Other"]
    };

    private sealed record Seeded(string SnapshotId, string WorkspaceId, Dictionary<string, string> Symbols);

    private async Task<Seeded> SeedCustomAsync()
    {
        var snapshot = await IndexFullAsync("AnnProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace AnnProj;
                public class Foo { public void M() { } }
                public class Bar { }
                """,
            ["Other.cs"] = """
                namespace AnnProj;
                public class Other { }
                """
        });
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        string workspaceId;
        using (var store = OpenStore(DbPath))
        {
            symbols["Foo"] = HandlerBootstrap.ResolveSymbolArg(store, "AnnProj.Foo", snapshot);
            symbols["Bar"] = HandlerBootstrap.ResolveSymbolArg(store, "AnnProj.Bar", snapshot);
            symbols["Other"] = HandlerBootstrap.ResolveSymbolArg(store, "AnnProj.Other", snapshot);
            workspaceId = store.LoadSnapshot(snapshot)!.WorkspaceId;
        }

        using (var connection = OpenDbConnection())
        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM annotations; DELETE FROM workspace_annotations;";
            command.ExecuteNonQuery();

            command.CommandText = """
                INSERT INTO workspaces (workspace_id, git_root, solution_path)
                VALUES ('w-other', '/other', '/other/Other.slnx');

                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, status, database_schema_version)
                VALUES ('s-other', 'w-other', '2026-01-01T00:00:00Z', 'complete', 60);
                """;
            command.ExecuteNonQuery();

            void InsertAnnotation(long id, string snapshotId, string symbolId, string kind, string value, string? path)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO annotations (annotation_id, snapshot_id, symbol_id, kind, value, document_path)
                    VALUES (@id, @snapshot, @symbol, @kind, @value, @path);
                    """;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@snapshot", snapshotId);
                insert.Parameters.AddWithValue("@symbol", symbolId);
                insert.Parameters.AddWithValue("@kind", kind);
                insert.Parameters.AddWithValue("@value", value);
                insert.Parameters.AddWithValue("@path", (object?)path ?? DBNull.Value);
                insert.ExecuteNonQuery();
            }

            InsertAnnotation(1, snapshot, symbols["Foo"], "todo", "e1", DocA);
            InsertAnnotation(2, snapshot, symbols["Bar"], "note", "e2", DocA);
            InsertAnnotation(3, snapshot, symbols["Foo"], "note", "e3", DocA);
            InsertAnnotation(4, snapshot, symbols["Other"], "note", "e4", DocB);
            InsertAnnotation(5, snapshot, symbols["Foo"], "todo", "e5", DocB);
            InsertAnnotation(6, snapshot, symbols["Bar"], "note", "e6", DocB);
            InsertAnnotation(7, snapshot, symbols["Bar"], "note", "e7", DocA);
            InsertAnnotation(8, "s-other", symbols["Foo"], "note", "other-snapshot", DocA);

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM annotations WHERE annotation_id IN (3, 6);";
                delete.ExecuteNonQuery();
            }

            void InsertWorkspace(long id, string workspace, string symbolId, string kind, string value)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO workspace_annotations (annotation_id, workspace_id, symbol_id, kind, value)
                    VALUES (@id, @workspace, @symbol, @kind, @value);
                    """;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@workspace", workspace);
                insert.Parameters.AddWithValue("@symbol", symbolId);
                insert.Parameters.AddWithValue("@kind", kind);
                insert.Parameters.AddWithValue("@value", value);
                insert.ExecuteNonQuery();
            }

            InsertWorkspace(1, workspaceId, symbols["Foo"], "note", "w1");
            InsertWorkspace(2, workspaceId, symbols["Bar"], "note", "w2");
            InsertWorkspace(3, workspaceId, symbols["Foo"], "todo", "w3");
            InsertWorkspace(4, workspaceId, symbols["Other"], "note", "w4");
            InsertWorkspace(5, workspaceId, "M:Absent|Asm", "note", "w5");
            InsertWorkspace(6, workspaceId, symbols["Bar"], "note", "w6");
            InsertWorkspace(7, workspaceId, symbols["Foo"], "note", "w7");
            InsertWorkspace(8, "w-other", symbols["Foo"], "note", "other-workspace");

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM workspace_annotations WHERE workspace_id = @w AND annotation_id = 3;";
                delete.Parameters.AddWithValue("@w", workspaceId);
                delete.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        return new Seeded(snapshot, workspaceId, symbols);
    }

    private static long[] ExpectedFor(string? symbol, string? document, string? kind,
        IReadOnlyDictionary<string, string>? symbols = null)
    {
        IEnumerable<ExpectedRow> rows = AllRows;
        if (symbol != null)
        {
            var key = symbols == null ? symbol : symbols.Single(pair => pair.Value == symbol).Key;
            rows = rows.Where(row => row.SymbolKey == key);
        }
        if (document != null)
            rows = rows.Where(row =>
                row.DocumentPath == document ||
                (DeclaredByDocument.TryGetValue(document, out var declared) && declared.Contains(row.SymbolKey)));
        if (kind != null)
            rows = rows.Where(row => row.Kind == kind);
        return [.. rows.Select(row => row.Id)];
    }

    private static List<AnnotationRecord> CollectPages(
        SqliteIndexStore store, string snapshot, string? symbol, string? document, string? kind, int limit,
        IReadOnlyDictionary<string, string> symbols)
    {
        var result = new List<AnnotationRecord>();
        AnnotationCursor? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var page = store.GetAnnotationsPage(snapshot, symbol, document, kind, limit, cursor);
            var expected = ExpectedFor(symbol, document, kind, symbols);
            Assert.Equal(expected.Length, page.TotalCount);
            result.AddRange(page.Items);
            if (page.NextCursor == null)
                break;
            Assert.True(seenCursors.Add(page.NextCursor));
            cursor = AnnotationCursor.TryDecode(page.NextCursor);
            Assert.NotNull(cursor);
        }
        return result;
    }

    [Fact]
    public async Task OddEvenPages_ReturnEveryVisibleRowOnce()
    {
        var seeded = await SeedCustomAsync();
        using var store = OpenStore(DbPath);
        var expected = AllRows.Select(row => row.Id).ToArray();
        Assert.Equal(expected, ExpectedFor(null, null, null));

        for (var limit = 1; limit <= 12; limit++)
        {
            var all = CollectPages(store, seeded.SnapshotId, null, null, null, limit, seeded.Symbols);
            Assert.Equal(expected, all.Select(row => row.AnnotationId).ToArray());
            Assert.Equal(AllRows.Select(row => row.Value).ToArray(), all.Select(row => row.Value).ToArray());
            Assert.Equal(all.Count, all.Select(row => row.AnnotationId).Distinct().Count());
            var pageCount = (expected.Length + limit - 1) / limit;
            AnnotationCursor? cursor = null;
            for (var index = 0; index < pageCount; index++)
            {
                var page = store.GetAnnotationsPage(seeded.SnapshotId, null, null, null, limit, cursor);
                var slice = expected.Skip(index * limit).Take(limit).ToArray();
                Assert.Equal(slice, page.Items.Select(row => row.AnnotationId).ToArray());
                if (index == pageCount - 1)
                    Assert.Null(page.NextCursor);
                else
                {
                    Assert.NotNull(page.NextCursor);
                    cursor = AnnotationCursor.TryDecode(page.NextCursor);
                }
            }
        }
    }

    [Fact]
    public async Task CursorBoundaries_CoverZeroNegativeMaximumAndEmptyEnd()
    {
        var seeded = await SeedCustomAsync();
        using var store = OpenStore(DbPath);
        var fingerprint = AnnotationCursor.ComputeFingerprint(null, null, null);
        var expected = AllRows.Select(row => row.Id).ToArray();

        AnnotationPage Page(long cursorId, int limit = 100) =>
            store.GetAnnotationsPage(seeded.SnapshotId, null, null, null, limit,
                new AnnotationCursor(seeded.SnapshotId, fingerprint, cursorId));

        Assert.Equal(expected, Page(0).Items.Select(row => row.AnnotationId).ToArray());
        Assert.Equal(expected, Page(-1).Items.Select(row => row.AnnotationId).ToArray());
        Assert.Equal(expected, Page(-100).Items.Select(row => row.AnnotationId).ToArray());
        Assert.Equal(expected, Page(long.MinValue).Items.Select(row => row.AnnotationId).ToArray());
        Assert.Empty(Page(long.MaxValue).Items);
        Assert.Empty(Page(long.MaxValue - 1).Items);
        Assert.Equal(expected.Length, Page(long.MaxValue).TotalCount);
        Assert.Empty(Page(14).Items);
        Assert.Equal([14L], Page(13).Items.Select(row => row.AnnotationId).ToArray());
        Assert.Equal([7L, 8L, 10L, 11L, 13L, 14L], Page(4).Items.Select(row => row.AnnotationId).ToArray());

        var lastPage = Page(13, 1);
        Assert.Single(lastPage.Items);
        Assert.Null(lastPage.NextCursor);
        var beforeLast = Page(10, 3);
        Assert.Equal([11L, 13L, 14L], beforeLast.Items.Select(row => row.AnnotationId).ToArray());
        Assert.Null(beforeLast.NextCursor);
        var middle = Page(10, 2);
        Assert.Equal([11L, 13L], middle.Items.Select(row => row.AnnotationId).ToArray());
        Assert.NotNull(middle.NextCursor);
    }

    [Fact]
    public async Task AllFilterCombinations_KeepOrderTotalsAndBounds()
    {
        var seeded = await SeedCustomAsync();
        using var store = OpenStore(DbPath);
        var symbolChoices = new string?[] { null, seeded.Symbols["Foo"], seeded.Symbols["Bar"], seeded.Symbols["Other"] };
        var documentChoices = new string?[] { null, DocA, DocB };
        var kindChoices = new string?[] { null, "note", "todo" };
        var checkedCount = 0;
        foreach (var symbol in symbolChoices)
        foreach (var document in documentChoices)
        foreach (var kind in kindChoices)
        {
            var symbolKey = symbol switch
            {
                null => null,
                _ => seeded.Symbols.Single(pair => pair.Value == symbol).Key
            };
            var expected = ExpectedFor(symbolKey, document, kind);
            var rows = CollectPages(store, seeded.SnapshotId, symbol, document, kind, 2, seeded.Symbols);
            Assert.Equal(expected, rows.Select(row => row.AnnotationId).ToArray());
            Assert.Equal(rows.Count, rows.Select(row => row.AnnotationId).Distinct().Count());
            checkedCount++;
        }
        Assert.Equal(36, checkedCount);
    }

    [Fact]
    public async Task StaleFingerprintAndSnapshotFailures_AreRejected()
    {
        var seeded = await SeedCustomAsync();
        using var store = OpenStore(DbPath);
        var fingerprint = AnnotationCursor.ComputeFingerprint(null, null, null);

        var wrongSnapshot = Assert.Throws<ArgumentException>(() => store.GetAnnotationsPage(
            seeded.SnapshotId, null, null, null, 10,
            new AnnotationCursor("other-snapshot", fingerprint, 1)));
        Assert.Contains("Cursor was issued for snapshot 'other-snapshot'", wrongSnapshot.Message, StringComparison.Ordinal);

        var wrongFingerprint = Assert.Throws<ArgumentException>(() => store.GetAnnotationsPage(
            seeded.SnapshotId, null, null, null, 10,
            new AnnotationCursor(seeded.SnapshotId, "wrong-fingerprint", 1)));
        Assert.Contains("Cursor does not match", wrongFingerprint.Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => store.GetAnnotationsPage("", null, null, null, 10, null));
        Assert.Throws<ArgumentException>(() => store.GetAnnotationsPage(seeded.SnapshotId, null, null, null, 0, null));
        Assert.Throws<ArgumentException>(() => store.GetAnnotationsPage(seeded.SnapshotId, null, null, null, -1, null));
    }

    [Fact]
    public async Task CliAndMcp_ReturnTheSameInterleavedPages()
    {
        var seeded = await SeedCustomAsync();
        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(seeded.SnapshotId);
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
        var tool = new AnnotationsTool(session);

        var expected = AllRows.Select(row => row.Id).ToArray();
        var cliCollected = new List<long>();
        var mcpCollected = new List<long>();
        string? cliCursor = null;
        string? mcpCursor = null;
        for (var pageIndex = 0; pageIndex < 4; pageIndex++)
        {
            var args = new List<string>
            {
                $"--snapshot={seeded.SnapshotId}",
                "--output=json",
                "--limit=3",
                $"--output-dir={TestDir}"
            };
            if (cliCursor != null)
                args.Add($"--cursor={cliCursor}");
            var cli = CapturingOutputSink.Capture(sink => AnnotationHandler.RunGetAnnotations([.. args], sink));
            Assert.Null(cli.Failure);
            using var cliDoc = JsonDocument.Parse(cli.Stdout);
            foreach (var item in cliDoc.RootElement.GetProperty("annotations").EnumerateArray())
                cliCollected.Add(item.GetProperty("annotation_id").GetInt64());
            Assert.Equal(AllRows.Length, cliDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
            cliCursor = cliDoc.RootElement.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : cliDoc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();

            var mcpJson = McpToolText.Of(tool.LurpGetAnnotations(limit: 3, cursor: mcpCursor, snapshot_id: seeded.SnapshotId));
            using var mcpDoc = JsonDocument.Parse(mcpJson);
            foreach (var item in mcpDoc.RootElement.GetProperty("annotations").EnumerateArray())
                mcpCollected.Add(item.GetProperty("annotation_id").GetInt64());
            Assert.Equal(AllRows.Length, mcpDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
            mcpCursor = mcpDoc.RootElement.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : mcpDoc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();

            Assert.Equal(cliCursor == null, mcpCursor == null);
            if (pageIndex == 3)
            {
                Assert.Null(cliCursor);
                Assert.Null(mcpCursor);
            }
            else
            {
                Assert.NotNull(cliCursor);
                Assert.NotNull(mcpCursor);
            }
        }
        Assert.Equal(expected, cliCollected.ToArray());
        Assert.Equal(expected, mcpCollected.ToArray());
    }

    [Fact]
    public void StorageStatementCount_IsOneTotalAndOnePageOnShortAndLongSequences()
    {
        var shortPath = Path.Combine(TestDir, "short-annotations.db");
        var longPath = Path.Combine(TestDir, "long-annotations.db");
        var shortStatements = MeasurePageStatements(shortPath, 3);
        var longStatements = MeasurePageStatements(longPath, 1025);

        Assert.Equal(2, shortStatements.Count);
        Assert.Equal(2, longStatements.Count);
        Assert.Equal(1, shortStatements.Count(sql => sql.Contains("SELECT COUNT(*)", StringComparison.Ordinal)));
        Assert.Equal(1, longStatements.Count(sql => sql.Contains("SELECT COUNT(*)", StringComparison.Ordinal)));
        Assert.Equal(1, shortStatements.Count(sql => sql.Contains("LIMIT", StringComparison.Ordinal)));
        Assert.Equal(1, longStatements.Count(sql => sql.Contains("LIMIT", StringComparison.Ordinal)));
    }

    private static List<string> MeasurePageStatements(string path, int count)
    {
        Storage60PlanTests.CreateSeededDatabase(path, 61);
        using (var connection = TestDatabase.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DELETE FROM annotations;
                DELETE FROM workspace_annotations;
                WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < @count)
                INSERT INTO annotations (annotation_id, snapshot_id, symbol_id, kind, value, document_path)
                SELECT x, 's1', 'sym-1', 'kind', 'value-' || x, 'src/doc.cs' FROM n;
                """;
            command.Parameters.AddWithValue("@count", count);
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        using var store = new SqliteIndexStore(path);
        store.Open();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        var page = store.GetAnnotationsPage("s1", null, null, null, 25, null);
        Assert.Equal(count, page.TotalCount);
        Assert.Equal(Math.Min(count, 25), page.Items.Count);
        return [.. trace.Statements];
    }
}
