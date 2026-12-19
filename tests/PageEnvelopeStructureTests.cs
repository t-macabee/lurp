using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class PageEnvelopeStructureTests
{
    private static List<(string Path, SyntaxTree Tree)> SourceTrees()
    {
        var root = TestRepoRoot.Find();
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path: path, Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)))
            .ToList();
    }

    private static CSharpCompilation Compilation(IEnumerable<(string Path, SyntaxTree Tree)> trees)
    {
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists)
                .Select(static path => MetadataReference.CreateFromFile(path)));
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                     .Where(static path => !Path.GetFileName(path).StartsWith("Lurp.Tests", StringComparison.Ordinal)))
            references.Add(MetadataReference.CreateFromFile(path));
        references.Add(MetadataReference.CreateFromFile(typeof(Lurp.Storage.SqliteIndexStore).Assembly.Location));
        var lurpAssembly = Path.Combine(Path.GetDirectoryName(typeof(Lurp.Storage.SqliteIndexStore).Assembly.Location)!, "Lurp.dll");
        if (File.Exists(lurpAssembly))
            references.Add(MetadataReference.CreateFromFile(lurpAssembly));
        var globalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Globalization;
            global using System.IO;
            global using System.Linq;
            global using System.Reflection;
            global using System.Text;
            global using System.Text.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using Lurp.Adapters;
            global using Lurp.Helpers;
            global using Lurp.Mcp;
            global using Lurp.Shared;
            global using Lurp.Storage;
            global using Lurp.Workspace;
            """);
        return CSharpCompilation.Create("Lurp.PageEnvelopeStructure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    [Fact]
    public void OneEnvelope()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var envelopeType = compilation.GetTypeByMetadataName("Lurp.Shared.PageEnvelope");
        Assert.NotNull(envelopeType);
        Assert.Equal(
            ["next_cursor", "page_end", "remaining", "returned", "total"],
            envelopeType!.GetMembers().OfType<IPropertySymbol>()
                .Where(static property => property.DeclaredAccessibility == Accessibility.Public && !property.IsStatic)
                .Select(static property => property.Name)
                .Order(StringComparer.Ordinal).ToArray());

        var pagePropertyOwners = new List<string>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var type in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (type.Identifier.ValueText == "PageEnvelope")
                    continue;
                var symbol = model.GetDeclaredSymbol(type) as INamedTypeSymbol;
                if (symbol is null)
                    continue;
                foreach (var property in symbol.GetMembers().OfType<IPropertySymbol>())
                {
                    if (property.Name is "next_cursor" or "page_end")
                        Assert.Fail($"{path}: {symbol.Name}.{property.Name} is a paging field outside PageEnvelope.");
                    if (property.Name is "page" or "outline_page" && property.Type.Name != "PageEnvelope")
                        Assert.Fail($"{path}: {symbol.Name}.{property.Name} has type {property.Type.Name}, not PageEnvelope.");
                    if (property.Type.Name == "PageEnvelope")
                        pagePropertyOwners.Add($"{symbol.Name}.{property.Name}");
                }
            }
        }

        Assert.Contains("ImpactResponse.page", pagePropertyOwners);
        Assert.Contains("QueryResponse.page", pagePropertyOwners);
        Assert.Contains("GrepResponse.page", pagePropertyOwners);
        Assert.Contains("DiagnosticsResponse.page", pagePropertyOwners);
        Assert.Contains("AnnotationsResponse.page", pagePropertyOwners);
        Assert.Contains("OutlineResponse.page", pagePropertyOwners);
        Assert.Contains("DiffResponse.page", pagePropertyOwners);
        Assert.Contains("PageResponse.page", pagePropertyOwners);
        Assert.Contains("SearchResponse.page", pagePropertyOwners);
        Assert.Contains("GetSourceResponse.outline_page", pagePropertyOwners);
    }
}
