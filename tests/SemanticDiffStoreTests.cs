using Lurp.Storage;

namespace Lurp.Tests;

/// <summary>
///     Row-level tests for the two <see cref="SemanticDiffStore" /> reads that append a
///     <c>WHERE</c> clause to the shared select. The shared select must end in whitespace
///     before the appended clause (6635f2c); without it SQLite parses
///     <c>semantic_changesWHERE</c> and every scoped diff read fails.
/// </summary>
public sealed class SemanticDiffStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-semantic-diff-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    [Fact]
    public void GetSemanticChanges_ReturnsOnlyTheRequestedFromToPairInOrder()
    {
        using var store = OpenSeededStore();

        var changes = store.GetSemanticChanges("s1", "s2");

        Assert.Equal(["c1", "c2"], changes.Select(c => c.ChangeId));
        Assert.All(changes, change =>
        {
            Assert.Equal("s1", change.FromSnapshotId);
            Assert.Equal("s2", change.ToSnapshotId);
        });
        Assert.Equal("detail-1", changes[0].DetailJson);
    }

    [Fact]
    public void GetSemanticChangesForSymbol_ReturnsEveryFromSnapshotForThatTargetAndSymbolInOrder()
    {
        using var store = OpenSeededStore();

        var changes = store.GetSemanticChangesForSymbol("s2", "M:Probe.Foo()");

        Assert.Equal(["c1", "c5"], changes.Select(c => c.ChangeId));
        Assert.All(changes, change =>
        {
            Assert.Equal("s2", change.ToSnapshotId);
            Assert.Equal("M:Probe.Foo()", change.SymbolId);
        });
        Assert.Empty(store.GetSemanticChangesForSymbol("s2", "missing"));
        Assert.Empty(store.GetSemanticChangesForSymbol("missing", "M:Probe.Foo()"));
    }

    private SqliteIndexStore OpenSeededStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();

        var createdAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        store.SaveSemanticChanges("s1", "s2",
        [
            new SemanticChange
            {
                ChangeId = "c2", FromSnapshotId = "s1", ToSnapshotId = "s2",
                ChangeType = "body_only_changed", SymbolId = "M:Probe.Bar()",
                DetailJson = "detail-2", CreatedAtUtc = createdAt.AddMinutes(1)
            },
            new SemanticChange
            {
                ChangeId = "c1", FromSnapshotId = "s1", ToSnapshotId = "s2",
                ChangeType = "signature_changed", SymbolId = "M:Probe.Foo()",
                DetailJson = "detail-1", CreatedAtUtc = createdAt
            }
        ]);
        store.SaveSemanticChanges("s0", "s2",
        [
            new SemanticChange
            {
                ChangeId = "c4", FromSnapshotId = "s0", ToSnapshotId = "s2",
                ChangeType = "edge_added", SymbolId = "M:Probe.Baz()",
                DetailJson = null, CreatedAtUtc = createdAt.AddMinutes(2)
            },
            new SemanticChange
            {
                ChangeId = "c5", FromSnapshotId = "s0", ToSnapshotId = "s2",
                ChangeType = "edge_added", SymbolId = "M:Probe.Foo()",
                DetailJson = null, CreatedAtUtc = createdAt.AddMinutes(4)
            }
        ]);
        store.SaveSemanticChanges("s2", "s3",
        [
            new SemanticChange
            {
                ChangeId = "c3", FromSnapshotId = "s2", ToSnapshotId = "s3",
                ChangeType = "symbol_added", SymbolId = "M:Probe.Quux()",
                DetailJson = "detail-3", CreatedAtUtc = createdAt.AddMinutes(3)
            }
        ]);

        return store;
    }

    [Fact]
    public void SaveSemanticChanges_AlternatingNullDetail_PersistsEveryColumn()
    {
        using var store = OpenSeededStore();
        var t0 = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);

        static SemanticChange Change(string id, string type, string symbol, string? detail, DateTime createdAt) => new()
        {
            ChangeId = id, ChangeType = type, SymbolId = symbol, DetailJson = detail, CreatedAtUtc = createdAt
        };

        store.SaveSemanticChanges("sx", "sy", []);
        store.SaveSemanticChanges("sx", "sy",
        [
            Change("c10", "symbol_added", "S.One", "{\"a\":1}", t0),
            Change("c11", "edge_added", "S.Two", null, t0.AddMinutes(1)),
            Change("c12", "signature_changed", "S.Three", "{\"b\":2}", t0.AddMinutes(2)),
            Change("c10", "symbol_removed", "S.OneX", null, t0.AddMinutes(3))
        ]);

        var changes = store.GetSemanticChanges("sx", "sy");
        Assert.Equal(3, changes.Count);
        var byId = changes.ToDictionary(c => c.ChangeId);
        Assert.Equal("symbol_removed", byId["c10"].ChangeType);
        Assert.Equal("S.OneX", byId["c10"].SymbolId);
        Assert.Null(byId["c10"].DetailJson);
        Assert.Equal(t0.AddMinutes(3), byId["c10"].CreatedAtUtc);
        Assert.Equal("edge_added", byId["c11"].ChangeType);
        Assert.Null(byId["c11"].DetailJson);
        Assert.Equal("{\"b\":2}", byId["c12"].DetailJson);
        Assert.All(changes, change =>
        {
            Assert.Equal("sx", change.FromSnapshotId);
            Assert.Equal("sy", change.ToSnapshotId);
        });
    }

    [Fact]
    public void SaveSemanticChanges_PublicWrapper_FailingMiddleRow_RollsBack()
    {
        using var store = OpenSeededStore();

        static IEnumerable<SemanticChange> Rows()
        {
            yield return new SemanticChange { ChangeId = "f1", ChangeType = "symbol_added", SymbolId = "S.F1" };
            yield return new SemanticChange { ChangeId = "f2", ChangeType = "symbol_added", SymbolId = "S.F2" };
            throw new InvalidOperationException("boom");
        }

        Assert.Throws<InvalidOperationException>(() => store.SaveSemanticChanges("sf", "st", Rows()));
        Assert.Empty(store.GetSemanticChanges("sf", "st"));
    }

    [Fact]
    public void SaveSemanticChanges_CallerTransaction_RollsBackAndCommits()
    {
        OpenSeededStore().Dispose();

        using var conn = TestDatabase.Open(_dbPath);
        var diffStore = new SemanticDiffStore(conn);

        static IEnumerable<SemanticChange> Rows()
        {
            yield return new SemanticChange { ChangeId = "f1", ChangeType = "symbol_added", SymbolId = "S.F1" };
            yield return new SemanticChange { ChangeId = "f2", ChangeType = "symbol_added", SymbolId = "S.F2" };
            throw new InvalidOperationException("boom");
        }

        using (var tx = conn.BeginTransaction())
        {
            Assert.Throws<InvalidOperationException>(() => diffStore.SaveSemanticChanges("cx", "cy", Rows(), tx));
            tx.Rollback();
        }
        Assert.Empty(diffStore.GetSemanticChanges("cx", "cy"));

        using (var tx = conn.BeginTransaction())
        {
            diffStore.SaveSemanticChanges("cx", "cy",
            [new SemanticChange { ChangeId = "k1", ChangeType = "symbol_added", SymbolId = "S.K1" }], tx);
            tx.Commit();
        }
        Assert.Single(diffStore.GetSemanticChanges("cx", "cy"));
    }

    [Fact]
    public void SaveSemanticChanges_LargeBatch_ReusesParameterSlots()
    {
        using var store = OpenSeededStore();
        var t0 = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var warmup = new[]
        {
            new SemanticChange { ChangeId = "warm-1", ChangeType = "symbol_added", SymbolId = "S.Warm", CreatedAtUtc = t0 },
            new SemanticChange { ChangeId = "warm-2", ChangeType = "symbol_added", SymbolId = "S.Warm", CreatedAtUtc = t0 }
        };
        var rows = new List<SemanticChange>(1000);
        for (var i = 0; i < 1000; i++)
            rows.Add(new SemanticChange { ChangeId = $"alloc-{i}", ChangeType = "edge_added", SymbolId = "S.Alloc", CreatedAtUtc = t0 });

        store.SaveSemanticChanges("ax", "ay", warmup);
        store.SaveSemanticChanges("ax", "ay", warmup);
        var allocated = AllocationProbe.Measure(() => store.SaveSemanticChanges("ax", "ay", rows));

        Assert.True(allocated < 1_200_000, $"allocated bytes for 1000 rows: {allocated}");
        Assert.Equal(1000, store.GetSemanticChanges("ax", "ay").Count(c => c.ChangeId.StartsWith("alloc-", StringComparison.Ordinal)));
    }
}
