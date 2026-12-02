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
        var routes = await Extract("""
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
            """);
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
        var routes = await Extract("""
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
            """);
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
        var routes = await Extract("""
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
            """);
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
        var routes = await Extract("""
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
            """);
        string[] expected =
        {
            "route://GET /app", "route://GET /bound/generic", "route://GET /ext/block", "route://GET /handler"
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
        var routes = await Extract($$"""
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
            """);
        Assert.Equal("route://GET /?/leaf", Assert.Single(routes));
    }

    [Fact]
    public async Task A12_LargeGroupBodyDegradesToUnknownAndKeepsTheHandler()
    {
        var statements = string.Concat(Enumerable.Repeat("Environment.GetEnvironmentVariable(\"IGNORE\");\n", 4200));
        var routes = await Extract($$"""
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
            """);
        Assert.Equal("route://GET /?/item", Assert.Single(routes));
    }

    [Fact]
    public async Task A12_ConcreteControllerWithoutActionsHasNoRoute()
    {
        Assert.Empty(await Extract("""
            [Microsoft.AspNetCore.Mvc.Route("empty")]
            public class EmptyController : Microsoft.AspNetCore.Mvc.ControllerBase
            {
                [Microsoft.AspNetCore.Mvc.NonAction]
                public string Helper() => "";
            }
            """));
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

    private async Task<string[]> Extract(string source)
    {
        const string imports = """
            using System;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.AspNetCore.Routing.Patterns;
            """;
        var path = Path.Combine(_root, "Routes.cs");
        var text = imports + "\n" + source;
        await File.WriteAllTextAsync(path, text);
        using var workspace = new AdhocWorkspace();
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            Path.Combine(_root, "Routes.slnx")));
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
            "Routes", "Routes", LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            parseOptions: new CSharpParseOptions(LanguageVersion.CSharp14),
            metadataReferences: MinimalApiFilterOverloadTests.FrameworkReferences()));
        var document = workspace.AddDocument(DocumentInfo.Create(RoslynDocumentId.CreateNewId(project.Id), "Routes.cs",
            filePath: path,
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(text), VersionStamp.Create()))));
        var compilation = Assert.IsType<CSharpCompilation>(await document.Project.GetCompilationAsync());
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var result = CompilationFactExtractor.ExtractAll(compilation, new WorkspaceInfo(workspace.CurrentSolution, _root),
            "routes", project.Name, CompilationFactExtractor.CreateOptions());
        Assert.Empty(result.StageFailures);
        return result.Edges.Where(edge => edge.Kind == "RoutesTo").Select(edge => edge.SourceSymbolId)
            .Distinct().Order(StringComparer.Ordinal).ToArray();
    }
}
