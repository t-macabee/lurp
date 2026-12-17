using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class RegistrationFactTestsStorage : IntegrationTestBase
{
    private Task<string> IndexAsync()
    {
        CreateProject("App", new Dictionary<string, string> { ["First.cs"] = "namespace N; public class A { }" });
        return RunFullIndexAsync(DbPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllRegistrationReaders(bool generated)
    {
        var snapshot = await IndexAsync();
        using var store = OpenStore(DbPath);
        const string owner = "T:Z";
        EdgeRecord Site(string source, string target, string grade, bool cross, int line) => new()
        {
            SnapshotId = snapshot, SourceSymbolId = source, TargetSymbolId = target, Kind = "Registers",
            ExtractorVersion = "di-v4", Provenance = grade, SourceDocumentPath = "src/App/First.cs",
            SourceStartLine = line, SourceEndLine = line, SourceStartColumn = 1, SourceEndColumn = 3, IsCrossGenerated = cross
        };
        var edges = Enumerable.Range(0, 256).Select(i => Site(owner, $"T:A{i}", "convention", false, i + 3)).ToList();
        edges.Add(Site(owner, owner, "framework_derived", !generated, 1));
        edges.Add(Site(owner, owner, "runtime_unknown", generated, 2));
        edges.Add(Site("legacy-a", "runtime:unknown", "runtime_unknown", false, 1));
        edges.Add(Site("legacy-b", "runtime:unknown", "runtime_unknown", false, 2));
        store.SaveEdges(snapshot, edges);
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        var first = store.ReadOutgoingPage(snapshot, [owner], ["Registers"]);
        Assert.NotNull(first.Next);
        var last = store.ReadOutgoingPage(snapshot, [owner], ["Registers"], first.Next);
        var self = Assert.Single(Assert.Single(last.Groups).Edges);
        Assert.Equal("framework_derived", self.Provenance);
        Assert.Equal(generated ? 1 : 2, RegistrationFacts.Visibility(self));
        Assert.Equal(2, trace.Statements.Count);
        Assert.All(trace.Statements, sql => Assert.Contains("edge_sites", sql, StringComparison.Ordinal));
        var graph = new ContextTierContext(store, store, snapshot, SymbolId.Parse(store.GetSymbolIdsInSnapshot(snapshot).First()), 2, true).TraversalGraph;
        Assert.Equal(256, graph.ReadOutgoing([owner], ["Registers"], default)[owner].Count);
        Assert.Empty(graph.ReadIncoming([owner], ["Registers"], default)[owner]);
        Assert.Empty(graph.ReadOutgoing(["legacy-a"], ["Registers"], default)["legacy-a"]);
        trace.Clear();
        Assert.Equal(256, graph.ReadOutgoing([owner], ["Registers"], default)[owner].Count);
        Assert.Empty(trace.Statements);
        foreach (var include in new[] { true, false })
        {
            var actual = store.ReadScopedEvidence(snapshot, owner, [], include);
            var markers = actual.Edges.Where(e => e.SourceSymbolId == owner && e.TargetSymbolId == owner).ToList();
            Assert.Equal(include || !generated ? 1 : 0, markers.Count);
            Assert.All(markers, marker =>
            {
                Assert.Equal("runtime_unknown", marker.Provenance);
                Assert.Equal(generated, marker.IsCrossGenerated);
            });
        }
        var legacy = store.ReadScopedEvidence(snapshot, "legacy-a", [], false);
        Assert.Equal("legacy-a", Assert.Single(legacy.Scope).SymbolId);
        Assert.Equal("legacy-a", Assert.Single(legacy.Edges).TargetSymbolId);
        Assert.Empty(store.GetIncomingEdgeSources(snapshot, ["runtime:unknown"]));
        Assert.Equal(2, store.GetEdgesByKind(snapshot, "Registers").Count(e => e.TargetSymbolId == "runtime:unknown"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4001)]
    public async Task SiteCountsAndDescriptorMerge(int count)
    {
        var snapshot = await IndexAsync();
        using var store = OpenStore(DbPath);
        const string owner = "T:App.A|App";
        EdgeRecord Site(int line, string payload) => new()
        {
            SnapshotId = snapshot, SourceSymbolId = owner, TargetSymbolId = owner, Kind = "Registers",
            ExtractorVersion = "di-v4", Provenance = "runtime_unknown", SourceDocumentPath = "src/App/First.cs",
            SourceStartLine = line, SourceEndLine = line, SourceStartColumn = 0, SourceEndColumn = 1,
            RegistrationJson = payload
        };
        const string first = """[{"form":"external"}]""";
        const string second = """[{"form":"hosted"}]""";
        const string expected = """[{"form":"external"},{"form":"hosted"}]""";
        var merged = Assert.Single(EdgeMerge.CollapseBatch([Site(1, second), Site(1, first), Site(1, second)]));
        Assert.Equal(expected, Assert.Single(merged.Evidence).RegistrationJson);
        using (var writes = WriteObserver.Attach(store))
        {
            store.SaveEdges(snapshot, Enumerable.Range(1, count).Select(line => Site(line, second)));
            store.SaveEdges(snapshot, [Site(1, first)]);
            store.SaveEdges(snapshot, [Site(1, second)]);
            Assert.Equal(count, writes.Events.Count(e => e.Table == "edge_sites" && e.Operation == "INSERT"));
            Assert.Single(writes.Events, e => e.Table == "edge_sites" && e.Operation == "UPDATE");
        }
        var connection = WriteObserver.GetStoreConnection(store);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT registration_json FROM edge_sites WHERE start_line = 1 AND registration_json IS NOT NULL";
        Assert.Equal(expected, command.ExecuteScalar());
        using var trace = new StatementTrace(connection);
        trace.Start();
        var page = store.ReadOutgoingPage(snapshot, [owner], ["Registers"]);
        Assert.Equal(2, RegistrationFacts.Visibility(Assert.Single(Assert.Single(page.Groups).Edges)));
        Assert.Single(trace.Statements);
        trace.Clear();
        Assert.Single(store.ReadScopedEvidence(snapshot, owner, [], false).Edges);
        Assert.Single(trace.Statements);
    }
}
