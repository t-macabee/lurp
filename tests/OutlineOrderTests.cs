using System.Globalization;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class OutlineOrderTests : IntegrationTestBase
{
    private const string SnapshotId = "outline-snapshot";
    private const string SharedPath = "src/Shared/Shared.cs";
    private const string EmptyPath = "src/Shared/Empty.cs";
    private const string NoLinesPath = "src/Shared/NoLines.cs";
    private const string NoLinesSnapshot = "outline-nolines";
    private const string ModelsPath = "src/OutlineSurface/Models.cs";

    private sealed record ExpectedOutline(
        string SymbolId,
        string Kind,
        string? Fqn,
        int StartLine,
        int EndLine,
        int? SignatureStartLine,
        int? NameStartLine,
        bool IsPartial,
        bool IsGenerated,
        int FullStart,
        int FullEnd);

    private sealed record SeedRow(
        string SymbolId,
        string Assembly,
        string DocCommentId,
        string Kind,
        string Fqn,
        int FullStart,
        int FullEnd,
        int SignatureStart,
        int NameStart,
        bool IsPartial,
        bool IsGenerated,
        bool IsImplicit);

    private static readonly SeedRow[] Rows =
    [
        new("sym-a-other", "Other", "T:C.One", "Method", "global::C.OneOther", 10, 20, 10, 11, false, false, false),
        new("sym-z-owner", "ZOwner", "T:C.One", "Method", "global::C.OneOwner", 10, 20, 10, 11, false, false, false),
        new("sym-b-owner", "BOwner", "T:C.Two", "Method", "global::C.TwoB", 30, 40, 30, 31, false, false, false),
        new("sym-a-owner", "AOwner", "T:C.Two", "Method", "global::C.TwoA", 30, 40, 30, 31, false, false, false),
        new("sym-same", "AOwner", "T:C.Same", "Method", "global::C.Same", 50, 60, 50, 51, false, false, false),
        new("sym-same", "AOwner", "T:C.Same", "Method", "global::C.Same", 50, 70, 50, 51, false, false, false),
        new("sym-partial", "AOwner", "M:C.Partial", "Method", "global::C.Partial", 80, 90, 80, 81, true, false, false),
        new("sym-generated", "AOwner", "M:C.Generated", "Method", "global::C.Generated", 100, 110, 100, 101, false, true, false),
        new("sym-implicit", "AOwner", "M:C.Implicit", "Method", "global::C.Implicit", 120, 130, 120, 121, false, false, true)
    ];

    private static readonly ExpectedOutline[] VisibleWithoutGenerated =
    [
        new("sym-z-owner", "Method", "global::C.OneOwner", 1, 1, 1, 1, false, false, 10, 20),
        new("sym-a-owner", "Method", "global::C.TwoA", 1, 1, 1, 1, false, false, 30, 40),
        new("sym-same", "Method", "global::C.Same", 1, 1, 1, 1, false, false, 50, 60),
        new("sym-same", "Method", "global::C.Same", 1, 1, 1, 1, false, false, 50, 70),
        new("sym-partial", "Method", "global::C.Partial", 1, 1, 1, 1, true, false, 80, 90)
    ];

    private static readonly ExpectedOutline[] VisibleWithGenerated =
    [
        .. VisibleWithoutGenerated,
        new("sym-generated", "Method", "global::C.Generated", 2, 2, 2, 2, false, true, 100, 110)
    ];

    private static void SeedOutlineFixture(string path, bool reverse)
    {
        Storage60PlanTests.CreateSeededDatabase(path, 61);
        using var connection = TestDatabase.Open(path);
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO snapshots (snapshot_id, workspace_id, built_at_utc, selected_at_utc, status, database_schema_version)
                VALUES ('outline-snapshot', 'w', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 'complete', 61);

                INSERT INTO projects (snapshot_id, name, target_framework, assembly_name, project_path)
                VALUES ('outline-snapshot', 'AOwner', 'net10.0', 'AOwner', 'src/Shared/AOwner.csproj'),
                       ('outline-snapshot', 'BOwner', 'net10.0', 'BOwner', 'src/Shared/BOwner.csproj'),
                       ('outline-snapshot', 'ZOwner', 'net10.0', 'ZOwner', 'src/Shared/ZOwner.csproj');

                INSERT INTO documents (document_id, relative_path)
                VALUES ('doc-shared', 'src/Shared/Shared.cs'),
                       ('doc-empty', 'src/Shared/Empty.cs'),
                       ('doc-nolines', 'src/Shared/NoLines.cs');

                INSERT INTO document_versions
                    (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                VALUES ('ver-shared', 'doc-shared', 'h-shared', CAST('shared body' AS BLOB), 'utf-8', 11,
                        '[0,100,200,300,400,500,600,700]', 0, 'source'),
                       ('ver-empty', 'doc-empty', 'h-empty', CAST('' AS BLOB), 'utf-8', 0, '[0]', 0, 'source'),
                       ('ver-nolines', 'doc-nolines', 'h-nolines', CAST('abcdef' AS BLOB), 'utf-8', 6, NULL, 0, 'source');

                INSERT INTO snapshot_documents (snapshot_id, document_version_id)
                VALUES ('outline-snapshot', 'ver-shared'),
                       ('outline-snapshot', 'ver-empty'),
                       ('outline-snapshot', 'ver-nolines');
                """;
            command.ExecuteNonQuery();
        }

        var ordered = reverse ? Rows.Reverse().ToArray() : Rows;
        var insertedSymbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ordered)
        {
            if (insertedSymbols.Add(row.SymbolId))
            {
                using var symbol = connection.CreateCommand();
                symbol.Transaction = transaction;
                symbol.CommandText = """
                    INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                    VALUES (@symbolId, @docCommentId, @assembly, @kind);
                    INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                    VALUES ('outline-snapshot', @symbolId, @fqn, @fqn, @metadata);
                    """;
                symbol.Parameters.AddWithValue("@symbolId", row.SymbolId);
                symbol.Parameters.AddWithValue("@docCommentId", row.DocCommentId);
                symbol.Parameters.AddWithValue("@assembly", row.Assembly);
                symbol.Parameters.AddWithValue("@kind", row.Kind);
                symbol.Parameters.AddWithValue("@fqn", row.Fqn);
                symbol.Parameters.AddWithValue("@metadata", row.IsImplicit ? """{"is_implicitly_declared":true}""" : DBNull.Value);
                symbol.ExecuteNonQuery();
            }

            using (var declaration = connection.CreateCommand())
            {
                declaration.Transaction = transaction;
                declaration.CommandText = """
                    INSERT INTO declarations
                        (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end,
                         name_start, name_end, is_partial, is_generated)
                    VALUES (@symbolId, 'ver-shared', @fullStart, @fullEnd, @fullStart, @fullEnd,
                            @nameStart, @nameEnd, @isPartial, @isGenerated)
                    RETURNING declaration_id;
                    """;
                declaration.Parameters.AddWithValue("@symbolId", row.SymbolId);
                declaration.Parameters.AddWithValue("@fullStart", row.FullStart);
                declaration.Parameters.AddWithValue("@fullEnd", row.FullEnd);
                declaration.Parameters.AddWithValue("@nameStart", row.NameStart);
                declaration.Parameters.AddWithValue("@nameEnd", row.NameStart + 1);
                declaration.Parameters.AddWithValue("@isPartial", row.IsPartial ? 1 : 0);
                declaration.Parameters.AddWithValue("@isGenerated", row.IsGenerated ? 1 : 0);
                var declarationId = Convert.ToInt64(declaration.ExecuteScalar(), CultureInfo.InvariantCulture);
                using var link = connection.CreateCommand();
                link.Transaction = transaction;
                link.CommandText = "INSERT INTO snapshot_declarations (snapshot_id, declaration_id) VALUES ('outline-snapshot', @id);";
                link.Parameters.AddWithValue("@id", declarationId);
                link.ExecuteNonQuery();
            }
        }

        using (var noLinesSymbol = connection.CreateCommand())
        {
            noLinesSymbol.Transaction = transaction;
            noLinesSymbol.CommandText = """
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES ('sym-nolines', 'M:C.NoLines', 'AOwner', 'Method');
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                VALUES ('outline-snapshot', 'sym-nolines', 'global::C.NoLines', 'global::C.NoLines', NULL);
                """;
            noLinesSymbol.ExecuteNonQuery();
        }

        using (var noLinesDeclaration = connection.CreateCommand())
        {
            noLinesDeclaration.Transaction = transaction;
            noLinesDeclaration.CommandText = """
                INSERT INTO declarations
                    (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end,
                     name_start, name_end, is_partial, is_generated)
                VALUES ('sym-nolines', 'ver-nolines', 1, 2, 1, 2, 1, 2, 0, 0)
                RETURNING declaration_id;
                """;
            var declarationId = Convert.ToInt64(noLinesDeclaration.ExecuteScalar(), CultureInfo.InvariantCulture);
            using var link = connection.CreateCommand();
            link.Transaction = transaction;
            link.CommandText = "INSERT INTO snapshot_declarations (snapshot_id, declaration_id) VALUES ('outline-snapshot', @id);";
            link.Parameters.AddWithValue("@id", declarationId);
            link.ExecuteNonQuery();
        }

        transaction.Commit();
        SqliteConnection.ClearAllPools();
    }

    private static List<(DeclarationOutlineEntry Entry, string? NextCursor, int TotalCount)> CollectPages(
        SqliteIndexStore store, string relativePath, bool includeGenerated, int limit, out int totalCount)
    {
        var pages = new List<(DeclarationOutlineEntry, string?, int)>();
        OutlineCursor? cursor = null;
        totalCount = -1;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var page = store.GetDeclarationsOutline(relativePath, SnapshotId, includeGenerated, limit, cursor);
            Assert.NotNull(page);
            if (totalCount < 0)
                totalCount = page!.TotalCount;
            else
                Assert.Equal(totalCount, page!.TotalCount);
            pages.AddRange(page!.Items.Select(item => (item, page.NextCursor, page.TotalCount)));
            if (page.NextCursor == null)
                break;
            Assert.True(seenCursors.Add(page.NextCursor));
            cursor = OutlineCursor.TryDecode(page.NextCursor);
            Assert.NotNull(cursor);
        }
        return pages;
    }

    private static void AssertEntriesMatch(
        List<(DeclarationOutlineEntry Entry, string? NextCursor, int TotalCount)> pages,
        ExpectedOutline[] expected, string relativePath, bool includeGenerated, int limit)
    {
        Assert.Equal(expected.Length, pages.Count);
        for (var index = 0; index < expected.Length; index++)
        {
            var actual = pages[index].Entry;
            var want = expected[index];
            Assert.Equal(want.SymbolId, actual.SymbolId);
            Assert.Equal(want.Kind, actual.Kind);
            Assert.Equal(want.Fqn, actual.FullyQualifiedName);
            Assert.Equal(want.StartLine, actual.StartLine);
            Assert.Equal(want.EndLine, actual.EndLine);
            Assert.Equal(want.SignatureStartLine, actual.SignatureStartLine);
            Assert.Equal(want.NameStartLine, actual.NameStartLine);
            Assert.Equal(want.IsPartial, actual.IsPartial);
            Assert.Equal(want.IsGenerated, actual.IsGenerated);
            Assert.Equal(want.FullStart, actual.FullStart);
            Assert.Equal(expected.Length, pages[index].TotalCount);

            var isPageEnd = (index + 1) % limit == 0 || index == expected.Length - 1;
            if (!isPageEnd)
                continue;
            if (index == expected.Length - 1)
            {
                Assert.Null(pages[index].NextCursor);
                continue;
            }
            Assert.NotNull(pages[index].NextCursor);
            var decoded = Assert.IsType<OutlineCursor>(OutlineCursor.TryDecode(pages[index].NextCursor!));
            Assert.Equal(SnapshotId, decoded.SnapshotId);
            decoded.Validate(SnapshotId, OutlineCursor.ComputeFingerprint(relativePath, includeGenerated));
            Assert.Equal(want.FullStart, decoded.LastFullStart);
            Assert.Equal(want.SymbolId, decoded.LastSymbolId);
            Assert.Equal(want.FullEnd, decoded.LastFullEnd);
        }
    }

    [Fact]
    public void Pages_MatchHandDerivedOrderTotalsCursorsAndEdgeCases()
    {
        var path = Path.Combine(TestDir, "outline-order.db");
        SeedOutlineFixture(path, reverse: false);
        using var store = new SqliteIndexStore(path);
        store.Open();

        foreach (var includeGenerated in new[] { false, true })
        {
            var expected = includeGenerated ? VisibleWithGenerated : VisibleWithoutGenerated;
            foreach (var limit in new[] { 1, 2, 3, expected.Length, expected.Length + 3, 100 })
            {
                var pages = CollectPages(store, SharedPath, includeGenerated, limit, out var total);
                Assert.Equal(expected.Length, total);
                AssertEntriesMatch(pages, expected, SharedPath, includeGenerated, limit);
            }

            var last = expected[^1];
            var fingerprint = OutlineCursor.ComputeFingerprint(SharedPath, includeGenerated);
            var beyond = store.GetDeclarationsOutline(SharedPath, SnapshotId, includeGenerated, 2,
                OutlineCursor.TryDecode(new OutlineCursor(SnapshotId, fingerprint, last.FullStart, last.SymbolId, last.FullEnd).Encode()));
            Assert.NotNull(beyond);
            Assert.Empty(beyond!.Items);
            Assert.Equal(expected.Length, beyond.TotalCount);
            Assert.Null(beyond.NextCursor);

            var wrongSnapshot = Assert.Throws<ArgumentException>(() => store.GetDeclarationsOutline(
                SharedPath, "other-snapshot", includeGenerated, 10,
                OutlineCursor.TryDecode(new OutlineCursor(SnapshotId, fingerprint, last.FullStart, last.SymbolId, last.FullEnd).Encode())));
            Assert.Contains("Cursor was issued for snapshot", wrongSnapshot.Message, StringComparison.Ordinal);
            Assert.EndsWith("Omit cursor to start again on this snapshot.", wrongSnapshot.Message, StringComparison.Ordinal);

            var wrongFingerprint = Assert.Throws<ArgumentException>(() => store.GetDeclarationsOutline(
                SharedPath, SnapshotId, includeGenerated, 10,
                OutlineCursor.TryDecode(new OutlineCursor(SnapshotId, "wrong-fingerprint", last.FullStart, last.SymbolId, last.FullEnd).Encode())));
            Assert.Contains("Cursor does not match", wrongFingerprint.Message, StringComparison.Ordinal);
        }

        Assert.Null(store.GetDeclarationsOutline("src/Shared/Missing.cs", SnapshotId, false, 10, null));

        var empty = store.GetDeclarationsOutline(EmptyPath, SnapshotId, false, 10, null);
        Assert.NotNull(empty);
        Assert.Empty(empty!.Items);
        Assert.Equal(0, empty.TotalCount);
        Assert.Null(empty.NextCursor);

        var noLines = store.GetDeclarationsOutline(NoLinesPath, SnapshotId, false, 10, null);
        Assert.NotNull(noLines);
        var noLinesItem = Assert.Single(noLines!.Items);
        Assert.Equal("sym-nolines", noLinesItem.SymbolId);
        Assert.Equal(0, noLinesItem.StartLine);
        Assert.Equal(0, noLinesItem.EndLine);
        Assert.Null(noLinesItem.SignatureStartLine);
        Assert.Null(noLinesItem.NameStartLine);
        Assert.Equal(1, noLinesItem.FullStart);
        Assert.Equal(1, noLines.TotalCount);
        Assert.Null(noLines.NextCursor);
    }

    [Fact]
    public void ReversedInsertion_YieldsSameEntriesTotalsAndCursors()
    {
        var forwardPath = Path.Combine(TestDir, "forward.db");
        var reversePath = Path.Combine(TestDir, "reverse.db");
        SeedOutlineFixture(forwardPath, reverse: false);
        SeedOutlineFixture(reversePath, reverse: true);
        using var forward = new SqliteIndexStore(forwardPath);
        forward.Open();
        using var reverse = new SqliteIndexStore(reversePath);
        reverse.Open();

        var forwardPages = CollectPages(forward, SharedPath, false, 2, out var forwardTotal);
        var reversePages = CollectPages(reverse, SharedPath, false, 2, out var reverseTotal);
        Assert.Equal(forwardTotal, reverseTotal);
        Assert.Equal(forwardPages.Select(item => item.Entry), reversePages.Select(item => item.Entry));
        Assert.Equal(forwardPages.Select(item => item.NextCursor), reversePages.Select(item => item.NextCursor));
        AssertEntriesMatch(reversePages, VisibleWithoutGenerated, SharedPath, false, 2);
    }

    [Fact]
    public async Task CliMcpAndGetSourceFallback_MatchHandDerivedOutline()
    {
        CreateProject("OutlineSurface", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace OutlineSurface;
                public class Alpha
                {
                    public void One() { }
                    public void Two() { }
                }
                public class Beta
                {
                    public void Three() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        (string Fqn, string Kind, int StartLine, int EndLine)[] expected =
        [
            ("global::OutlineSurface.Alpha", "Type", 2, 6),
            ("global::OutlineSurface.Alpha.One", "Method", 4, 4),
            ("global::OutlineSurface.Alpha.Two", "Method", 5, 5),
            ("global::OutlineSurface.Beta", "Type", 7, 10),
            ("global::OutlineSurface.Beta.Three", "Method", 9, 9)
        ];
        var outputDir = Path.GetDirectoryName(DbPath)!;

        using (var store = OpenStore(DbPath))
        {
            var pages = new List<DeclarationOutlineEntry>();
            OutlineCursor? cursor = null;
            do
            {
                var page = store.GetDeclarationsOutline(ModelsPath, snapshot, false, 2, cursor)!;
                Assert.Equal(expected.Length, page.TotalCount);
                pages.AddRange(page.Items);
                cursor = page.NextCursor is { } token ? Assert.IsType<OutlineCursor>(OutlineCursor.TryDecode(token)) : null;
            } while (cursor != null);
            Assert.Equal(expected, pages.Select(item =>
                (item.FullyQualifiedName!, item.Kind, item.StartLine, item.EndLine)).ToArray());
        }

        var cliRows = new List<(string Fqn, string Kind, int StartLine, int EndLine)>();
        string? cliCursor = null;
        for (var pageIndex = 0; pageIndex < 3; pageIndex++)
        {
            var args = new List<string>
            {
                $"--output-dir={outputDir}",
                $"--document={ModelsPath}",
                "--limit=2",
                "--output=json"
            };
            if (cliCursor != null)
                args.Add($"--cursor={cliCursor}");
            var json = await CliModeRunner.RunAsync("outline", [.. args]);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(expected.Length, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
            foreach (var item in doc.RootElement.GetProperty("declarations").EnumerateArray())
            {
                cliRows.Add((
                    item.GetProperty("fully_qualified_name").GetString()!,
                    item.GetProperty("kind").GetString()!,
                    item.GetProperty("start_line").GetInt32(),
                    item.GetProperty("end_line").GetInt32()));
            }
            var next = doc.RootElement.GetProperty("page").GetProperty("next_cursor");
            cliCursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();
            Assert.Equal(pageIndex == 2, cliCursor == null);
        }
        Assert.Equal(expected, cliRows.ToArray());

        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshot);
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={outputDir}"]);
        var outlineTool = new OutlineTool(session);
        var mcpRows = new List<(string Fqn, string Kind, int StartLine, int EndLine)>();
        string? mcpCursor = null;
        for (var pageIndex = 0; pageIndex < 3; pageIndex++)
        {
            var json = McpToolText.Of(outlineTool.LurpOutline(document: ModelsPath, limit: 2, cursor: mcpCursor, snapshot_id: snapshot));
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(expected.Length, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
            foreach (var item in doc.RootElement.GetProperty("declarations").EnumerateArray())
            {
                mcpRows.Add((
                    item.GetProperty("fully_qualified_name").GetString()!,
                    item.GetProperty("kind").GetString()!,
                    item.GetProperty("start_line").GetInt32(),
                    item.GetProperty("end_line").GetInt32()));
            }
            var next = doc.RootElement.GetProperty("page").GetProperty("next_cursor");
            mcpCursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();
            Assert.Equal(pageIndex == 2, mcpCursor == null);
        }
        Assert.Equal(expected, mcpRows.ToArray());

        var getSource = new GetSourceTool(session);
        var sourceJson = McpToolText.Of(getSource.LurpGetSource(document: ModelsPath, outline: true, snapshot_id: snapshot));
        using var sourceDoc = JsonDocument.Parse(sourceJson);
        Assert.Equal(expected.Length, sourceDoc.RootElement.GetProperty("outline_page").GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, sourceDoc.RootElement.GetProperty("outline_page").GetProperty("next_cursor").ValueKind);
        var fallbackRows = sourceDoc.RootElement.GetProperty("outline").EnumerateArray()
            .Select(item => (
                item.GetProperty("fully_qualified_name").GetString()!,
                item.GetProperty("kind").GetString()!,
                item.GetProperty("start_line").GetInt32(),
                item.GetProperty("end_line").GetInt32()))
            .ToArray();
        Assert.Equal(expected, fallbackRows);

        using (var store = OpenStore(DbPath))
        {
            var fallback = store.GetDeclarationsOutline(ModelsPath, snapshot, false, OutlineHandler.DefaultLimit, null)!;
            Assert.Equal(fallbackRows, fallback.Items.Select(item =>
                (item.FullyQualifiedName!, item.Kind, item.StartLine, item.EndLine)).ToArray());
        }
    }
}
