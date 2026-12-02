using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests;

public sealed class MinimalApiFilterOverloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lurp-minimal-filter-").FullName;

    public void Dispose() => TestDatabase.DeleteDirectory(_root);

    [Fact]
    public async Task A5_FilterOverloadsUseOnlyTheSupportedGenericRegistrations()
    {
        var references = FrameworkReferences();
        var external = Compile("External", """
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Http;

            public class ExternalFilter : IEndpointFilter
            {
                public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
                    => next(context);
            }
            """, references);
        using var image = new MemoryStream();
        var emit = external.Emit(image);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

        const string source = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;

            public sealed class CustomBuilder : IEndpointConventionBuilder
            {
                public void Add(Action<EndpointBuilder> convention) { }
                public void Finally(Action<EndpointBuilder> finallyConvention) { }
            }

            public sealed class LocalFilter : IEndpointFilter
            {
                public LocalFilter() { }
                public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
                    => next(context);
            }

            public sealed class InheritedFilter : ExternalFilter
            {
                public InheritedFilter() { }
            }

            public static class Setup
            {
                public static void AddType(CustomBuilder builder)
                    => EndpointFilterExtensions.AddEndpointFilter<CustomBuilder, LocalFilter>(builder);
                public static void AddInstance(CustomBuilder builder, LocalFilter filter)
                    => EndpointFilterExtensions.AddEndpointFilter<CustomBuilder>(builder, filter);
                public static void AddDelegate(CustomBuilder builder)
                    => EndpointFilterExtensions.AddEndpointFilter<CustomBuilder>(builder, (context, next) => next(context));
                public static void AddInherited(CustomBuilder builder)
                    => EndpointFilterExtensions.AddEndpointFilter<CustomBuilder, InheritedFilter>(builder);
            }
            """;

        var path = Path.Combine(_root, "Filters.cs");
        await File.WriteAllTextAsync(path, source);

        using var workspace = new AdhocWorkspace();
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            Path.Combine(_root, "Filters.slnx")));
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(),
            "Filters", "Filters", LanguageNames.CSharp, compilationOptions: CompilationOptions(),
            metadataReferences: [.. references, MetadataReference.CreateFromImage(image.ToArray())]));
        var document = workspace.AddDocument(DocumentInfo.Create(RoslynDocumentId.CreateNewId(project.Id),
            "Filters.cs", filePath: path, loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create()))));
        var compilation = Assert.IsType<CSharpCompilation>(await document.Project.GetCompilationAsync());
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var workspaceInfo = new WorkspaceInfo(workspace.CurrentSolution, _root);
        var result = CompilationFactExtractor.ExtractAll(compilation, workspaceInfo, "filters", project.Name,
            CompilationFactExtractor.CreateOptions());
        Assert.Empty(result.StageFailures);
        var activation = result.Edges.Where(edge => edge.Provenance == "framework_derived" &&
            edge.Kind is "Constructs" or "Calls").ToArray();

        Assert.Empty(From("AddInstance"));
        Assert.Empty(From("AddDelegate"));
        Assert.Equal(new[]
        {
            ("Calls", "M:LocalFilter.#ctor"),
            ("Calls", "M:LocalFilter.InvokeAsync(Microsoft.AspNetCore.Http.EndpointFilterInvocationContext,Microsoft.AspNetCore.Http.EndpointFilterDelegate)"),
            ("Constructs", "T:LocalFilter")
        }, From("AddType"));
        Assert.Equal(new[] { ("Calls", "M:InheritedFilter.#ctor"), ("Constructs", "T:InheritedFilter") }, From("AddInherited"));

        IEnumerable<(string Kind, string Target)> From(string owner) => activation
            .Where(edge => edge.SourceSymbolId.StartsWith($"M:Setup.{owner}(", StringComparison.Ordinal))
            .Select(edge => (edge.Kind, edge.TargetSymbolId.Split('|')[0])).Order();
    }

    private static CSharpCompilation Compile(string name, string source, MetadataReference[] references) =>
        CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references, CompilationOptions());

    private static CSharpCompilationOptions CompilationOptions() =>
        new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);

    internal static MetadataReference[] FrameworkReferences()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var pack = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "packs", "Microsoft.AspNetCore.App.Ref"));
        var framework = Directory.EnumerateDirectories(pack)
            .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path), out var version) ? version : null))
            .Where(item => item.Version != null)
            .OrderByDescending(item => item.Version)
            .Select(item => Path.Combine(item.Path, "ref", "net10.0"))
            .First(Directory.Exists);
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return platform.Concat(Directory.EnumerateFiles(framework, "*.dll"))
            .DistinctBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }
}
