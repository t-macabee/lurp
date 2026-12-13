using System.Text;
using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class DeclarationSnapshotLinkTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-decl-link-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        return store;
    }

    private static SnapshotRow MakeSnapshot(string id, DocumentVersion doc, DateTime createdAtUtc)
    {
        return new SnapshotRow
        {
            SnapshotId = id,
            WorkspaceId = "ws-decl-link",
            GitRoot = "/repo",
            SolutionPath = "/repo/Test.slnx",
            SdkVersion = "10.0.100",
            CompilerVersion = "4.0",
            CreatedAtUtc = createdAtUtc,
            DatabaseSchemaVersion = MigrationRunner.LatestVersion,
            OutputSchemaVersion = VersionConstants.OutputSchemaVersion,
            ExtractorVersion = VersionConstants.ExtractorVersion,
            ToolVersion = VersionConstants.ToolVersion,
            Documents = [doc],
            Projects = [],
            SkippedAdapters = []
        };
    }

    private static SymbolDeclaration MakeDeclaration(string docCommentId, string fqn, string documentVersionId, int fullStart, int fullEnd)
    {
        return new SymbolDeclaration
        {
            SymbolId = new SymbolId(docCommentId, "Asm", fqn),
            Kind = IndexedSymbolKind.Type,
            DocumentVersionId = documentVersionId,
            FullSpan = new DeclarationSpan(fullStart, fullEnd),
            SignatureSpan = new DeclarationSpan(fullStart, fullEnd),
            BodySpan = new DeclarationSpan(fullStart, fullEnd),
            NameSpan = new DeclarationSpan(fullStart, fullStart + 1),
            TargetFramework = "net10.0"
        };
    }

    private static SymbolDeclaration MakeDeclaration(
        string docCommentId, string fqn, string documentVersionId,
        int? fullStart, int? fullEnd, int? signatureStart, int? signatureEnd,
        bool isPartial, bool isGenerated, string? generatorIdentity)
    {
        return new SymbolDeclaration
        {
            SymbolId = new SymbolId(docCommentId, "Asm", fqn),
            Kind = IndexedSymbolKind.Type,
            DocumentVersionId = documentVersionId,
            FullSpan = new DeclarationSpan(fullStart, fullEnd),
            SignatureSpan = new DeclarationSpan(signatureStart, signatureEnd),
            BodySpan = new DeclarationSpan(fullStart, fullEnd),
            NameSpan = new DeclarationSpan(signatureStart, signatureStart is null ? null : signatureStart + 1),
            IsPartial = isPartial,
            IsGenerated = isGenerated,
            GeneratorIdentity = generatorIdentity,
            TargetFramework = "net10.0"
        };
    }

    private static List<object?[]> ReadRows(string dbPath, string sql)
    {
        using var conn = TestDatabase.OpenReadOnly(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var rows = new List<object?[]>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    private static void ExecuteSql(string dbPath, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static DocumentVersion MakeDocument(string docId, string relativePath, string contentText)
    {
        var bytes = Encoding.UTF8.GetBytes(contentText);
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < bytes.Length - 1; i++)
        {
            if (bytes[i] == (byte)'\n')
                lineStarts.Add(i + 1);
        }
        return new DocumentVersion(bytes)
        {
            DocumentId = docId,
            FilePath = relativePath,
            ContentHash = "h1",
            Encoding = "utf-8",
            LineStarts = JsonSerializer.Serialize(lineStarts)
        };
    }

    [Fact]
    public void DeleteSnapshotData_RemovesTheDeclarationsThatNoSnapshotLinks()
    {
        using var store = OpenStore();
        var doc = MakeDocument("doc1", "src/N.cs", "namespace N;\npublic class A {}\npublic class B {}\n");
        const string dv1 = "doc1:h1";

        store.SaveSnapshot(MakeSnapshot("s1", doc, DateTime.UtcNow.AddMinutes(-2)));
        store.MarkSnapshotComplete("s1");
        store.SaveSnapshot(MakeSnapshot("s2", doc, DateTime.UtcNow.AddMinutes(-1)));
        store.MarkSnapshotComplete("s2");

        var a = MakeDeclaration("T:N.A", "global::N.A", dv1, 13, 30);
        var b = MakeDeclaration("T:N.B", "global::N.B", dv1, 31, 48);
        store.SaveDeclarations("s1", [a, b]);
        store.SaveDeclarations("s2", [a]);

        store.DeleteSnapshotData("s1");

        using var conn = TestDatabase.OpenReadOnly(_dbPath);
        using var declCmd = conn.CreateCommand();
        declCmd.CommandText = "SELECT symbol_id FROM declarations ORDER BY symbol_id;";
        var declSymbols = new List<string>();
        using (var r = declCmd.ExecuteReader())
        {
            while (r.Read())
                declSymbols.Add(r.GetString(0));
        }
        Assert.Equal([a.SymbolId.Value], declSymbols);

        using var symCmd = conn.CreateCommand();
        symCmd.CommandText = "SELECT symbol_id FROM symbols ORDER BY symbol_id;";
        var symbols = new List<string>();
        using (var r = symCmd.ExecuteReader())
        {
            while (r.Read())
                symbols.Add(r.GetString(0));
        }
        Assert.Equal([a.SymbolId.Value], symbols);
    }

    [Fact]
    public void Readers_ShowOnlyTheLinkedDeclarations()
    {
        using var store = OpenStore();
        // Line 1: "namespace N;\n" (13 bytes, offset 0..12)
        // Line 2 starts at byte offset 13, which lies inside both [12, 30) and [10, 40).
        var doc = MakeDocument("doc1", "src/N.cs", "namespace N;\npublic class B { public void A() {} }\n");
        const string dv1 = "doc1:h1";

        store.SaveSnapshot(MakeSnapshot("s1", doc, DateTime.UtcNow.AddMinutes(-2)));
        store.MarkSnapshotComplete("s1");
        store.SaveSnapshot(MakeSnapshot("s2", doc, DateTime.UtcNow.AddMinutes(-1)));
        store.MarkSnapshotComplete("s2");

        // Make 'a' the smaller span (12..30, length 18) vs 'b' (10..40, length 30) so that without
        // snapshot_declarations filtering, NavigateToLocation picks 'a' by span length tie-break.
        var a = MakeDeclaration("T:N.A", "global::N.A", dv1, 12, 30);
        var b = MakeDeclaration("T:N.B", "global::N.B", dv1, 10, 40);
        store.SaveDeclarations("s1", [a]);
        store.SaveDeclarations("s2", [b]);

        var nav = store.NavigateToLocation("src/N.cs", 2, "s2");
        Assert.NotNull(nav);
        Assert.Equal(b.SymbolId.Value, nav.SymbolId);

        var ids = store.GetSymbolIdsByDocumentVersionIds("s2", [dv1]);
        Assert.Equal([b.SymbolId.Value], ids);

        var locs = store.GetDeclarationLocations(b.SymbolId.Value, "s2");
        Assert.Single(locs);

        var info = Assert.Single(store.FindSymbols(SymbolKey.Fqn, "global::N.B", "s2"));
        Assert.Equal(1, info.DeclarationCount);
    }

    [Fact]
    public void SaveDeclarations_SameNullSpanKeyTwiceInAOnceInB_OneDeclarationOneLinkPerSnapshotWithRefreshedPayload()
    {
        using var store = OpenStore();
        var doc = MakeDocument("doc1", "src/N.cs", "namespace N;\npublic class A {}\npublic class B {}\n");
        const string dv1 = "doc1:h1";

        store.SaveSnapshot(MakeSnapshot("s1", doc, DateTime.UtcNow.AddMinutes(-2)));
        store.MarkSnapshotComplete("s1");
        store.SaveSnapshot(MakeSnapshot("s2", doc, DateTime.UtcNow.AddMinutes(-1)));
        store.MarkSnapshotComplete("s2");

        var first = MakeDeclaration("T:N.A", "global::N.A", dv1, null, null, 10, 20, false, false, null);
        var refreshed = MakeDeclaration("T:N.A", "global::N.A", dv1, null, null, 11, 21, true, true, "gen-2");
        var otherSpan = MakeDeclaration("T:N.A", "global::N.A", dv1, 5, 9, 6, 8, false, false, null);
        var onlyInA = MakeDeclaration("T:N.B", "global::N.B", dv1, 31, 48, 31, 48, false, false, null);

        store.SaveDeclarations("s1", [first, onlyInA]);
        store.SaveDeclarations("s1", [refreshed]);
        store.SaveDeclarations("s2", [refreshed, otherSpan]);

        var declarations = ReadRows(_dbPath,
            "SELECT declaration_id, symbol_id, full_start, full_end, signature_start, signature_end, is_partial, is_generated, generator_identity FROM declarations ORDER BY declaration_id;");
        Assert.Equal(3, declarations.Count);

        var nullSpan = declarations[0];
        Assert.Equal("T:N.A|Asm", nullSpan[1]);
        Assert.Equal(DBNull.Value, nullSpan[2]);
        Assert.Equal(DBNull.Value, nullSpan[3]);
        Assert.Equal(11L, nullSpan[4]);
        Assert.Equal(21L, nullSpan[5]);
        Assert.Equal(1L, nullSpan[6]);
        Assert.Equal(1L, nullSpan[7]);
        Assert.Equal("gen-2", nullSpan[8]);

        var onlyA = declarations[1];
        Assert.Equal("T:N.B|Asm", onlyA[1]);
        Assert.Equal(31L, onlyA[2]);

        var other = declarations[2];
        Assert.Equal("T:N.A|Asm", other[1]);
        Assert.Equal(5L, other[2]);
        Assert.Equal(9L, other[3]);
        Assert.Equal(6L, other[4]);

        var linksS1 = ReadRows(_dbPath,
            "SELECT declaration_id FROM snapshot_declarations WHERE snapshot_id = 's1' ORDER BY declaration_id;");
        Assert.Equal([nullSpan[0], onlyA[0]], linksS1.Select(row => row[0]).ToList());

        var linksS2 = ReadRows(_dbPath,
            "SELECT declaration_id FROM snapshot_declarations WHERE snapshot_id = 's2' ORDER BY declaration_id;");
        Assert.Equal([nullSpan[0], other[0]], linksS2.Select(row => row[0]).ToList());
    }

    [Fact]
    public void SaveDeclarations_FailingSecondDeclaration_RollsBackTheWholeBatch()
    {
        using var store = OpenStore();
        var doc = MakeDocument("doc1", "src/N.cs", "namespace N;\npublic class A {}\npublic class Boom {}\n");
        const string dv1 = "doc1:h1";

        store.SaveSnapshot(MakeSnapshot("s1", doc, DateTime.UtcNow.AddMinutes(-1)));
        store.MarkSnapshotComplete("s1");

        ExecuteSql(_dbPath, """
            CREATE TRIGGER fail_boom_declaration_insert
            BEFORE INSERT ON declarations
            WHEN NEW.symbol_id LIKE 'T:N.Boom%'
            BEGIN
              SELECT RAISE(ABORT, 'boom-declaration');
            END;
            """);

        var a = MakeDeclaration("T:N.A", "global::N.A", dv1, 13, 30);
        var boom = MakeDeclaration("T:N.Boom", "global::N.Boom", dv1, 31, 48);

        Assert.Throws<SqliteException>(() => store.SaveDeclarations("s1", [a, boom]));

        Assert.Empty(ReadRows(_dbPath, "SELECT declaration_id FROM declarations;"));
        Assert.Empty(ReadRows(_dbPath, "SELECT declaration_id FROM snapshot_declarations;"));
        Assert.Empty(ReadRows(_dbPath, "SELECT symbol_id FROM symbols;"));
        Assert.Empty(ReadRows(_dbPath, "SELECT symbol_id FROM snapshot_symbols;"));
    }

    [Fact]
    public void SaveDeclarations_InsertLink_UsesTheInsertedRowEvenWhenItsKeyColumnsChange()
    {
        using var store = OpenStore();
        var doc = MakeDocument("doc1", "src/N.cs", "namespace N;\npublic class A {}\n");
        const string dv1 = "doc1:h1";

        store.SaveSnapshot(MakeSnapshot("s1", doc, DateTime.UtcNow.AddMinutes(-1)));
        store.MarkSnapshotComplete("s1");

        ExecuteSql(_dbPath, """
            CREATE TRIGGER move_full_start_after_insert
            AFTER INSERT ON declarations
            BEGIN
              UPDATE declarations SET full_start = 999999 WHERE declaration_id = NEW.declaration_id;
            END;
            """);

        var a = MakeDeclaration("T:N.A", "global::N.A", dv1, 13, 30);
        store.SaveDeclarations("s1", [a]);

        var declarations = ReadRows(_dbPath, "SELECT declaration_id, full_start FROM declarations;");
        var declaration = Assert.Single(declarations);
        Assert.Equal(999999L, declaration[1]);

        var links = ReadRows(_dbPath, "SELECT declaration_id FROM snapshot_declarations WHERE snapshot_id = 's1';");
        Assert.Equal([declaration[0]], links.Select(row => row[0]).ToList());
    }

    [Fact]
    public void SaveDeclarations_ConflictLink_UsesTheUpdatedRowEvenWhenItsKeyColumnsChange()
    {
        using var store = OpenStore();
        var doc = MakeDocument("doc1", "src/N.cs", "namespace N;\npublic class A {}\n");
        const string dv1 = "doc1:h1";

        store.SaveSnapshot(MakeSnapshot("s1", doc, DateTime.UtcNow.AddMinutes(-2)));
        store.MarkSnapshotComplete("s1");
        store.SaveSnapshot(MakeSnapshot("s2", doc, DateTime.UtcNow.AddMinutes(-1)));
        store.MarkSnapshotComplete("s2");

        var first = MakeDeclaration("T:N.A", "global::N.A", dv1, null, null, 10, 20, false, false, null);
        store.SaveDeclarations("s1", [first]);

        ExecuteSql(_dbPath, """
            CREATE TRIGGER move_full_start_after_update
            AFTER UPDATE ON declarations
            BEGIN
              UPDATE declarations SET full_start = 777777 WHERE declaration_id = NEW.declaration_id;
            END;
            """);

        var refreshed = MakeDeclaration("T:N.A", "global::N.A", dv1, null, null, 11, 21, true, false, null);
        store.SaveDeclarations("s2", [refreshed]);

        var declarations = ReadRows(_dbPath, "SELECT declaration_id, full_start, signature_start FROM declarations;");
        var declaration = Assert.Single(declarations);
        Assert.Equal(777777L, declaration[1]);
        Assert.Equal(11L, declaration[2]);

        var linksS2 = ReadRows(_dbPath, "SELECT declaration_id FROM snapshot_declarations WHERE snapshot_id = 's2';");
        Assert.Equal([declaration[0]], linksS2.Select(row => row[0]).ToList());

        var linksS1 = ReadRows(_dbPath, "SELECT declaration_id FROM snapshot_declarations WHERE snapshot_id = 's1';");
        Assert.Equal([declaration[0]], linksS1.Select(row => row[0]).ToList());
    }
}
