using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class CapsuleEvidenceTests : IntegrationTestBase
{
    private const string NeighborMarker = "M:Evidence.Test";

    private sealed class CountingEdgeStore(IEdgeStore inner) : IEdgeStore
    {
        public List<string> ScopedEvidenceAnchors { get; } = [];
        public List<ScopedEvidenceEdge> ScopedEvidenceEdges { get; } = [];
        public int DetectorNeighborCallsWaves { get; private set; }

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
            if (owners.Any(IsDetectorNeighbor) && kinds != null && kinds.Contains(nameof(EdgeKind.Calls)))
                DetectorNeighborCallsWaves++;
            return inner.ReadIncomingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
            if (owners.Any(IsDetectorNeighbor) && kinds != null && kinds.Contains(nameof(EdgeKind.Calls)))
                DetectorNeighborCallsWaves++;
            return inner.ReadOutgoingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default)
        {
            ScopedEvidenceAnchors.Add(anchorSymbolId);
            var evidence = inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
            ScopedEvidenceEdges.AddRange(evidence.Edges);
            return evidence;
        }

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples) =>
            inner.GetEdgeSites(snapshotId, edgeTriples);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated) =>
            inner.GetEdgesAtSites(snapshotId, edges, includeGenerated);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) =>
            inner.GetAnnotations(snapshotId, symbolId);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds) =>
            inner.GetAnnotations(snapshotId, symbolIds);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);
    }

    private sealed class FixedBindingStore(IReadOnlyList<BindingIncompletenessRecord> records) : IBindingIncompletenessStore
    {
        public List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName) => [.. records];
    }

    private sealed record Buckets(
        int SnapshotBindings, int Metadata, int SymbolInfos, int Parts, int Documents, int AnchorSpans,
        int Generated, int GeneratedNeighbor, int Binding, int Annotations, int SiteLoad, int ScopedEvidence,
        int PageWaves, int Unknown)
    {
        public int Total => SnapshotBindings + Metadata + SymbolInfos + Parts + Documents + AnchorSpans +
                            Generated + Binding + Annotations + SiteLoad + ScopedEvidence + PageWaves + Unknown;
    }

    private sealed record Run(List<string> Statements, List<ScopedEvidenceEdge> ScopedEdges, List<string> ScopedAnchors,
        int DetectorNeighborCallsWaves, Buckets Buckets, ContextCapsule Capsule);

    private static bool IsDetectorNeighbor(string id) => id.StartsWith(NeighborMarker, StringComparison.Ordinal);

    private static EdgeRecord Edge(string snapshotId, string source, string target, string kind,
        string provenance = Provenance.CompilerProved, bool crossGenerated = false) => new()
    {
        SnapshotId = snapshotId,
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        ExtractorVersion = VersionConstants.ExtractorVersion,
        IsCrossGenerated = crossGenerated
    };

    private static string NeighborId(int index) => SymbolId.Compose($"M:Evidence.Test{index:D4}.Check", "Evidence");
    private static string SinkId(int index) => SymbolId.Compose($"M:Evidence.Sink{index:D4}.Run", "Evidence");

    private async Task<(string SnapshotId, string AnchorId, string GeneratedId)> IndexFixtureAsync()
    {
        CreateProject("Evidence", new Dictionary<string, string>
        {
            ["Anchor.cs"] = """
                namespace Evidence;
                public class Target
                {
                    public void Use() { }
                }
                public class Anchor
                {
                    public void Run() => new Target().Use();
                }
                """,
            ["Gen.g.cs"] = """
                // <auto-generated/>
                namespace Evidence;
                public static class GenMarker
                {
                    public static void Check() { }
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::Evidence.Anchor.Run");
        var generatedId = ResolveSymbolId(snapshotId, "global::Evidence.GenMarker.Check");
        return (snapshotId, anchorId, generatedId);
    }

    private async Task SeedEdgesAsync(string snapshotId, string anchorId, string generatedId, int neighborCount, bool facts)
    {
        using var store = OpenStore(DbPath);
        var edges = new List<EdgeRecord>();
        for (var index = 0; index < neighborCount; index++)
        {
            var neighbor = facts && index == neighborCount - 1 ? generatedId : NeighborId(index);
            edges.Add(Edge(snapshotId, neighbor, anchorId, nameof(EdgeKind.TestedBy)));
            edges.Add(Edge(snapshotId, NeighborId(index), SinkId(index), nameof(EdgeKind.Calls)));
        }
        if (facts)
        {
            edges.Add(Edge(snapshotId, NeighborId(0), "M:Evidence.ReflNameTarget|Evidence",
                nameof(EdgeKind.ReflectionNameCandidate), Provenance.Possible));
            edges.Add(Edge(snapshotId, NeighborId(1), "M:Evidence.ReflUnknownTarget|Evidence",
                nameof(EdgeKind.ReflectionTargetUnknown), Provenance.Possible));
            edges.Add(Edge(snapshotId, NeighborId(0), "M:Evidence.DispatchTarget|Evidence",
                nameof(EdgeKind.MayDispatchTo), Provenance.Possible));
            edges.Add(Edge(snapshotId, SinkId(0), "M:Evidence.CallImpl|Evidence",
                nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved));
            edges.Add(Edge(snapshotId, NeighborId(0), "M:Evidence.RouteTarget|Evidence",
                nameof(EdgeKind.RoutesTo), Provenance.Convention));
            edges.Add(Edge(snapshotId, NeighborId(1), NeighborId(1),
                nameof(EdgeKind.Registers), Provenance.RuntimeUnknown));
            store.SaveAnnotations(snapshotId,
                [new AnnotationRecord(anchorId, "unmodeled_mediatr_pattern", "IStreamRequestHandler")]);
        }
        store.SaveEdges(snapshotId, edges);
    }

    private async Task<Run> AssembleAsync(string snapshotId, string anchorId, int neighborCount, bool facts, int budget)
    {
        using var store = OpenStore(DbPath);
        var connection = WriteObserver.GetStoreConnection(store);
        using var trace = new StatementTrace(connection);
        var counting = new CountingEdgeStore(store);
        IBindingIncompletenessStore binding = facts
            ? new FixedBindingStore([new BindingIncompletenessRecord("Evidence", "src/Evidence/Anchor.cs",
                BindingIncompletenessReason.AnalyzerLoadFailed, 1, "0.0.0")])
            : store;
        trace.Clear();
        trace.Start();
        var capsule = ContextAssembler.ResolveAndAssemble(counting, store,
            new ContextLookup(snapshotId, anchorId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, budget, 1), binding, store);
        var statements = trace.Statements.ToList();
        return new Run(statements, counting.ScopedEvidenceEdges, counting.ScopedEvidenceAnchors,
            counting.DetectorNeighborCallsWaves, Classify(statements), capsule);
    }

    private static Buckets Classify(IReadOnlyList<string> statements)
    {
        var snapshotBindings = 0;
        var metadata = 0;
        var symbolInfos = 0;
        var parts = 0;
        var documents = 0;
        var anchorSpans = 0;
        var generated = 0;
        var generatedNeighbor = 0;
        var binding = 0;
        var annotations = 0;
        var siteLoad = 0;
        var scoped = 0;
        var pageWaves = 0;
        var unknown = 0;
        foreach (var raw in statements)
        {
            var sql = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (sql.StartsWith("SELECT s.snapshot_id,", StringComparison.Ordinal))
                snapshotBindings++;
            else if (sql.StartsWith("SELECT pr.project_id,", StringComparison.Ordinal) ||
                     sql.StartsWith("SELECT project_id, name,", StringComparison.Ordinal))
                metadata++;
            else if (sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal))
                symbolInfos++;
            else if (sql.StartsWith("SELECT d.symbol_id, d.document_version_id, doc.relative_path", StringComparison.Ordinal))
                parts++;
            else if (sql.StartsWith("WITH requested AS", StringComparison.Ordinal))
                documents++;
            else if (sql.StartsWith("SELECT d.symbol_id, d.document_version_id, d.full_start, d.full_end", StringComparison.Ordinal))
                anchorSpans++;
            else if (sql.Contains("length(dv.content)", StringComparison.Ordinal))
            {
                generated++;
                if (sql.Contains(NeighborMarker, StringComparison.Ordinal))
                    generatedNeighbor++;
            }
            else if (sql.StartsWith("SELECT project_name, NULLIF", StringComparison.Ordinal))
                binding++;
            else if (sql.StartsWith("SELECT annotation_id, symbol_id", StringComparison.Ordinal))
                annotations++;
            else if (sql.StartsWith("WITH roots(scope_id) AS", StringComparison.Ordinal))
                scoped++;
            else if (sql.StartsWith("SELECT e.source_symbol_id, e.target_symbol_id, e.kind, e.provenance", StringComparison.Ordinal) &&
                     sql.Contains("JOIN edge_sites", StringComparison.Ordinal))
                siteLoad++;
            else if (sql.StartsWith("SELECT source_symbol_id, target_symbol_id, kind, provenance", StringComparison.Ordinal))
                pageWaves++;
            else
                unknown++;
        }

        return new Buckets(snapshotBindings, metadata, symbolInfos, parts, documents, anchorSpans, generated,
            generatedNeighbor, binding, annotations, siteLoad, scoped, pageWaves, unknown);
    }

    private static int ExtraPageBound(int large, int small) =>
        2 * (Math.Max(1, (large + 255) / 256) - Math.Max(1, (small + 255) / 256));

    [Fact]
    public async Task ScopeAndCost()
    {
        var (snapshotId, anchorId, generatedId) = await IndexFixtureAsync();
        var runs = new List<(int Count, bool Facts, Run Run)>();
        foreach (var facts in new[] { false, true })
        foreach (var count in new[] { 3, 703 })
        {
            using (var store = OpenStore(DbPath))
            {
                using var connection = WriteObserver.GetStoreConnection(store);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    DELETE FROM edges WHERE snapshot_id = @snapshotId AND kind IN ('TestedBy', 'Calls', 'ReflectionNameCandidate',
                        'ReflectionTargetUnknown', 'MayDispatchTo', 'RoutesTo', 'Registers');
                    DELETE FROM annotations WHERE snapshot_id = @snapshotId;
                    """;
                command.Parameters.AddWithValue("@snapshotId", snapshotId);
                command.ExecuteNonQuery();
            }
            await SeedEdgesAsync(snapshotId, anchorId, generatedId, count, facts);
            var run = await AssembleAsync(snapshotId, anchorId, count, facts, 8000);
            Assert.Equal(1, run.Buckets.ScopedEvidence);
            Assert.Equal(1, run.Buckets.SnapshotBindings);
            Assert.Equal(0, run.Buckets.AnchorSpans);
            Assert.Equal(1, run.Buckets.Annotations);
            Assert.InRange(run.Buckets.SiteLoad, 0, 5);
            Assert.Equal(1, run.Buckets.GeneratedNeighbor);
            Assert.Equal(0, run.DetectorNeighborCallsWaves);
            Assert.Single(run.ScopedAnchors, anchorId);
            Assert.DoesNotContain(run.ScopedEdges, edge => edge.Kind == nameof(EdgeKind.TestedBy));
            if (!facts)
            {
                Assert.Empty(run.ScopedEdges);
            }
            else
            {
                Assert.True(run.ScopedEdges.Count == 6, "Scoped edges: " + string.Join(" ; ", run.ScopedEdges.Select(edge => $"{edge.SourceSymbolId}->{edge.TargetSymbolId}:{edge.Kind}:{edge.Provenance}")));
                var kinds = run.ScopedEdges.Select(edge => edge.Kind).ToHashSet(StringComparer.Ordinal);
                Assert.Contains(nameof(EdgeKind.ReflectionNameCandidate), kinds);
                Assert.Contains(nameof(EdgeKind.ReflectionTargetUnknown), kinds);
                Assert.Contains(nameof(EdgeKind.MayDispatchTo), kinds);
                Assert.Contains(nameof(EdgeKind.Calls), kinds);
                Assert.Contains(nameof(EdgeKind.RoutesTo), kinds);
                Assert.Contains(nameof(EdgeKind.Registers), kinds);
                Assert.DoesNotContain(run.ScopedEdges, edge =>
                    edge.Kind == nameof(EdgeKind.Calls) && edge.SourceSymbolId != NeighborId(0));
                Assert.NotEmpty(run.Capsule.Uncertainties);
            }
            runs.Add((count, facts, run));
        }

        foreach (var facts in new[] { false, true })
        {
            var small = runs.Single(item => item.Facts == facts && item.Count == 3).Run;
            var large = runs.Single(item => item.Facts == facts && item.Count == 703).Run;
            Assert.Equal(small.Buckets.SnapshotBindings, large.Buckets.SnapshotBindings);
            Assert.Equal(small.Buckets.Metadata, large.Buckets.Metadata);
            Assert.Equal(small.Buckets.SymbolInfos, large.Buckets.SymbolInfos);
            Assert.Equal(small.Buckets.Parts, large.Buckets.Parts);
            Assert.Equal(small.Buckets.Documents, large.Buckets.Documents);
            Assert.Equal(small.Buckets.AnchorSpans, large.Buckets.AnchorSpans);
            Assert.Equal(small.Buckets.Generated, large.Buckets.Generated);
            Assert.Equal(small.Buckets.GeneratedNeighbor, large.Buckets.GeneratedNeighbor);
            Assert.Equal(small.Buckets.Binding, large.Buckets.Binding);
            Assert.Equal(small.Buckets.Annotations, large.Buckets.Annotations);
            Assert.Equal(small.Buckets.SiteLoad, large.Buckets.SiteLoad);
            Assert.Equal(small.Buckets.ScopedEvidence, large.Buckets.ScopedEvidence);
            Assert.Equal(small.DetectorNeighborCallsWaves, large.DetectorNeighborCallsWaves);
            Assert.True(large.Buckets.PageWaves - small.Buckets.PageWaves <= ExtraPageBound(703, 3),
                $"Page waves grew from {small.Buckets.PageWaves} to {large.Buckets.PageWaves}.");
            Assert.Equal(small.Statements.Count - small.Buckets.PageWaves, large.Statements.Count - large.Buckets.PageWaves);
        }

        var factsSmall = runs.Single(item => item.Facts && item.Count == 3).Run;
        var tight = await AssembleAsync(snapshotId, anchorId, 3, facts: true, budget: 1);
        Assert.Equal(1, tight.Buckets.ScopedEvidence);
        Assert.Equal(1, tight.Buckets.GeneratedNeighbor);
        Assert.Equal(0, tight.DetectorNeighborCallsWaves);
        Assert.Single(tight.ScopedAnchors, anchorId);
        Assert.Equal(factsSmall.Buckets.ScopedEvidence, tight.Buckets.ScopedEvidence);
        Assert.Equal(factsSmall.Buckets.GeneratedNeighbor, tight.Buckets.GeneratedNeighbor);
    }


    [Fact]
    public void ScopedEvidencePlans_BindBothEndpointIndexesAndTargetExistence()
    {
        var paths = new List<string>();
        string NewPath()
        {
            var path = Path.Combine(Path.GetTempPath(), $"lurp-capsule-evidence-{Guid.NewGuid():N}.db");
            paths.Add(path);
            return path;
        }
        try
        {
            var freshNoStats = NewPath();
            Storage60PlanTests.CreateSeededDatabase(freshNoStats, 61);
            using (var connection = TestDatabase.Open(freshNoStats))
                AssertPlans(connection);

            var freshStats = NewPath();
            Storage60PlanTests.CreateSeededDatabase(freshStats, 61);
            using (var store = new SqliteIndexStore(freshStats))
            {
                store.Open();
                store.RefreshPlannerStatistics();
                store.Close();
            }
            using (var connection = TestDatabase.Open(freshStats))
                AssertPlans(connection);

            var upgraded = NewPath();
            Storage60PlanTests.CreateSeededDatabase(upgraded, 59);
            using (var store = new SqliteIndexStore(upgraded))
            {
                store.Open();
                store.RefreshPlannerStatistics();
                store.Close();
            }
            new MigrationRunner(upgraded).RunMigrations();
            using (var connection = TestDatabase.Open(upgraded))
                AssertPlans(connection);
        }
        finally
        {
            foreach (var path in paths)
                TestDatabase.Delete(path);
        }
    }

    private static void AssertPlans(SqliteConnection connection)
    {
        _ = new EdgeOperationsStore(connection);
        var plan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.ScopedEvidenceSql,
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@anchorSymbolId"] = "sym-1",
                ["@rootSymbolIds"] = "[\"sym-2\",\"sym-3\"]",
                ["@includeGenerated"] = 1
            });
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH edges USING COVERING INDEX idx_edges_target_kind_source (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH edges USING COVERING INDEX ux_edges_relation (snapshot_id=? AND source_symbol_id=?)", StringComparison.Ordinal));
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH e USING INDEX ux_edges_relation (snapshot_id=? AND source_symbol_id=?)", StringComparison.Ordinal));
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH e USING INDEX idx_edges_target_kind_source (snapshot_id=? AND target_symbol_id=?)", StringComparison.Ordinal));
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH d USING INDEX ux_edges_relation (snapshot_id=? AND source_symbol_id=?)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, detail => detail.StartsWith("SCAN edges", StringComparison.Ordinal));
    }
}
