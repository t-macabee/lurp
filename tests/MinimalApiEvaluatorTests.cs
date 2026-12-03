using Lurp.Adapters;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests;

public sealed class MinimalApiEvaluatorTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        OperatingSystem.IsLinux() ? "/var/tmp" : Path.GetTempPath(), $"lurp-minimal-evaluator-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => TestDatabase.DeleteDirectory(_root);

    [Fact]
    public async Task A12_ReadsTemplatesVerbsAndHandlers()
    {
        var routes = (await Extract("""
            public static class Setup
            {
                static readonly string Prefix = "/readonly/";
                static readonly string[] Verbs = ["get", HttpMethods.Head];
                static readonly string Cycle = Next;
                static readonly string Next = Cycle;
                static string Handler() => "";
                static string Other() => "";
                public static void Register(WebApplication app)
                {
                    var local = Prefix;
                    var group = app.MapGroup(local).WithTags("tag");
                    Func<string> saved = Handler;
                    group.MapGet("~/tilde/", saved);
                    app.MapGet($"/{nameof(Handler)}", (Delegate)Handler);
                    app.MapMethods("/spread", [..Verbs, "get", Environment.GetEnvironmentVariable("VERB")!], Handler);
                    app.MapMethods("/null", [null!, " "], Handler);
                    app.MapMethods("/unknown", Array.ConvertAll(Verbs, value => value), Handler);
                    app.MapMethods("/empty", [], Handler);
                    app.MapMethods("/empty-array", Array.Empty<string>(), Handler);
                    app.MapMethods("/array", new[] { "patch" }, Handler);
                    app.Map(RoutePatternFactory.Parse("/pattern"), (Delegate)Handler);
                    app.MapGroup(RoutePatternFactory.Parse("/prefix")).MapGet("/pattern", Handler);
                    app.MapFallback(Handler);
                    app.MapGroup("/none").MapGet("/unresolved", Changing());
                    app.MapGet(Cycle, Handler);
                    Func<string> changed = Handler;
                    changed = Other;
                    app.MapGet("/changed", changed);
                }
                static Func<string> Changing() => Handler;
            }
            """)).Routes;
        string[] expected =
        {
            "route://? /null", "route://? /spread", "route://? /unknown", "route://ANY /?", "route://ANY /{*path:nonfile}",
            "route://GET /?", "route://GET /?/pattern", "route://GET /Handler", "route://GET /readonly/~/tilde",
            "route://GET /spread", "route://HEAD /spread", "route://PATCH /array"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), routes);
    }

    [Fact]
    public async Task A12_UsesOnlyInitializersWithoutOtherWrites()
    {
        var routes = (await Extract("""
            public static class Setup
            {
                static RouteGroupBuilder Field = null!;
                static string Handler() => "";
                static void Write(ref RouteGroupBuilder value) {}
                public static void Register(WebApplication app)
                {
                    var compound = "/old";
                    compound += "/new";
                    app.MapGet(compound, Handler);
                    string? coalesce = "/old";
                    coalesce ??= "/new";
                    app.MapGet(coalesce, Handler);

                    var group = app.MapGroup("/old");
                    ref var alias = ref group;
                    group.MapGet("/alias", Handler);
                    var original = app.MapGroup("/readonly");
                    ref readonly var readOnlyAlias = ref original;
                    readOnlyAlias.MapGet("/alias", Handler);
                    var byRef = app.MapGroup("/ref");
                    Write(ref byRef);
                    byRef.MapGet("/ref", Handler);
                    RouteGroupBuilder noInitializer;
                    noInitializer = app.MapGroup("/old");
                    noInitializer.MapGet("/assignment", Handler);
                    Field.MapGet("/field", Handler);
                    app.UseEndpoints(endpoints => endpoints.MapGet("/legacy", Handler));
                }
            }
            """)).Routes;
        string[] expected =
        {
            "route://GET /?", "route://GET /?/alias", "route://GET /?/assignment",
            "route://GET /?/field", "route://GET /?/ref", "route://GET /legacy", "route://GET /readonly/alias"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), routes);
    }

    [Fact]
    public async Task A12_UsesStaticDispatchAndChecksEveryReturn()
    {
        var routes = (await Extract("""
            public class Base
            {
                public virtual RouteGroupBuilder Group(WebApplication app) => app.MapGroup("/base");
            }
            public class Open : Base
            {
                public override RouteGroupBuilder Group(WebApplication app) => app.MapGroup("/open");
            }
            public class Closed : Base
            {
                public sealed override RouteGroupBuilder Group(WebApplication app) => app.MapGroup("/closed");
            }
            public sealed class Final : Base
            {
                public override RouteGroupBuilder Group(WebApplication app) => app.MapGroup("/final");
            }
            public static partial class Setup
            {
                private static partial RouteGroupBuilder Group(WebApplication app, string prefix);
                private static partial RouteGroupBuilder Group(WebApplication app, string name) => app.MapGroup(name);
                static RouteGroupBuilder Recursive(WebApplication app) => Recursive(app);
                static RouteGroupBuilder Choice(WebApplication app, bool choose)
                {
                    if (choose) return app.MapGroup("/same");
                    return app.MapGroup("/same");
                }
                static RouteGroupBuilder Nested(WebApplication app)
                {
                    Func<RouteGroupBuilder> unused = () => app.MapGroup("/unused");
                    return app.MapGroup("/nested");
                }
                static string Handler() => "";
                public static void Register(WebApplication app, Open open, Closed closed, Final final)
                {
                    open.Group(app).MapGet("/open", Handler);
                    closed.Group(app).MapGet("/sealed-override", Handler);
                    final.Group(app).MapGet("/sealed-class", Handler);
                    Group(prefix: "/partial", app: app).MapGet("/leaf", Handler);
                    Recursive(app).MapGet("/cycle", Handler);
                    Choice(app, false).MapGet("/returns", Handler);
                    Nested(app).MapGet("/lambda-boundary", Handler);
                }
            }
            """)).Routes;
        string[] expected =
        {
            "route://GET /?/cycle", "route://GET /?/open", "route://GET /closed/sealed-override",
            "route://GET /final/sealed-class", "route://GET /nested/lambda-boundary",
            "route://GET /partial/leaf", "route://GET /same/returns"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), routes);
    }

    [Fact]
    public async Task A12_MapsOnlyBoundDeferredCallsAndFollowsLocalHandlers()
    {
        var routes = (await Extract("""
            public interface ISetup
            {
                void Add(IEndpointRouteBuilder group);
            }
            public class Setup : ISetup
            {
                public virtual void Add(IEndpointRouteBuilder group) => group.MapGet("/virtual", Handler);
                static string Handler() => "";
                public static void UncalledApp(WebApplication app) => app.MapGet("/app", Handler);
                public static void UncalledGroup(IEndpointRouteBuilder group) => group.MapGet("/uncalled", Handler);
                static void Generic<T>(T group, string pattern, Func<string> handler) where T : IEndpointRouteBuilder
                    => group.MapGet(pattern, handler);
                static void Forward(IEndpointRouteBuilder group)
                {
                    Generic(handler: Handler, pattern: "/generic", group: group);
                    Forward(group);
                }
                public static void Register(WebApplication app, ISetup dispatch, Setup instance)
                {
                    Forward(app.MapGroup("/bound"));
                    app.MapGroup("/ext").AddFromBlock("/block");
                    dispatch.Add(app);
                    instance.Add(app);

                    app.MapGet("/handler", Local);
                    string Local() => Other();
                    string Other() => Environment.TickCount == 0 ? Local() : Handler();
                }
            }
            public static class Extensions
            {
                static string Handler() => "";
                extension(IEndpointRouteBuilder group)
                {
                    public void AddFromBlock(string pattern) => group.MapGet(pattern, Handler);
                }
            }
            """)).Routes;
        string[] expected =
        {
            "route://GET /app", "route://GET /bound/generic", "route://GET /ext/block", "route://GET /handler"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), routes);
    }

    [Fact]
    public async Task A12_BindsExtensionReceiverForStaticCalls()
    {
        var routes = (await Extract("""
            public static class Setup
            {
                public static void Register(WebApplication app)
                {
                    Extensions.MapExt(app.MapGroup("/static-ext"), "/s");
                    app.MapGroup("/ext").MapExt("/instance");
                }
            }
            public static class Extensions
            {
                static string Handler() => "";
                extension(IEndpointRouteBuilder group)
                {
                    public void MapExt(string pattern) => group.MapGet(pattern, Handler);
                }
            }
            """)).Routes;
        string[] expected =
        {
            "route://GET /ext/instance", "route://GET /static-ext/s"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), routes);
    }

    [Fact]
    public async Task A12_LimitsReturnEvaluationInliningAndHandlerTraversal()
    {
        var chain = string.Join("\n", Enumerable.Range(0, 80).Select(index => $"""
            static RouteGroupBuilder Group{index}(WebApplication app) => Group{index + 1}(app);
            static void Map{index}(IEndpointRouteBuilder group) => Map{index + 1}(group);
            """));
        var locals = string.Join("\n", Enumerable.Range(0, 80).Select(index =>
            $"string Local{index}() => Local{index + 1}();"));
        var routes = (await Extract($$"""
            public static class Setup
            {
                static string Handler() => "";
                {{chain}}
                static RouteGroupBuilder Group80(WebApplication app) => app.MapGroup("/deep");
                static void Map80(IEndpointRouteBuilder group) => group.MapGet("/too-deep", Handler);
                public static void Register(WebApplication app)
                {
                    Group0(app).MapGet("/leaf", Handler);
                    Map0(app);
                    app.MapGet("/local", Local0);
                    {{locals}}
                    string Local80() => Handler();
                }
            }
            """)).Routes;
        Assert.Equal(["route://GET /?/leaf", "route://GET /local"], routes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A12_LargeGroupBodyDegradesToUnknownAndKeepsTheHandler()
    {
        var statements = string.Concat(Enumerable.Repeat("Environment.GetEnvironmentVariable(\"IGNORE\");\n", 4200));
        var routes = (await Extract($$"""
            public static class Setup
            {
                static RouteGroupBuilder Group(WebApplication app)
                {
                    {{statements}}
                    return app.MapGroup("/past-the-budget");
                }
                static string Handle() => "";
                public static void Register(WebApplication app) => Group(app).MapGet("/item", Handle);
            }
            """)).Routes;
        Assert.Equal("route://GET /?/item", Assert.Single(routes));
    }

    [Fact]
    public async Task A12_ConcreteControllerWithoutActionsHasNoRoute()
    {
        var extraction = await Extract("""
            [Microsoft.AspNetCore.Mvc.Route("empty")]
            public class EmptyController : Microsoft.AspNetCore.Mvc.ControllerBase
            {
                [Microsoft.AspNetCore.Mvc.NonAction]
                public string Helper() => "";
            }
            """);
        Assert.Empty(extraction.Routes);
        Assert.Empty(extraction.Annotations);
    }

    [Fact]
    public async Task A12_BindsLocalFunctionParametersAtEachCall()
    {
        var extraction = await Extract("""
            public static class Setup
            {
                static string Handler() => "";
                public static void Helper(IEndpointRouteBuilder e)
                {
                    void Local(IEndpointRouteBuilder x) => x.MapGet("/local", Handler);
                    Local(e);
                }
                public static void Register(WebApplication app) => Helper(app.MapGroup("/g"));
            }
            """);
        Assert.Equal(["route://GET /g/local"], extraction.Routes);
    }

    [Fact]
    public async Task A12_FollowsCapturingLocalFunctionBodies()
    {
        var extraction = await Extract("""
            public static class Setup
            {
                static string Handler() => "";
                public static void Capture(IEndpointRouteBuilder e)
                {
                    void L() => e.MapGet("/cap", Handler);
                    L();
                }
                public static void Register(WebApplication app) => Capture(app.MapGroup("/c"));
            }
            """);
        Assert.Equal(["route://GET /c/cap"], extraction.Routes);
    }

    // D4, D6: a local function reads captured values of the body that declares it, and its own
    // parameters bind at each call. Hand derivation: Capture gets "/c" and L binds p = "/a", so the
    // route is /c/a at the Register call. Register binds g = "/g" and p = "/b", so the route is /g/b.
    [Fact]
    public async Task A12_LocalFunctionReadsCapturedValuesAndItsParameters()
    {
        var extraction = await Extract("""
            public static class Setup
            {
                static string Handler() => "";
                public static void Capture(IEndpointRouteBuilder e)
                {
                    void L(string p) => e.MapGet(p, Handler);
                    L("/a");
                }
                public static void Register(WebApplication app)
                {
                    Capture(app.MapGroup("/c"));
                    var g = app.MapGroup("/g");
                    void M(string p) => g.MapGet(p, Handler);
                    M("/b");
                }
            }
            """);
        Assert.Equal(["route://GET /c/a", "route://GET /g/b"], extraction.Routes);
    }

    // D4: the definition part of a partial method can hold a parameter default and no body.
    // The inlined body is the implementation part, in either source order of the two parts.
    // Hand derivation: p takes its default "/d".
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A12_InlinesThePartialImplementationWhenTheDefinitionHasADefault(bool definitionFirst)
    {
        const string definition = """static partial void Map(IEndpointRouteBuilder e, string p = "/d");""";
        const string implementation = "static partial void Map(IEndpointRouteBuilder e, string p) { e.MapGet(p, Handler); }";
        var (first, second) = definitionFirst ? (definition, implementation) : (implementation, definition);
        var extraction = await Extract($$"""
            public static partial class Setup
            {
                static string Handler() => "";
                {{first}}
                {{second}}
                public static void Register(WebApplication app) => Map(app.MapGroup("/g"));
            }
            """);
        Assert.Equal(["route://GET /g/d"], extraction.Routes);
    }

    // D5: every solution target of an anonymous handler gets an edge, however large the handler.
    // Target is the only solution target, so the route exists only when the walk reaches it.
    [Fact]
    public async Task A12_KeepsTheTargetsOfALargeHandler()
    {
        var statements = string.Concat(Enumerable.Repeat("Environment.GetEnvironmentVariable(\"IGNORE\");\n", 1500));
        var extraction = await Extract($$"""
            public static class Setup
            {
                static string Target() => "";
                public static void Register(WebApplication app) => app.MapGet("/big", () =>
                {
                    {{statements}}
                    return Target();
                });
            }
            """);
        Assert.Equal(["route://GET /big"], extraction.Routes);
    }

    [Fact]
    public void A12_FollowsPrivateTransitiveReferenceAndLocatesFileScopedHandler()
    {
        var solution = Write("Routes.slnx", """
            <Solution>
              <Project Path="Web/Web.csproj" />
              <Project Path="Middle/Middle.csproj" />
              <Project Path="Leaf/Leaf.csproj" />
            </Solution>
            """);
        Write("Web/Web.csproj", Project("""<ProjectReference Include="../Middle/Middle.csproj" />"""));
        Write("Middle/Middle.csproj", Project("""<ProjectReference Include="../Leaf/Leaf.csproj" PrivateAssets="all" />"""));
        Write("Leaf/Leaf.csproj", Project(""));
        Write("Web/Routes.cs", """
            using Microsoft.AspNetCore.Builder;
            public static class Setup
            {
                public static void Register(WebApplication app) => Facade.Add(app);
            }
            """);
        Write("Middle/Routes.cs", """
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            public static class Facade
            {
                private static WebApplication App = null!;
                public static void Add(IEndpointRouteBuilder group)
                {
                    Library.Add(group);
                    Library.Add(App.MapGroup("/fixed"));
                }
            }
            """);
        Write("Leaf/Routes.cs", """
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            public static class Library
            {
                private static readonly string Prefix = "/library";
                public static void Add(IEndpointRouteBuilder builder)
                    => builder.MapGroup(Prefix).MapGet("/item", () => Scoped.Handle());
            }
            file static class Scoped
            {
                public static string Handle() => "";
            }
            """);

        TestProcess.RestoreSolution(solution);
        var cache = Directory.CreateDirectory(Path.Combine(_root, "cache")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(_root, "output")).FullName;
        var (exitCode, stdout, stderr) = SourceGeneratorTree.Command("index", output, cache,
            $"--solution={solution}", "--strategy=full", "--skip-analyzers");
        Assert.True(exitCode == 0, stdout + stderr);
        using var index = new Lurp.Storage.SqliteIndexStore(Path.Combine(output, "index.db"));
        index.Open();
        var snapshot = index.LoadLatestSnapshot()!.SnapshotId;
        var routes = index.GetEdges(snapshot).Where(edge => edge.Kind == "RoutesTo").ToArray();
        Assert.Equal(2, routes.Length);
        AssertSite("route://GET /library/item", "Web/Routes.cs", 4);
        AssertSite("route://GET /fixed/library/item", "Middle/Routes.cs", 9);

        void AssertSite(string id, string path, int line)
        {
            var route = Assert.Single(routes, edge => edge.SourceSymbolId == id);
            Assert.Equal("M:Scoped.Handle;file=Leaf/Routes.cs|Leaf, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                route.TargetSymbolId);
            var sites = index.GetEdgeSites(snapshot, [(route.SourceSymbolId, route.TargetSymbolId, route.Kind)]);
            var site = Assert.Single(Assert.Single(sites).Value);
            Assert.Equal(path, site.DocumentPath);
            Assert.Equal(line, site.StartLine + 1);
        }

        string Write(string relativePath, string content)
        {
            var path = Path.Combine(_root, "solution", relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        static string Project(string reference) => $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                {reference}
              </ItemGroup>
            </Project>
            """;
    }

    private sealed record Extraction(string[] Routes, AnnotationRecord[] Annotations);

    // Bug 2: a C# 14 extension block member (Asp.Versioning HasApiVersion) has no extension method
    // flag and takes its receiver in Instance. ASP.NET Core joins the group prefix and the pattern,
    // so the convention call between them keeps the prefix.
    [Fact]
    public async Task T05_ReadsGroupPrefixThroughExtensionBlockConventions()
    {
        var library = EmitLibrary("Conventions", """
            using Microsoft.AspNetCore.Builder;

            public static class MarkerConventions
            {
                extension<T>(T builder) where T : IEndpointConventionBuilder
                {
                    public T WithMarker() => builder;
                    public T WithLabel(string label) => builder;
                }
            }
            """, MinimalApiFilterOverloadTests.FrameworkReferences());
        var routes = (await Extract("""
            public static class Setup
            {
                static string Handler() => "";
                public static void Register(WebApplication app)
                {
                    app.MapGroup("api/x").WithMarker().MapGet("/items", Handler);
                    app.MapGroup("api/y").WithLabel("y").WithMarker().MapPost("/items", Handler);
                    MarkerConventions.WithMarker(app.MapGroup("api/static")).MapGet("/items", Handler);
                    app.MapGroup("api/local").WithLocal().MapGet("/items", Handler);
                }
            }
            public static class LocalConventions
            {
                extension<T>(T builder) where T : IEndpointConventionBuilder
                {
                    public T WithLocal() => builder;
                }
            }
            """, library)).Routes;
        string[] expected =
        {
            "route://GET /api/local/items", "route://GET /api/static/items", "route://GET /api/x/items",
            "route://POST /api/y/items"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), routes);
    }

    // The framework route methods are classic extension methods today. A framework that declares them
    // in extension blocks moves the receiver out of Parameters and out of Arguments, so the pattern,
    // verbs and handler move down one ordinal. The stub keeps the framework type names, which are
    // what the adapter matches.
    [Fact]
    public async Task T05_ReadsFrameworkRouteMethodsDeclaredInExtensionBlocks()
    {
        var platform = PlatformReferences();
        var framework = EmitLibrary("StubFramework", """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            namespace Microsoft.AspNetCore.Http
            {
                public delegate Task RequestDelegate(object context);
                public interface IEndpointFilter { }
            }
            namespace Microsoft.AspNetCore.Routing.Patterns
            {
                public sealed class RoutePattern { }
            }
            namespace Microsoft.AspNetCore.Routing
            {
                public interface IEndpointRouteBuilder { }
                public sealed class RouteGroupBuilder : IEndpointRouteBuilder, Microsoft.AspNetCore.Builder.IEndpointConventionBuilder { }
            }
            namespace Microsoft.AspNetCore.Builder
            {
                using Microsoft.AspNetCore.Http;
                using Microsoft.AspNetCore.Routing;

                public interface IEndpointConventionBuilder { }
                public interface IApplicationBuilder { }
                public sealed class WebApplication : IEndpointRouteBuilder, IApplicationBuilder { }

                public static class EndpointRouteBuilderExtensions
                {
                    extension(IEndpointRouteBuilder endpoints)
                    {
                        public RouteGroupBuilder MapGroup(string prefix) => new();
                        public IEndpointConventionBuilder MapGet(string pattern, Delegate handler) => null!;
                        public IEndpointConventionBuilder MapMethods(string pattern, IEnumerable<string> httpMethods, Delegate handler) => null!;
                        public IEndpointConventionBuilder MapFallback(Delegate handler) => null!;
                    }
                }

                public static class EndpointRoutingApplicationBuilderExtensions
                {
                    extension(IApplicationBuilder builder)
                    {
                        public IApplicationBuilder UseEndpoints(Action<IEndpointRouteBuilder> configure) => builder;
                    }
                }
            }
            namespace Microsoft.AspNetCore.Http
            {
                using Microsoft.AspNetCore.Routing;

                public static class EndpointFilterExtensions
                {
                    extension(RouteGroupBuilder builder)
                    {
                        public RouteGroupBuilder AddEndpointFilter<TFilter>() where TFilter : IEndpointFilter => builder;
                    }
                }
            }
            """, platform);
        var result = await ExtractProjectChain([..platform, framework], ("Routes", """
            public sealed class Filter : IEndpointFilter { }
            public static class Setup
            {
                static string Handler() => "";
                public static void Register(WebApplication app)
                {
                    app.MapGroup("/v").MapGet("/x", Handler);
                    app.MapMethods("/m", ["put"], Handler);
                    app.MapFallback(Handler);
                    app.UseEndpoints(endpoints => endpoints.MapGet("/ue", Handler));
                    app.MapGroup("/f").AddEndpointFilter<Filter>().MapGet("/g", Handler);
                }
            }
            """));
        string[] expected =
        {
            "route://ANY /{*path:nonfile}", "route://GET /f/g", "route://GET /ue", "route://GET /v/x", "route://PUT /m"
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), GetRoutes(result));
    }

    [Fact]
    public async Task A12_SettlesCyclesThatReachADeferredMappingCall()
    {
        var routes = (await Extract("""
            public static class Setup
            {
                static string Handler() => "";
                static void A(WebApplication app, string pattern)
                {
                    B(app, pattern);
                    app.MapGet(pattern, Handler);
                }
                static void B(WebApplication app, string pattern) => A(app, pattern);
                public static void Register(WebApplication app)
                {
                    A(app, "/first");
                    B(app, "/second");
                }
            }
            """)).Routes;
        Assert.Equal(["route://GET /first", "route://GET /second"], routes.Order(StringComparer.Ordinal));
    }

    // F1: a helper cluster with no deferred mapping call must not consume the step budget before
    // the mapping call beside it. Otherwise the 4096 steps run out in the cluster and the route is
    // lost. Expected value written by hand from D2.
    [Fact]
    public async Task A12_DoesNotSpendTheStepBudgetOnAClusterWithoutADeferredMappingCall()
    {
        var routes = (await Extract("""
            public static class Setup
            {
                static string Handler() => "";
                static void C1(int value) { C2(value); C3(value); C4(value); C5(value); C6(value); C7(value); C8(value); }
                static void C2(int value) { C1(value); C3(value); C4(value); C5(value); C6(value); C7(value); C8(value); }
                static void C3(int value) { C1(value); C2(value); C4(value); C5(value); C6(value); C7(value); C8(value); }
                static void C4(int value) { C1(value); C2(value); C3(value); C5(value); C6(value); C7(value); C8(value); }
                static void C5(int value) { C1(value); C2(value); C3(value); C4(value); C6(value); C7(value); C8(value); }
                static void C6(int value) { C1(value); C2(value); C3(value); C4(value); C5(value); C7(value); C8(value); }
                static void C7(int value) { C1(value); C2(value); C3(value); C4(value); C5(value); C6(value); C8(value); }
                static void C8(int value) { C1(value); C2(value); C3(value); C4(value); C5(value); C6(value); C7(value); }
                static void M(WebApplication app, string pattern) => app.MapGet(pattern, Handler);
                static void H(WebApplication app, string pattern)
                {
                    C1(1);
                    M(app, pattern);
                }
                public static void Register(WebApplication app) => H(app, "/kept");
            }
            """)).Routes;
        Assert.Equal(["route://GET /kept"], routes);
    }

    [Fact]
    public async Task P1_SkipsCalleeBodiesWhenNeitherProjectRegistersRoutes()
    {
        const string libSource = """
            public static class Lib
            {
                public static int Helper(int x) => Other(x);
                private static int Other(int y) => y;
            }
            """;
        const string appSource = """
            public static class App
            {
                public static int Run() => Local(Lib.Helper(1));
                private static int Local(int x) => x;
            }
            """;

        var (_, builtBodies) = await ExtractAppWithBodyProbe(libSource, appSource);

        Assert.Empty(builtBodies.Select(method => method.ToDisplayString()));
    }

    [Fact]
    public async Task P1_SkipsCalleeBodiesInLibraryWithOnlyCustomMapCalls()
    {
        const string libSource = """
            public static class Lib
            {
                public static int Helper(int x)
                {
                    Mapper.Map(x, x);
                    Mapper.Map<int>(x);
                    return Other(x);
                }

                private static int Other(int y) => y;
            }

            internal static class Mapper
            {
                public static void Map(object a, object b) { }
                public static void Map<T>(object a) { }
            }
            """;
        const string appSource = """
            using Microsoft.AspNetCore.Builder;

            public static class App
            {
                public static void Register(WebApplication app) => app.MapGet("/ping", Handler);
                private static string Handler() => "pong";
                public static int Run() => Lib.Helper(1);
            }
            """;

        var (result, builtBodies) = await ExtractAppWithBodyProbe(libSource, appSource);

        var route = Assert.Single(result.Edges, edge => edge.Kind == "RoutesTo");
        Assert.Equal("route://GET /ping", route.SourceSymbolId);
        Assert.Empty(builtBodies.Where(method => method.ContainingAssembly.Name == "Lib")
            .Select(method => method.ToDisplayString()));
    }

    [Fact]
    public async Task P1_Guard_FollowsRoutesThroughARouteFreeProject()
    {
        const string leaf = """
            public static class Leaf
            {
                public static void Register(IEndpointRouteBuilder builder) => builder.MapGet("/deep", Handler);
                private static string Handler() => "";
            }
            """;
        const string middle = """
            public static class Middle
            {
                public static void Forward(IEndpointRouteBuilder builder) => Leaf.Register(builder);
            }
            """;
        const string web = """
            public static class Setup
            {
                public static void Register(WebApplication app) => Middle.Forward(app);
            }
            """;

        var result = await ExtractProjectChain(("Leaf", leaf), ("Middle", middle), ("Web", web));

        Assert.Equal("route://GET /deep", Assert.Single(GetRoutes(result)));
    }

    [Fact]
    public async Task P1_Guard_ReadsGroupPrefixFromARouteFreeProject()
    {
        const string groups = """
            public static class Groups
            {
                public static RouteGroupBuilder MakeGroup(IEndpointRouteBuilder b) => b.MapGroup("/v1");
            }
            """;
        const string web = """
            public static class Setup
            {
                public static void Register(WebApplication app) => Groups.MakeGroup(app).MapGet("/items", Handler);
                private static string Handler() => "";
            }
            """;

        var result = await ExtractProjectChain(("Groups", groups), ("Web", web));

        Assert.Equal("route://GET /v1/items", Assert.Single(GetRoutes(result)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/null-cond")]
    [InlineData("/static-import")]
    [InlineData("/verbatim")]
    public async Task P1_Guard_ReadsStaticConditionalAndVerbatimRouteCalls(string? path)
    {
        (string Path, string Statement)[] calls =
        [
            ("/null-cond", """app?.MapGet("/null-cond", Handler);"""),
            ("/static-import", """EndpointRouteBuilderExtensions.MapGet(app!, "/static-import", Handler);"""),
            ("/verbatim", """app!.@MapGet("/verbatim", Handler);""")
        ];
        // Test each call alone so that a second call cannot enable route extraction.
        var selected = calls.Where(call => path == null || call.Path == path).ToArray();
        var statements = string.Join("\n", selected.Select(call => call.Statement));
        var extraction = await Extract($$"""
            #nullable enable

            public static class Setup
            {
                public static void Register(WebApplication? app)
                {
                    {{statements}}
                }

                private static string Handler() => "";
            }
            """);

        Assert.Equal(selected.Select(call => $"route://GET {call.Path}"), extraction.Routes);
    }

    [Fact]
    public async Task P1_Guard_EmitsFilterActivationWithoutRouteCalls()
    {
        var result = await ExtractProjectChain(("Web", """
            #nullable enable
            using System.Threading.Tasks;

            public sealed class MyFilter : IEndpointFilter
            {
                public MyFilter() { }

                public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
                    => next(context);
            }

            public static class Setup
            {
                public static void AddFilter(RouteGroupBuilder group) => group.AddEndpointFilter<MyFilter>();
            }
            """));

        Assert.Empty(GetRoutes(result));
        var activation = result.Edges.Where(edge => edge.Provenance == "framework_derived" &&
                edge.SourceSymbolId.StartsWith("M:Setup.AddFilter(", StringComparison.Ordinal))
            .Select(edge => (edge.Kind, edge.TargetSymbolId.Split('|')[0])).Order();
        Assert.Equal(new[]
        {
            ("Calls", "M:MyFilter.#ctor"),
            ("Calls", "M:MyFilter.InvokeAsync(Microsoft.AspNetCore.Http.EndpointFilterInvocationContext,Microsoft.AspNetCore.Http.EndpointFilterDelegate)"),
            ("Constructs", "T:MyFilter")
        }, activation);
    }

    private const string LeafWebSource = """
        public static class Setup
        {
            public static void Register(WebApplication app) => Leaf.Register(app);
        }
        """;

    [Fact]
    public async Task P2_Guard_ReadsUnicodeEscapedRouteNameFromARouteFreeProject()
    {
        const string leaf = """
            public static class Leaf
            {
                public static void Register(IEndpointRouteBuilder builder) => builder.\u004dapGet("/escaped", Handler);
                private static string Handler() => "";
            }
            """;

        var result = await ExtractProjectChain(("Leaf", leaf), ("Web", LeafWebSource));

        Assert.Equal("route://GET /escaped", Assert.Single(GetRoutes(result)));
    }

    [Fact]
    public async Task P2_Guard_ReadsRouteNameWithFormattingCharacterFromARouteFreeProject()
    {
        // U+200B is a formatting character. The compiler drops it from the identifier value.
        var leaf = """
            public static class Leaf
            {
                public static void Register(IEndpointRouteBuilder builder) => builder.Ma@@pGet("/formatted", Handler);
                private static string Handler() => "";
            }
            """.Replace("@@", "\u200B");

        var result = await ExtractProjectChain(("Leaf", leaf), ("Web", LeafWebSource));

        Assert.Equal("route://GET /formatted", Assert.Single(GetRoutes(result)));
    }

    [Fact]
    public async Task P2_Guard_IgnoresBareMapHelperInARouteFreeProject()
    {
        const string leaf = """
            public static class Leaf
            {
                public static void Register(IEndpointRouteBuilder builder) => Map("/helper");
                private static void Map(string path) { }
            }
            """;

        var result = await ExtractProjectChain(("Leaf", leaf), ("Web", LeafWebSource));

        Assert.Empty(GetRoutes(result));
    }

    private async Task<(CompilationFactExtractor.ExtractionResult Result, List<IMethodSymbol> BuiltBodies)>
        ExtractAppWithBodyProbe(string libSource, string appSource)
    {
        var builtBodies = new List<IMethodSymbol>();
        AspNetCoreAdapter.BuiltBodyProbe.Value = builtBodies.Add;
        try
        {
            var result = await ExtractProjectChain(("Lib", libSource), ("App", appSource));
            return (result, builtBodies);
        }
        finally
        {
            AspNetCoreAdapter.BuiltBodyProbe.Value = null;
        }
    }

    private async Task<Extraction> Extract(string source, params MetadataReference[] references)
    {
        var result = await ExtractProjectChain([..MinimalApiFilterOverloadTests.FrameworkReferences(), ..references],
            ("Routes", source));
        return new Extraction(GetRoutes(result), result.Annotations.ToArray());
    }

    // A metadata reference keeps the members out of the solution, as a NuGet library does.
    private static PortableExecutableReference EmitLibrary(string name, string source, IEnumerable<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp14))], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    private static MetadataReference[] PlatformReferences() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();

    private static string[] GetRoutes(CompilationFactExtractor.ExtractionResult result) =>
        result.Edges.Where(edge => edge.Kind == "RoutesTo").Select(edge => edge.SourceSymbolId)
            .Distinct().Order(StringComparer.Ordinal).ToArray();

    private Task<CompilationFactExtractor.ExtractionResult> ExtractProjectChain(
        params (string Name, string Source)[] projects) =>
        ExtractProjectChain(MinimalApiFilterOverloadTests.FrameworkReferences(), projects);

    // Each project references the project before it. Extract only the last project.
    private async Task<CompilationFactExtractor.ExtractionResult> ExtractProjectChain(
        IReadOnlyList<MetadataReference> references, params (string Name, string Source)[] projects)
    {
        const string imports = """
            using System;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.AspNetCore.Routing.Patterns;
            """;
        using var workspace = new AdhocWorkspace();
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            Path.Combine(_root, "Routes.slnx")));
        var projectReferences = Array.Empty<ProjectReference>();
        foreach (var (name, source) in projects)
        {
            var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
                name, name, LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: new CSharpParseOptions(LanguageVersion.CSharp14),
                projectReferences: projectReferences, metadataReferences: references));
            var fileName = name + ".cs";
            var path = Path.Combine(_root, fileName);
            var text = imports + "\n" + source;
            await File.WriteAllTextAsync(path, text);
            workspace.AddDocument(DocumentInfo.Create(RoslynDocumentId.CreateNewId(project.Id), fileName, filePath: path,
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(text), VersionStamp.Create()))));
            projectReferences = [new ProjectReference(project.Id)];
        }

        var rootProject = workspace.CurrentSolution.GetProject(Assert.Single(projectReferences).ProjectId)!;
        var compilation = Assert.IsType<CSharpCompilation>(await rootProject.GetCompilationAsync());
        Compilation current = compilation;
        for (var index = projects.Length - 1; index >= 0; index--)
        {
            Assert.Equal(projects[index].Name, current.AssemblyName);
            Assert.NotNull(current.GetTypeByMetadataName("Microsoft.AspNetCore.Routing.IEndpointRouteBuilder"));
            Assert.Empty(current.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
            if (index > 0)
                current = Assert.Single(current.References.OfType<CompilationReference>()).Compilation;
            else
                Assert.Empty(current.References.OfType<CompilationReference>());
        }

        var result = CompilationFactExtractor.ExtractAll(compilation, new WorkspaceInfo(workspace.CurrentSolution, _root),
            "routes", rootProject.Name, CompilationFactExtractor.CreateOptions());
        Assert.Empty(result.StageFailures);
        return result;
    }
}
