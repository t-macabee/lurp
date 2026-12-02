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

    // D9, M08: a callee declared in a compilation without IEndpointRouteBuilder cannot bind a
    // Minimal API registration, so its summary lookup returns empty before its body is built. The
    // walk also stops at that compilation's own callees. Handlers of the web project still resolve.
    [Fact]
    public async Task A12_SkipsSummaryLookupWhereTheCalleeCompilationHasNoEndpointRouting()
    {
        const string coreSource = """
            namespace Core;

            public static class Library
            {
                public static string Handle(int value) => Format(value);
                public static string Format(int value) => value.ToString();
            }
            """;
        const string webSource = """
            using Core;
            using Microsoft.AspNetCore.Builder;

            public static class Setup
            {
                public static void Register(WebApplication app)
                {
                    Library.Handle(1);
                    app.MapGet("/kept", () => Library.Handle(2));
                }
            }
            """;

        using var workspace = new AdhocWorkspace();
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            Path.Combine(_root, "Referenced.slnx")));
        var core = AddProject("Core", PlatformReferences(), coreSource);
        var web = AddProject("Web", MinimalApiFilterOverloadTests.FrameworkReferences(), webSource,
            new ProjectReference(core.Id));
        Assert.Null(Assert.IsType<CSharpCompilation>(
                await workspace.CurrentSolution.GetProject(core.Id)!.GetCompilationAsync())
            .GetTypeByMetadataName("Microsoft.AspNetCore.Routing.IEndpointRouteBuilder"));

        var document = Assert.Single(workspace.CurrentSolution.GetProject(web.Id)!.Documents);
        var compilation = Assert.IsType<CSharpCompilation>(await document.Project.GetCompilationAsync());
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var skipped = new List<IMethodSymbol>();
        AspNetCoreAdapter.SkippedSummaryProbe.Value = symbol => skipped.Add(symbol);
        CompilationFactExtractor.ExtractionResult result;
        try
        {
            result = CompilationFactExtractor.ExtractAll(compilation,
                new WorkspaceInfo(workspace.CurrentSolution, _root), "referenced", web.Name,
                CompilationFactExtractor.CreateOptions());
        }
        finally
        {
            AspNetCoreAdapter.SkippedSummaryProbe.Value = null;
        }

        Assert.Empty(result.StageFailures);
        var route = Assert.Single(result.Edges, edge => edge.Kind == "RoutesTo");
        Assert.Equal("route://GET /kept", route.SourceSymbolId);
        Assert.Equal("M:Core.Library.Handle(System.Int32)", route.TargetSymbolId.Split('|')[0]);
        // Handle is summarized once per call site and skipped each time; Format stays untouched
        // because the skipped compilation's bodies are never walked.
        Assert.Equal(["Handle"], skipped.Select(method => method.Name).Distinct());
        Assert.All(skipped, method => Assert.Equal("Core", method.ContainingAssembly.Name));

        Project AddProject(string name, MetadataReference[] references, string source,
            params ProjectReference[] projectReferences)
        {
            var path = Path.Combine(_root, $"{name}.cs");
            File.WriteAllText(path, source);
            var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
                name, name, LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: new CSharpParseOptions(LanguageVersion.CSharp14),
                metadataReferences: references));
            workspace.AddDocument(DocumentInfo.Create(RoslynDocumentId.CreateNewId(project.Id), $"{name}.cs",
                filePath: path,
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create()))));
            foreach (var reference in projectReferences)
                Assert.True(workspace.TryApplyChanges(workspace.CurrentSolution.AddProjectReference(project.Id, reference)));
            return workspace.CurrentSolution.GetProject(project.Id)!;
        }
    }

    private static MetadataReference[] PlatformReferences() =>
        [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => MetadataReference.CreateFromFile(path))];

    private async Task<Extraction> Extract(string source)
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
        return new Extraction(
            result.Edges.Where(edge => edge.Kind == "RoutesTo").Select(edge => edge.SourceSymbolId)
                .Distinct().Order(StringComparer.Ordinal).ToArray(),
            result.Annotations.ToArray());
    }
}
