using Lurp.Storage;

namespace Lurp.Tests;

public sealed class AnnotationUniquenessTests : IDisposable
{
    private const string WorkspaceId = "w1";
    private const string SnapshotId = "s1";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-ann-uniq-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace(WorkspaceId, "gitroot", "solution.sln");
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = SnapshotId,
            WorkspaceId = WorkspaceId,
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow
        });
        return store;
    }

    [Fact]
    public void SaveAnnotations_SameExtractorFactTwice_StoresOneRow()
    {
        using var store = OpenStore();
        var record = new AnnotationRecord("S", "unmodeled_mediatr_pattern", "IStreamRequestHandler", "src/App/H.cs");

        store.SaveAnnotations(SnapshotId, [record]);
        store.SaveAnnotations(SnapshotId, [record]);
        store.SaveAnnotations(SnapshotId, [record, record]);

        var rows = store.GetAnnotations(SnapshotId);
        var single = Assert.Single(rows);
        Assert.Equal("S", single.SymbolId);
        Assert.Equal("unmodeled_mediatr_pattern", single.Kind);
        Assert.Equal("IStreamRequestHandler", single.Value);
        Assert.Equal("src/App/H.cs", single.DocumentPath);
    }

    [Fact]
    public void SaveAnnotations_UserAnnotationWithoutPathTwice_KeepsBothRows()
    {
        using var store = OpenStore();
        var record = new AnnotationRecord("S", "note", "x", null);

        store.SaveAnnotations(SnapshotId, [record]);
        store.SaveAnnotations(SnapshotId, [record]);

        var rows = store.GetAnnotations(SnapshotId);
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].AnnotationId, rows[1].AnnotationId);
    }

    [Fact]
    public void SaveAnnotations_AlternatingPathRows_PersistEveryColumnAndUniqueness()
    {
        using var store = OpenStore();
        var withPath = new AnnotationRecord("S", "unmodeled_mediatr_pattern", "v1", "src/App/H.cs");
        var nullPath = new AnnotationRecord("S", "note", "v2", null);
        var otherPath = new AnnotationRecord("S", "note", "v3", "src/App/Other.cs");

        store.SaveAnnotations(SnapshotId, []);
        store.SaveAnnotations(SnapshotId, [withPath, nullPath, otherPath, withPath, nullPath]);

        var rows = store.GetAnnotations(SnapshotId);
        Assert.Equal(4, rows.Count);
        Assert.Equal("unmodeled_mediatr_pattern", rows[0].Kind);
        Assert.Equal("v1", rows[0].Value);
        Assert.Equal("src/App/H.cs", rows[0].DocumentPath);
        Assert.Equal("note", rows[1].Kind);
        Assert.Equal("v2", rows[1].Value);
        Assert.Null(rows[1].DocumentPath);
        Assert.Equal("note", rows[2].Kind);
        Assert.Equal("v3", rows[2].Value);
        Assert.Equal("src/App/Other.cs", rows[2].DocumentPath);
        Assert.Equal("note", rows[3].Kind);
        Assert.Equal("v2", rows[3].Value);
        Assert.Null(rows[3].DocumentPath);
        Assert.NotEqual(rows[1].AnnotationId, rows[3].AnnotationId);
    }

    [Fact]
    public void SaveAnnotations_FailingMiddleRow_RollsBackWholeBatch()
    {
        using var store = OpenStore();

        static IEnumerable<AnnotationRecord> Rows()
        {
            yield return new AnnotationRecord("S", "note", "fail-1", "src/App/H.cs");
            yield return new AnnotationRecord("S", "note", "fail-2", null);
            throw new InvalidOperationException("boom");
        }

        Assert.Throws<InvalidOperationException>(() => store.SaveAnnotations(SnapshotId, Rows()));
        Assert.Empty(store.GetAnnotations(SnapshotId));
    }

    [Fact]
    public void SaveAnnotations_LargeBatch_ReusesParameterSlots()
    {
        using var store = OpenStore();
        var warmup = new[]
        {
            new AnnotationRecord("S", "note", "warm-1", null),
            new AnnotationRecord("S", "note", "warm-2", null)
        };
        var rows = new List<AnnotationRecord>(1000);
        for (var i = 0; i < 1000; i++)
            rows.Add(new AnnotationRecord("S", "note", $"alloc-{i}", null));

        store.SaveAnnotations(SnapshotId, warmup);
        store.SaveAnnotations(SnapshotId, warmup);
        var allocated = AllocationProbe.Measure(() => store.SaveAnnotations(SnapshotId, rows));

        Assert.True(allocated < 830_000, $"allocated bytes for 1000 rows: {allocated}");
        Assert.Equal(1000, store.GetAnnotations(SnapshotId).Count(r => r.Value.StartsWith("alloc-", StringComparison.Ordinal)));
    }
}
