using System.Text.Json;
using Lurp.Storage;
using static Lurp.Tests.MinimalApiRouteTests;

namespace Lurp.Tests;

public sealed class MinimalApiActivationTests
{
    private const string Web = SourceGeneratorFixture.WebAssembly;

    [Fact]
    public void A5_FrameworkActivatesTheTwoRegisteredFilters()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var index = tree.RunIndex("full");
        using var candidates = index.Json("dead-candidates", "--limit=200");
        using var store = index.OpenStore();

        var filters = new[]
        {
            (Type: "AuditFilter", Anchor: ".AddEndpointFilter<AuditFilter>()"),
            (Type: "GroupFilter", Anchor: ".AddEndpointFilter<GroupFilter>()")
        };
        var filterMembers = filters.SelectMany(filter => FilterEdges(filter.Type)
            .Where(edge => edge.Kind == "Calls").Select(edge => edge.Target)).ToHashSet(StringComparer.Ordinal);
        var rows = CandidateRows(candidates).ToArray();
        var total = candidates.RootElement.GetProperty("dead_count").GetInt32()
            + candidates.RootElement.GetProperty("uncertain_count").GetInt32()
            + candidates.RootElement.GetProperty("unresolved_count").GetInt32();
        Assert.Equal(total, rows.Length);
        var reported = rows.Where(row => filterMembers.Contains(SymbolId(row)))
            .Select(row => $"{SymbolId(row)} {Verdict(row)}").ToArray();
        Assert.True(reported.Length == 0, "Registered filter members appear in dead-candidates. " + string.Join("; ", reported));

        var edges = FakeEdgePages.ReadOutgoing(store, index.Snapshot, Main);
        foreach (var filter in filters)
        {
            foreach (var (kind, target) in FilterEdges(filter.Type))
            {
                var edge = Assert.Single(edges, edge => edge.TargetSymbolId == target && edge.Kind == kind);
                Assert.Equal("framework_derived", edge.Provenance);
                var sites = store.GetEdgeSites(index.Snapshot, [(Main, target, kind)]);
                var site = Assert.Single(Assert.Single(sites).Value);
                Assert.Equal(ProgramPath, site.DocumentPath);
                Assert.Equal(AnchorLine(tree, filter.Anchor), site.StartLine + 1);
            }
        }
    }

    [Fact]
    public void A6_MvcActivationNamesOnlyConcreteControllersWithRoutes()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var index = tree.RunIndex("full");
        using var candidates = index.Json("dead-candidates", "--include-public", "--limit=200");

        AssertCandidate(candidates, "T:DerivedController" + Web, "uncertain_dead/framework_convention");
        AssertCandidate(candidates, "M:DerivedController.#ctor(Microsoft.Extensions.Logging.ILoggerFactory)" + Web,
            "uncertain_dead/framework_convention");
        Assert.Equal(new[] { "T:DerivedController" + Web, "T:ProbeController" + Web }, ActivationIds(index));
    }

    [Fact]
    public void A6_ImplicitConstructorDoesNotHideMvcActivation()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var source = File.ReadAllText(Path.Combine(tree.Root, ProgramPath));
        var lineEnding = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        tree.Replace(ProgramPath, """
            [Route("mvc/derived")]
            public class DerivedController : BaseApiController
            {
                public DerivedController(ILoggerFactory loggerFactory)
                {
                    ArgumentNullException.ThrowIfNull(loggerFactory);
                }
            }
            """.ReplaceLineEndings(lineEnding), """
            [Route("mvc/derived-implicit")]
            public class ImplicitCtorController : BaseApiController { }
            """.ReplaceLineEndings(lineEnding));
        var index = tree.RunIndex("full");
        using var candidates = index.Json("dead-candidates", "--include-public", "--limit=200");

        AssertCandidate(candidates, "T:ImplicitCtorController" + Web, "uncertain_dead/framework_convention");
        Assert.Equal(new[] { "T:ImplicitCtorController" + Web, "T:ProbeController" + Web }, ActivationIds(index));
    }

    [Fact]
    public void A7_StaticHandlerDoesNotActivateItsDeclaringType()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        using var candidates = tree.RunIndex("full").Json("dead-candidates", "--limit=200");
        AssertCandidate(candidates, "M:StaticHandlers.#ctor(System.Int32)" + Web, "proved_dead/no_incoming_live_edges");
    }

    private static (string Kind, string Target)[] FilterEdges(string filter) =>
    [
        ("Constructs", $"T:{filter}" + Web),
        ("Calls", $"M:{filter}.#ctor(Microsoft.Extensions.Logging.ILoggerFactory)" + Web),
        ("Calls", $"M:{filter}.InvokeAsync(Microsoft.AspNetCore.Http.EndpointFilterInvocationContext,Microsoft.AspNetCore.Http.EndpointFilterDelegate)" + Web)
    ];

    private static JsonElement.ArrayEnumerator CandidateRows(JsonDocument candidates) =>
        candidates.RootElement.GetProperty("candidates").EnumerateArray();

    private static string Verdict(JsonElement candidate) =>
        $"{candidate.GetProperty("status").GetString()}/{candidate.GetProperty("reason").GetString()}";

    private static void AssertCandidate(JsonDocument candidates, string id, string verdict)
    {
        var row = Assert.Single(CandidateRows(candidates), row => SymbolId(row) == id);
        Assert.Equal(verdict, Verdict(row));
    }

    private static string[] ActivationIds(GeneratorIndex index)
    {
        using var store = index.OpenStore();
        var rows = store.GetAnnotations(index.Snapshot).Where(row => row.Kind == "framework_activation").ToArray();
        Assert.All(rows, row =>
        {
            Assert.Equal("mvc_controller", row.Value);
            Assert.Equal(ProgramPath, row.DocumentPath);
        });
        return rows.Select(row => row.SymbolId).Order(StringComparer.Ordinal).ToArray();
    }
}
