using Lurp.Storage;
using Xunit.Abstractions;
using static Lurp.Tests.MinimalApiRouteTests;

namespace Lurp.Tests;

public sealed class MinimalApiIncrementalTests(ITestOutputHelper output)
{
    private const string Program = ProgramPath;
    private const string Library = "Endpoints/LibraryEndpoints.cs";
    private const string GetBook = "M:Endpoints.LibraryHandlers.GetBook(System.Int32)" + Endpoints;
    private const string DeleteBook = "M:Endpoints.LibraryHandlers.DeleteBook(System.Int32)" + Endpoints;
    // MinimalApisFallback/Endpoints sets GenerateAssemblyInfo=false, so the compiler gives it version 0.0.0.0.
    private const string ReadItem =
        "M:Endpoints.Facade.ReadItem|Endpoints, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";

    [Fact]
    public void A9_RootEditReplacesLibraryRoutes()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var before = tree.RunIndex("full");
        var original = ReadRoutes(before);

        tree.Replace(Program, """MapGroup("/v1")""", """MapGroup("/v3")""");
        var incremental = tree.RunIndex("incremental", before);
        var edited = ReadRoutes(incremental);

        RequireRoute(original, "route://GET /v1/books/{id:int}", GetBook);
        RequireRoute(original, "route://DELETE /v1/admin/books/{id:int}", DeleteBook);
        RequireRoute(edited, "route://GET /v3/books/{id:int}", GetBook);
        RequireRoute(edited, "route://DELETE /v3/admin/books/{id:int}", DeleteBook);
        Assert.DoesNotContain(edited, edge => edge.SourceSymbolId.Contains(" /v1/", StringComparison.Ordinal));
        AssertParity(incremental, tree.RunIndex("full"));
    }

    [Fact]
    public void A10_LibraryBodyEditReextractsTheWebRoutes()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var before = tree.RunIndex("full");
        tree.Replace(Library, "/books/{id:int}", "/volumes/{id:int}");
        var incremental = tree.RunIndex("incremental", before);
        var routes = ReadRoutes(incremental);
        output.WriteLine(incremental.Log);

        RequireRoute(routes, "route://GET /v1/volumes/{id:int}", GetBook);
        RequireRoute(routes, "route://GET /v2/volumes/{id:int}", GetBook);
        Assert.DoesNotContain(routes, edge => edge.TargetSymbolId == GetBook &&
            edge.SourceSymbolId.Contains("/books/", StringComparison.Ordinal));
        Assert.Contains($"Changed: {Library}", incremental.Log, StringComparison.Ordinal);
        Assert.Matches(@"2 affected: (Endpoints, Web|Web, Endpoints)\b", incremental.Log);
        AssertParity(incremental, tree.RunIndex("full"));
    }

    [Fact]
    public void A10_ClosureFallbackReextractsTheDependentWebProject()
    {
        using var tree = new SourceGeneratorTree("MinimalApisFallback");
        var before = tree.RunIndex("full");
        tree.Replace("Endpoints/Leaf.cs", "/before", "/after");
        var incremental = tree.RunIndex("incremental", before);
        var edited = ReadRoutes(incremental);
        output.WriteLine(incremental.Log);

        Assert.Equal("closure_fallback_project_scope", Assert.Single(incremental.ReadStrings("""
            SELECT step_name FROM snapshot_timings
            WHERE snapshot_id = @snapshot AND step_name IN
                ('closure_fallback_project_scope', 'closure_widened_declaration_change');
            """)));

        var webAffected = System.Text.RegularExpressions.Regex.IsMatch(incremental.Log,
            @"2 affected: (Endpoints, Web|Web, Endpoints)\b");
        var afterRoute = edited.Any(edge => edge.SourceSymbolId == "route://GET /after/item" &&
            edge.TargetSymbolId == ReadItem);
        Assert.True(webAffected && afterRoute,
            $"Expected Web to be affected and to have route://GET /after/item. Web affected: {webAffected}. Route found: {afterRoute}.");
        RequireRoute(ReadRoutes(before), "route://GET /before/item", ReadItem);
        RequireRoute(edited, "route://GET /after/item", ReadItem);
        Assert.DoesNotContain(edited, edge => edge.SourceSymbolId == "route://GET /before/item");

        var full = tree.RunIndex("full");
        Assert.Equal(WebRoutes(full), WebRoutes(incremental));
        AssertParity(incremental, full);
    }

    [Fact]
    public void A11_HandlerBodyEditReplacesTheTarget()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var before = tree.RunIndex("full");
        tree.Replace(Program, "PhaseService.FromLambda(id)", "PhaseService.Nested(id)");
        var incremental = tree.RunIndex("incremental", before);
        var routes = ReadRoutes(incremental);
        const string route = "route://GET /get/{id:int}";
        const string oldTarget = "M:PhaseService.FromLambda(System.Int32)" + SourceGeneratorFixture.WebAssembly;

        RequireRoute(routes, route, "M:PhaseService.Nested(System.Int32)" + SourceGeneratorFixture.WebAssembly);
        RequireRoute(ReadRoutes(before), route, oldTarget);
        Assert.DoesNotContain(routes, edge => edge.SourceSymbolId == route && edge.TargetSymbolId == oldTarget);
        AssertParity(incremental, tree.RunIndex("full"));
    }

    private static IEnumerable<(string Source, string Target, string Kind, string Provenance)> EdgeKeys(
        IEnumerable<EdgeRecord> edges) =>
        edges.Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance)).Order();

    private static IEnumerable<(string Source, string Target, string Kind, string Provenance)> WebRoutes(GeneratorIndex index) =>
        EdgeKeys(ReadRoutes(index).Where(edge => edge.SourceDocumentPath == Program));

    private static void AssertParity(GeneratorIndex incremental, GeneratorIndex full)
    {
        using var incrementalStore = incremental.OpenStore();
        using var fullStore = full.OpenStore();
        Assert.Equal(EdgeKeys(fullStore.GetEdges(full.Snapshot)), EdgeKeys(incrementalStore.GetEdges(incremental.Snapshot)));
        Assert.Equal(SnapshotAssertions.ReadEdgeSites(full.DbPath, full.Snapshot),
            SnapshotAssertions.ReadEdgeSites(incremental.DbPath, incremental.Snapshot));
        Assert.Equal(AnnotationKeys(fullStore, full.Snapshot), AnnotationKeys(incrementalStore, incremental.Snapshot));

        static IEnumerable<(string, string, string, string?)> AnnotationKeys(SqliteIndexStore store, string snapshot) =>
            store.GetAnnotations(snapshot).Select(row => (row.SymbolId, row.Kind, row.Value, row.DocumentPath)).Order();
    }
}
