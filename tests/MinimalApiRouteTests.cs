using System.Text.Json;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class MinimalApiRouteTests
{
    internal const string Corpus = "MinimalApis";
    internal const string ProgramPath = "Web/Program.cs";
    private const string Web = SourceGeneratorFixture.WebAssembly;
    internal const string Endpoints = "|Endpoints, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    internal const string Main = "M:Program.{Main}$(System.String[])" + Web;

    private sealed record Route(string Anchor, string Handler, string RouteId, string? TargetId,
        string? SecondRouteId = null, int Order = 0, bool HasRdgInterceptor = true);

    // Design section 6. Runtime handler names for compiler-generated methods use stable prefixes.
    private static readonly Route[] Routes =
    [
        new("""MapGet("/get/{id:int}",""", "Program+<>c.<<Main>$>b__", "route://GET /get/{id:int}", "M:PhaseService.FromLambda(System.Int32)" + Web),
        new("MapPost(post", "Handlers.PostHandler", "route://POST /post/{slug?}", "M:Handlers.PostHandler(System.String)" + Web),
        new("MapPut($\"{stem}{tail}\"", "Handlers.PutHandler", "route://PUT /put/{id:int}", "M:Handlers.PutHandler(System.Int32)" + Web),
        new("MapDelete(dynamicRoute", "Handlers.DeleteHandler", "route://DELETE /?", "M:Handlers.DeleteHandler" + Web),
        new("""MapPatch("/patch", LocalHandler)""", "Program.<<Main>$>g__LocalHandler|", "route://PATCH /patch", "M:PhaseService.FromLocal" + Web),
        new("""MapMethods("/multi",""", "Handlers.DelegateHandler", "route://HEAD /multi", "M:Handlers.DelegateHandler" + Web, "route://OPTIONS /multi", HasRdgInterceptor: false),
        new("""MapMethods("/lower", ["get"]""", "StaticHandlers.LowerHandler", "route://GET /lower", "M:StaticHandlers.LowerHandler" + Web),
        new("""MapGet("/changing", changing)""", "Handlers.SecondChoice", "route://GET /changing", null, HasRdgInterceptor: false),
        new("""Map("/any", (Delegate)""", "Handlers.AnyHandler", "route://ANY /any", "M:Handlers.AnyHandler" + Web),
        new("""MapFallback("/fallback/{*path:nonfile}",""", "Handlers.FallbackHandler", "route://ANY /fallback/{*path:nonfile}", "M:Handlers.FallbackHandler(System.String)" + Web, Order: int.MaxValue),
        new("MapFallback(StaticHandlers.DefaultFallback)", "StaticHandlers.DefaultFallback", "route://ANY /{*path:nonfile}", "M:StaticHandlers.DefaultFallback" + Web, Order: int.MaxValue),
        new("""MapGet("/anon", (Func<int>)delegate""", "Program+<>c.<<Main>$>b__", "route://GET /anon", "M:PhaseService.FromAnonymous" + Web),
        new("""MapGet("/nested",""", "Program+<>c.<<Main>$>b__", "route://GET /nested", "M:PhaseService.Nested(System.Int32)" + Web),
        new("""MapGet("/raw", async context""", "-", "route://GET /raw", "M:PhaseService.Raw" + Web, HasRdgInterceptor: false),
        new("""group.MapGet("/first",""", "Handlers.GroupHandler", "route://GET /group/first", "M:Handlers.GroupHandler" + Web),
        new("""group.MapGet("/", StaticHandlers.GroupRoot)""", "StaticHandlers.GroupRoot", "route://GET /group", "M:StaticHandlers.GroupRoot" + Web),
        new("""group.MapGroup("/nested").MapGet""", "Handlers.NestedHandler", "route://GET /group/nested/{id:int}", "M:Handlers.NestedHandler(System.Int32)" + Web),
        new("EndpointExtensions.BuildGroup(app).MapGet", "Handlers.HelperHandler", "route://GET /helper/leaf", "M:Handlers.HelperHandler" + Web),
        new("EndpointExtensions.Pick(app", "StaticHandlers.PickedHandler", "route://GET /?/picked", "M:StaticHandlers.PickedHandler" + Web),
        new("""Holder.Group.MapGet("/x",""", "StaticHandlers.HeldHandler", "route://GET /?/x", "M:StaticHandlers.HeldHandler" + Web),
        new("app.MapUserEndpoints()", "Handlers.ExtensionHandler", "route://GET /extension", "M:Handlers.ExtensionHandler" + Web, HasRdgInterceptor: false),
        new("""app.MapGroup("/v1").MapLibrary()""", "Endpoints.LibraryHandlers.GetBook", "route://GET /v1/books/{id:int}", "M:Endpoints.LibraryHandlers.GetBook(System.Int32)" + Endpoints, HasRdgInterceptor: false),
        new("""app.MapGroup("/v1").MapLibrary()""", "Endpoints.LibraryHandlers.DeleteBook", "route://DELETE /v1/admin/books/{id:int}", "M:Endpoints.LibraryHandlers.DeleteBook(System.Int32)" + Endpoints, HasRdgInterceptor: false),
        new("""app.MapGroup("/v2/").MapLibrary()""", "Endpoints.LibraryHandlers.GetBook", "route://GET /v2/books/{id:int}", "M:Endpoints.LibraryHandlers.GetBook(System.Int32)" + Endpoints, HasRdgInterceptor: false),
        new("""app.MapGroup("/v2/").MapLibrary()""", "Endpoints.LibraryHandlers.DeleteBook", "route://DELETE /v2/admin/books/{id:int}", "M:Endpoints.LibraryHandlers.DeleteBook(System.Int32)" + Endpoints, HasRdgInterceptor: false),
        new("""LibraryEndpoints.MakeGroup(app, "/made")""", "StaticHandlers.MadeHandler", "route://GET /made/x", "M:StaticHandlers.MadeHandler" + Web),
        new("""endpoints.MapGet("/legacy",""", "StaticHandlers.LegacyHandler", "route://GET /legacy", "M:StaticHandlers.LegacyHandler" + Web),
        new("public int Read(int id)", "ProbeController.Read", "route://GET /mvc/Probe/{id:int}", "M:ProbeController.Read(System.Int32)" + Web, HasRdgInterceptor: false),
        new("public string Ping()", "BaseApiController.Ping", "route://GET /mvc/derived/ping", "M:BaseApiController.Ping" + Web, HasRdgInterceptor: false)
    ];

    [Fact]
    [Trait("Category", "Slow")]
    public void A1_RoutesMatchTheDesignAndRuntimeOracle()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        AssertRuntimeOracle();
        AssertRouteSet(tree.RunIndex("full"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void A2_MinimalApiSitesUseTheRegistrationLine()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var index = tree.RunIndex("full");
        using var store = index.OpenStore();
        var routes = ReadRoutes(index);
        var sites = store.GetEdgeSites(index.Snapshot,
            routes.Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToArray());

        foreach (var (route, anchor) in ExpectedEdges().Where(row => !row.Route.Id.StartsWith("route://GET /mvc/", StringComparison.Ordinal)))
        {
            var edge = RequireRoute(routes, route.Id, route.Target);
            var site = Assert.Single(sites[(edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)]);
            Assert.Equal(ProgramPath, site.DocumentPath);
            Assert.Equal(AnchorLine(tree, anchor), site.StartLine + 1);
        }

        Assert.DoesNotContain(sites.Values.SelectMany(value => value), site =>
            site.DocumentPath is "Web/EndpointExtensions.cs" or "Endpoints/LibraryEndpoints.cs");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void A3_RoutesAreIndependentOfRdg()
    {
        using var enabled = new SourceGeneratorTree(Corpus);
        using var disabled = new SourceGeneratorTree(Corpus);
        disabled.Replace("Web/Web.csproj", "<EnableRequestDelegateGenerator>true", "<EnableRequestDelegateGenerator>false");

        var offIndex = disabled.RunIndex("full");
        var onIndex = enabled.RunIndex("full");
        AssertRouteSet(offIndex);
        AssertRouteSet(onIndex);

        using var onStore = onIndex.OpenStore();
        using var offStore = offIndex.OpenStore();
        var interceptorCalls = FakeEdgePages.ReadOutgoing(onStore, onIndex.Snapshot, Main).Where(IsRdgCall).ToArray();
        var interceptorSites = onStore.GetEdgeSites(onIndex.Snapshot,
            interceptorCalls.Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToArray());
        var programLines = interceptorSites.Values.SelectMany(sites => sites)
            .Where(site => site.DocumentPath == ProgramPath).Select(site => site.StartLine + 1);
        // The SDK's generated InterceptsLocation attributes give these sites.
        var expectedLines = Routes.Where(row => row.HasRdgInterceptor).Select(row => AnchorLine(enabled, row.Anchor));
        Assert.Equal(expectedLines.Order(), programLines.Order());
        Assert.DoesNotContain(FakeEdgePages.ReadOutgoing(offStore, offIndex.Snapshot, Main), IsRdgCall);

        static bool IsRdgCall(EdgeRecord edge) =>
            edge.Kind == "Calls" && edge.Provenance == "compiler_proved" &&
            edge.TargetSymbolId.Contains(";file=Web/~generated/Web/Microsoft.AspNetCore.Http.RequestDelegateGenerator/",
                StringComparison.Ordinal);
    }

    [Fact]
    public void A4_ImpactAndContextIncludeRoutes()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var index = tree.RunIndex("full");

        using var lambda = Impact(index, "M:PhaseService.FromLambda(System.Int32)" + Web);
        var lambdaRows = lambda.RootElement.GetProperty("symbols").EnumerateArray().ToArray();
        AssertImpactRoute(lambda.RootElement, lambdaRows, "route://GET /get/{id:int}");
        var main = Assert.Single(lambdaRows, row => SymbolId(row) == Main);
        Assert.Equal(1, main.GetProperty("depth").GetInt32());

        using var books = Impact(index, "M:Endpoints.LibraryHandlers.GetBook(System.Int32)" + Endpoints);
        var bookRows = books.RootElement.GetProperty("symbols").EnumerateArray().ToArray();
        AssertImpactRoute(books.RootElement, bookRows, "route://GET /v1/books/{id:int}");
        AssertImpactRoute(books.RootElement, bookRows, "route://GET /v2/books/{id:int}");

        using var context = index.Json("context", "--symbol=M:PhaseService.FromLambda(System.Int32)" + Web);
        var contextCallers = context.RootElement.GetProperty("direct_callers").GetProperty("rows").EnumerateArray().ToList();
        Assert.DoesNotContain(contextCallers,
            row => row.GetProperty("relation").GetString() is "Handles" or "RoutesTo");
        var mainCaller = Assert.Single(contextCallers,
            row => row.GetProperty("symbol").GetProperty("symbol_id").GetString() == Main);
        Assert.Equal("Calls", mainCaller.GetProperty("relation").GetString());

        using var anonymous = Impact(index, "M:PhaseService.FromAnonymous" + Web);
        var anonymousRows = anonymous.RootElement.GetProperty("symbols").EnumerateArray().ToArray();
        Assert.Single(anonymousRows, row => SymbolId(row).StartsWith("route://", StringComparison.Ordinal));
        AssertImpactRoute(anonymous.RootElement, anonymousRows, "route://GET /anon");
    }

    internal static int AnchorLine(SourceGeneratorTree tree, string anchor) =>
        Assert.Single(File.ReadLines(Path.Combine(tree.Root, ProgramPath))
            .Select((text, index) => (text, line: index + 1)),
            row => row.text.Contains(anchor, StringComparison.Ordinal)).line;

    internal static string SymbolId(JsonElement row) => row.GetProperty("symbol_id").GetString()!;

    internal static EdgeRecord[] ReadRoutes(GeneratorIndex index)
    {
        using var store = index.OpenStore();
        return store.GetEdges(index.Snapshot).Where(edge => edge.Kind == "RoutesTo").ToArray();
    }

    internal static EdgeRecord RequireRoute(IEnumerable<EdgeRecord> edges, string route, string target)
    {
        var matches = edges.Where(edge => edge.SourceSymbolId == route && edge.TargetSymbolId == target).ToArray();
        Assert.True(matches.Length == 1, $"Expected one RoutesTo edge from {route} to {target}. Found {matches.Length}.");
        var edge = Assert.Single(matches);
        Assert.Equal("framework_derived", edge.Provenance);
        return edge;
    }

    private static JsonDocument Impact(GeneratorIndex index, string symbol) =>
        index.Json("impact", $"--symbol={symbol}", "--direction=upstream", "--limit=100");

    private static void AssertImpactRoute(JsonElement response, JsonElement[] rows, string id)
    {
        var matches = rows.Where(row => SymbolId(row) == id).ToArray();
        Assert.True(matches.Length == 1,
            $"Expected one upstream impact row for {id}. Actual symbols: {string.Join(", ", rows.Select(SymbolId))}.");
        var route = Assert.Single(matches);
        Assert.Equal(1, route.GetProperty("depth").GetInt32());
        var hop = Assert.Single(ImpactJson.WitnessHops(response, route));
        Assert.Equal("RoutesTo", hop.GetProperty("edge_kind").GetString());
        Assert.Equal("framework_derived", hop.GetProperty("provenance").GetString());
    }

    private static IEnumerable<((string Id, string Target) Route, string Anchor)> ExpectedEdges() =>
        Routes.Where(row => row.TargetId != null)
            .SelectMany(row => RouteIds(row).Select(id => ((id, row.TargetId!), row.Anchor)));

    private static string[] RouteIds(Route row) =>
        row.SecondRouteId is { } second ? [row.RouteId, second] : [row.RouteId];

    private static void AssertRouteSet(GeneratorIndex index)
    {
        var actual = ReadRoutes(index);
        Assert.Equal(ExpectedEdges().Select(row => row.Route).Order(),
            actual.Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId)).Order());
        Assert.All(actual, edge => Assert.Equal("framework_derived", edge.Provenance));
    }

    private static void AssertRuntimeOracle()
    {
        using var tree = new SourceGeneratorTree(Corpus);
        var (exitCode, stdout, stderr) = TestProcess.Run("dotnet",
            ["run", "--project", Path.Combine(tree.Root, "Web"), "--no-restore",
                "-p:EnableRequestDelegateGenerator=false", "--", "--lurp-endpoints"],
            TimeSpan.FromMinutes(2),
            new Dictionary<string, string> { ["XDG_DATA_HOME"] = tree.NewCache(), ["LURP_OUTPUT_DIR"] = tree.NewCache() },
            ["LURP_MINIMAL_API_ROUTE"]);
        Assert.True(exitCode == 0, $"Oracle exit {exitCode}\n{stdout}\n{stderr}");

        var remaining = Routes.ToList();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            Assert.Equal(4, fields.Length);
            var matches = remaining.Where(row => MatchesOracle(row, fields)).ToArray();
            Assert.True(matches.Length == 1, $"Expected one oracle row for {line}. Found {matches.Length}.");
            remaining.Remove(Assert.Single(matches));
        }

        Assert.Empty(remaining);
    }

    private static bool MatchesOracle(Route row, string[] fields)
    {
        var parts = RouteIds(row).Select(id => id["route://".Length..].Split(' ', 2)).ToArray();
        var expectedMethods = parts.Select(part => part[0] == "ANY" ? "*" : part[0]).Order(StringComparer.Ordinal);
        var actualMethods = fields[1].Split(',').Select(method => method.ToUpperInvariant()).Order(StringComparer.Ordinal);
        var expectedSegments = parts[0][1].Trim('/').Split('/');
        var actualSegments = fields[0].Trim('/').Split('/');
        return expectedMethods.SequenceEqual(actualMethods)
            && expectedSegments.Length == actualSegments.Length
            && expectedSegments.Zip(actualSegments).All(pair =>
                pair.First == "?" ? pair.Second.Length > 0 : pair.First == pair.Second)
            && (row.Handler.Contains("<<Main>$>", StringComparison.Ordinal)
                ? fields[2].StartsWith(row.Handler, StringComparison.Ordinal)
                : fields[2] == row.Handler)
            && int.TryParse(fields[3], out var order) && order == row.Order;
    }
}
