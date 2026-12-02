using Lurp.Storage;

namespace Lurp.Tests;

public sealed class DeadCandidateMvcActivationStoreTests : IDisposable
{
    private const string SnapshotId = "snapshot";
    private const string DocumentPath = "App.cs";
    private const string Assembly = "App";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-mvc-activation-{Guid.NewGuid():N}.db");

    public void Dispose() => TestDatabase.Delete(_dbPath);

    [Theory]
    [InlineData(false, true, DeadCandidateReason.NoIncomingLiveEdges, DeadCandidateStatus.ProvedDead)]
    [InlineData(true, true, DeadCandidateReason.FrameworkConvention, DeadCandidateStatus.UncertainDead)]
    [InlineData(true, false, DeadCandidateReason.FrameworkConvention, DeadCandidateStatus.UncertainDead)]
    public void MvcActivationDeterminesTheDeadCandidateVerdict(
        bool annotateType, bool hasExplicitConstructor, string expectedReason, string expectedStatus)
    {
        const string type = "T:Endpoint";
        const string constructor = "M:Endpoint.#ctor";
        const string handler = "M:Endpoint.Handle";
        var source = hasExplicitConstructor
            ? "public class Endpoint { private Endpoint() {} public static void Handle() {} }"u8
            : "public class Endpoint {}"u8;

        using var store = new SqliteIndexStore(_dbPath);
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
                new(source.ToArray())
                {
                    DocumentId = "doc", FilePath = DocumentPath, ContentHash = "hash",
                    Encoding = "utf-8", LineStarts = "[0]"
                }
            ]
        });

        var declarations = new List<SymbolDeclaration>
        {
            Declare(type, IndexedSymbolKind.Type, """{"accessibility":"Public","type_kind":"Class"}""", 0, source.Length)
        };
        if (hasExplicitConstructor)
        {
            declarations.Add(Declare(constructor, IndexedSymbolKind.Method, """{"accessibility":"Private"}""", 24, 45));
            declarations.Add(Declare(handler, IndexedSymbolKind.Method, """{"accessibility":"Public","is_static":true}""", 46, 76));
        }
        store.SaveDeclarations(SnapshotId, declarations);

        if (hasExplicitConstructor)
        {
            store.SaveEdges(SnapshotId,
            [
                new()
                {
                    SourceSymbolId = "route://get/sample",
                    TargetSymbolId = SymbolId.Compose(handler, Assembly),
                    Kind = nameof(EdgeKind.RoutesTo),
                    Provenance = Provenance.FrameworkDerived,
                    ExtractorVersion = "fixture"
                }
            ]);
        }

        if (annotateType)
            store.SaveAnnotations(SnapshotId, [new(SymbolId.Compose(type, Assembly), "framework_activation", "mvc_controller", DocumentPath)]);

        var candidateId = SymbolId.Compose(hasExplicitConstructor ? constructor : type, Assembly);
        var page = store.GetDeadCandidatesPage(SnapshotId, null, null, null, !hasExplicitConstructor, false, false, 200, null);
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId == candidateId);
        Assert.Equal(expectedReason, candidate.Reason);
        Assert.Equal(expectedStatus, candidate.Status);
    }

    private static SymbolDeclaration Declare(string id, IndexedSymbolKind kind, string metadata, int start, int end) => new()
    {
        SymbolId = new SymbolId(id, Assembly, id[2..]),
        Kind = kind,
        DocumentVersionId = "doc:hash",
        FullSpan = new DeclarationSpan(start, end),
        SignatureSpan = new DeclarationSpan(null, null),
        BodySpan = new DeclarationSpan(null, null),
        NameSpan = new DeclarationSpan(null, null),
        MetadataJson = metadata
    };
}
