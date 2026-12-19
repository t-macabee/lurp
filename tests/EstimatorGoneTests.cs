using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class EstimatorGoneTests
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
        return CSharpCompilation.Create("Lurp.EstimatorGone",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    [Fact]
    public void NoEstimatorSymbolsOrCapsuleTokenProperties()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var forbidden = new HashSet<string>(StringComparer.Ordinal)
        {
            "CharsPerToken", "EstimateTokens", "MaxContentBudget", "TokenEstimateAdvisory"
        };
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                var symbol = model.GetDeclaredSymbol(declaration);
                if (symbol is null)
                    continue;
                if (forbidden.Contains(symbol.Name))
                    Assert.Fail($"{path}: forbidden symbol '{symbol.Name}' still exists.");
            }

            var capsule = tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
                .FirstOrDefault(type => type.Identifier.ValueText == "ContextCapsule");
            if (capsule is not null)
            {
                var symbol = (INamedTypeSymbol)model.GetDeclaredSymbol(capsule)!;
                foreach (var property in symbol.GetMembers().OfType<IPropertySymbol>())
                {
                    Assert.DoesNotContain("_tokens", property.Name, StringComparison.Ordinal);
                    Assert.NotEqual("token_estimate", property.Name);
                }
            }
        }
    }
}
