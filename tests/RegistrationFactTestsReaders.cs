using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class RegistrationFactTestsReaders : IntegrationTestBase
{
    private async Task<string> IndexAsync()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Types.cs"] = "namespace N; public class A { } public class B { }",
            ["First.cs"] = """
                using Microsoft.Extensions.DependencyInjection;
                namespace N;
                public static class First
                {
                    public static void Setup(IServiceCollection services)
                    {
                        services.AddSingleton<A>(_ => { return new A(); });
                        services.AddSingleton<A>(_ => { return new A(); });
                        services.AddLogging();
                        UseErrorHandling();
                    }
                    public static void UseErrorHandling() { }
                }
                """,
            ["Other.cs"] = """
                using Microsoft.Extensions.DependencyInjection;
                namespace N;
                public static class Other
                {
                    public static void Setup(IServiceCollection services) =>
                        services.AddSingleton<B>(_ => { return new B(); });
                }
                """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);
        return await RunFullIndexAsync(DbPath);
    }

    [Fact]
    public async Task CrossJoin()
    {
        var snapshot = await IndexAsync();
        using var store = OpenStore(DbPath);
        var rows = store.GetEdgesByKind(snapshot, "Registers");
        var a = Assert.Single(rows, e => e.SourceSymbolId.StartsWith("T:N.A|", StringComparison.Ordinal));
        var b = Assert.Single(rows, e => e.SourceSymbolId.StartsWith("T:N.B|", StringComparison.Ordinal));
        Assert.Equal("runtime_unknown", a.Provenance);
        Assert.Equal("runtime_unknown", b.Provenance);
        Assert.NotEqual(a.SourceDocumentPath, b.SourceDocumentPath);
        var scoped = store.ReadScopedEvidence(snapshot, a.SourceSymbolId, [], false);
        Assert.DoesNotContain(scoped.Edges, e => e.SourceSymbolId == b.SourceSymbolId);
        var owner = Assert.Single(rows, e => e.SourceSymbolId.StartsWith("M:N.First.Setup(", StringComparison.Ordinal));
        Assert.Contains(store.GetEdges(snapshot), e => e.SourceSymbolId == owner.SourceSymbolId && e.TargetSymbolId == a.SourceSymbolId);
        Assert.Equal(2, scoped.Edges.Count(e => e.Kind == "Registers"));
        Assert.Contains(scoped.Edges, e => e.SourceSymbolId == owner.SourceSymbolId && e.TargetSymbolId == owner.SourceSymbolId);
        var marker = Assert.Single(scoped.Edges, e => e.Kind == "Registers" && e.SourceIsRoot);
        Assert.Equal(a.SourceSymbolId, marker.TargetSymbolId);
        Assert.Equal(a.SourceSymbolId, marker.SourceSymbolId);
        Assert.DoesNotContain(rows, edge => edge.TargetSymbolId == "runtime:unknown");
    }

    [Fact]
    public async Task CallsOnlyTaint()
    {
        var snapshot = await IndexAsync();
        using var store = OpenStore(DbPath);
        var call = Assert.Single(store.GetEdgesByKind(snapshot, "Calls"),
            e => e.TargetSymbolId.StartsWith("M:N.First.UseErrorHandling|", StringComparison.Ordinal));
        var rows = store.GetEdgesByKind(snapshot, "Registers");
        Assert.Contains(rows, e => e.SourceSymbolId == call.SourceSymbolId && e.Provenance == "runtime_unknown");
        Assert.DoesNotContain(rows, e => e.TargetSymbolId == call.TargetSymbolId);
        ContextCapsule Capsule(string id) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, id, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 2), store, store);
        var targetCapsule = Capsule(call.TargetSymbolId);
        Assert.Empty(targetCapsule.RegisteredImplementations.Rows);
        Assert.DoesNotContain(targetCapsule.OmittedTiers,
            entry => entry.Category == "registered_implementations" && entry.Reason == "unmodeled_construct");
        var sourceCapsule = Capsule(call.SourceSymbolId);
        Assert.Contains(sourceCapsule.OmittedTiers,
            entry => entry.Category == "registered_implementations" && entry.Reason == "unmodeled_construct");
    }

    [Fact]
    public async Task NoSinkProducer()
    {
        var snapshot = await IndexAsync();
        using var store = OpenStore(DbPath);
        var rows = store.GetEdgesByKind(snapshot, "Registers");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(row.SourceSymbolId, row.TargetSymbolId));
        using var command = WriteObserver.GetStoreConnection(store).CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE node_id = 'runtime:unknown'";
        Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = """
            SELECT registration_json, source_symbol_id, document_path FROM edge_sites JOIN edges USING(edge_id)
            WHERE kind = 'Registers' ORDER BY document_path, start_line
            """;
        using var reader = command.ExecuteReader();
        var forms = new List<string>();
        while (reader.Read())
        {
            using var json = System.Text.Json.JsonDocument.Parse(reader.GetString(0));
            var descriptor = Assert.Single(json.RootElement.EnumerateArray());
            var form = descriptor.GetProperty("form").GetString()!;
            forms.Add(form);
            Assert.Equal(reader.GetString(1), descriptor.GetProperty(form == "external" ? "owner_id" : "service_id").GetString());
            Assert.Null(descriptor.GetProperty("implementation_id").GetString());
            Assert.StartsWith("M:Microsoft.Extensions.DependencyInjection.", descriptor.GetProperty("method_id").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal(["factory_unknown", "factory_unknown", "external", "factory_unknown"], forms);
    }
}
