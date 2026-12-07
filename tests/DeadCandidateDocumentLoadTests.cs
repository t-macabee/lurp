using Lurp.Storage;

namespace Lurp.Tests;

/// <summary>
///     P07 decision 3: classification reads declarations, document paths and
///     <c>is_generated</c> only. Document <c>content</c> and <c>line_starts</c> load after the
///     page cut, for the documents of the delivered page only. The fixture puts one dead
///     internal type in each of two documents and stores unreadable <c>line_starts</c> for the
///     second document: the first page (one candidate) does not touch that document, and
///     the page that holds its candidate reports the stored defect.
/// </summary>
public sealed class DeadCandidateDocumentLoadTests : IDisposable
{
    private const string SnapshotId = "snapshot";
    private const string Assembly = "App";
    private static readonly byte[] AlphaSource = "internal class Alpha { }"u8.ToArray();
    private static readonly byte[] ZedSource = "internal class Zed { }"u8.ToArray();
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-dead-load-{Guid.NewGuid():N}.db");

    public void Dispose() => TestDatabase.Delete(_dbPath);

    [Fact]
    public void Page_LoadsDocumentDataOnlyForItsOwnCandidates()
    {
        using var reader = CreateStore();

        var first = reader.GetDeadCandidatesPage(SnapshotId, null, null, null, false, false, false, 1, null);

        // Hand count: two internal types, no edges, so both are candidates and both are dead.
        Assert.Equal(2, first.CandidateCount);
        Assert.Equal(2, first.DeadCount);
        var alpha = Assert.Single(first.Candidates);
        Assert.Equal(SymbolId.Compose("T:Alpha", Assembly), alpha.SymbolId);
        Assert.Equal([new DeclarationLocation("A.cs", 1, 0, 1, AlphaSource.Length, false)], alpha.Locations);
        Assert.NotNull(first.NextCursor);

        var cursor = DeadCandidateCursor.TryDecode(first.NextCursor!);
        var error = Assert.Throws<InvalidOperationException>(() =>
            reader.GetDeadCandidatesPage(SnapshotId, null, null, null, false, false, false, 1, cursor));
        Assert.Contains("'z:hz'", error.Message, StringComparison.Ordinal);
    }

    private SqliteIndexStore CreateStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace("workspace", "gitroot", "App.sln");
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = SnapshotId,
            WorkspaceId = "workspace",
            GitRoot = "gitroot",
            SolutionPath = "App.sln",
            CreatedAtUtc = DateTime.UtcNow,
            Documents =
            [
                new(AlphaSource) { DocumentId = "a", FilePath = "A.cs", ContentHash = "ha", Encoding = "utf-8", LineStarts = "[0]" },
                new(ZedSource) { DocumentId = "z", FilePath = "Z.cs", ContentHash = "hz", Encoding = "utf-8", LineStarts = "not json" }
            ]
        });
        store.SaveDeclarations(SnapshotId,
        [
            DeclareType("T:Alpha", "a:ha", AlphaSource.Length),
            DeclareType("T:Zed", "z:hz", ZedSource.Length)
        ]);
        return store;
    }

    private static SymbolDeclaration DeclareType(string id, string documentVersionId, int end) => new()
    {
        SymbolId = new SymbolId(id, Assembly, id[2..]),
        Kind = IndexedSymbolKind.Type,
        DocumentVersionId = documentVersionId,
        FullSpan = new DeclarationSpan(0, end),
        SignatureSpan = new DeclarationSpan(null, null),
        BodySpan = new DeclarationSpan(null, null),
        NameSpan = new DeclarationSpan(null, null),
        MetadataJson = """{"accessibility":"Internal","type_kind":"Class"}"""
    };
}
