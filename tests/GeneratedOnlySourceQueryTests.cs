using Lurp.Storage;

namespace Lurp.Tests;

/// <summary>
///     P07 decision 2: <see cref="SqliteIndexStore.GetGeneratedOnlySourceSymbolIds" /> lists a
///     symbol when it has a readable declaration (linked to the snapshot, content present, both
///     full-span endpoints present) and no readable declaration that passes the non-generated
///     filter. Each expected value below follows from that rule and the declarations of the
///     fixture; the error cases expect the same failure as <c>GetSymbolSource</c>.
/// </summary>
public sealed class GeneratedOnlySourceQueryTests : IDisposable
{
    private const string SnapshotId = "snapshot";
    private const string Assembly = "App";
    private static readonly byte[] Text = "0123456789012345678901234567890123456789"u8.ToArray();
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-generated-only-{Guid.NewGuid():N}.db");

    public void Dispose() => TestDatabase.Delete(_dbPath);

    [Fact]
    public void ListsOnlySymbolsWhoseReadableDeclarationsAreAllGenerated()
    {
        using var store = CreateStore();

        var result = store.GetGeneratedOnlySourceSymbolIds(SnapshotId,
        [
            Id("T:SourceOnly"), Id("T:GeneratedOnly"), Id("T:Mixed"), Id("T:MixedMissingEndpoint"),
            Id("T:MixedNullContent"), Id("T:GeneratedMissingEndpoint"), Id("T:GeneratedNullContent"), Id("T:Undeclared")
        ]);

        // SourceOnly: one readable source declaration. Mixed: a readable source declaration.
        // GeneratedMissingEndpoint and GeneratedNullContent: no readable declaration.
        // Undeclared: no declaration. The other three have a readable generated declaration and
        // no readable source declaration (the source one lacks full_end or content).
        Assert.Equal(
            new[] { Id("T:GeneratedOnly"), Id("T:MixedMissingEndpoint"), Id("T:MixedNullContent") }.Order(StringComparer.Ordinal),
            result.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ReadableSpanOutsideItsContent_FailsLikeGetSymbolSource()
    {
        using var store = CreateStore();

        var expected = Assert.Throws<InvalidOperationException>(() =>
            store.GetSymbolSource(Id("T:SpanOutside"), SnapshotId, ViewKind.Declaration, true));
        var actual = Assert.Throws<InvalidOperationException>(() =>
            store.GetGeneratedOnlySourceSymbolIds(SnapshotId, [Id("T:SpanOutside")]));

        Assert.Equal("Span [30, 50) is outside the 40 bytes of document version 'g:hg'.", expected.Message);
        Assert.Equal(expected.Message, actual.Message);
    }

    [Fact]
    public void UnparsableLineStarts_FailsLikeGetSymbolSource()
    {
        using var store = CreateStore();

        var expected = Assert.Throws<InvalidOperationException>(() =>
            store.GetSymbolSource(Id("T:BadLineStarts"), SnapshotId, ViewKind.Declaration, true));
        var actual = Assert.Throws<InvalidOperationException>(() =>
            store.GetGeneratedOnlySourceSymbolIds(SnapshotId, [Id("T:BadLineStarts")]));

        Assert.Equal("Failed to parse line_starts for document version 'b:hb'.", expected.Message);
        Assert.Equal(expected.Message, actual.Message);
    }

    private static string Id(string docCommentId) => SymbolId.Compose(docCommentId, Assembly);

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
                Document("s", "S.cs", Text, false),
                Document("g", "G.g.cs", Text, true),
                Document("ns", "NullSource.cs", null, false),
                Document("ng", "NullGenerated.g.cs", null, true),
                new(Text) { DocumentId = "b", FilePath = "B.g.cs", ContentHash = "hb", Encoding = "utf-8", LineStarts = "not json", IsGenerated = true }
            ]
        });
        store.SaveDeclarations(SnapshotId,
        [
            Declare("T:SourceOnly", "s:hs", 0, 5, false),
            Declare("T:GeneratedOnly", "g:hg", 0, 5, true),
            Declare("T:Mixed", "s:hs", 5, 10, false),
            Declare("T:Mixed", "g:hg", 5, 10, true),
            Declare("T:MixedMissingEndpoint", "s:hs", 10, null, false),
            Declare("T:MixedMissingEndpoint", "g:hg", 10, 15, true),
            Declare("T:MixedNullContent", "ns:hns", 0, 5, false),
            Declare("T:MixedNullContent", "g:hg", 15, 20, true),
            Declare("T:GeneratedMissingEndpoint", "g:hg", null, 20, true),
            Declare("T:GeneratedNullContent", "ng:hng", 0, 5, true),
            Declare("T:SpanOutside", "g:hg", 30, 50, true),
            Declare("T:BadLineStarts", "b:hb", 0, 5, true)
        ]);
        return store;
    }

    private static DocumentVersion Document(string id, string path, byte[]? content, bool generated) =>
        new(content)
        {
            DocumentId = id, FilePath = path, ContentHash = "h" + id, Encoding = "utf-8", LineStarts = "[0]",
            IsGenerated = generated, Origin = DocumentOrigins.Source
        };

    private static SymbolDeclaration Declare(string id, string documentVersionId, int? start, int? end, bool generated) => new()
    {
        SymbolId = new SymbolId(id, Assembly, id[2..]),
        Kind = IndexedSymbolKind.Type,
        DocumentVersionId = documentVersionId,
        FullSpan = new DeclarationSpan(start, end),
        SignatureSpan = new DeclarationSpan(null, null),
        BodySpan = new DeclarationSpan(null, null),
        NameSpan = new DeclarationSpan(null, null),
        IsPartial = true,
        IsGenerated = generated,
        MetadataJson = """{"accessibility":"Internal","type_kind":"Class"}"""
    };
}
