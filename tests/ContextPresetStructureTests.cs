using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class ContextPresetStructureTests
{
    private static readonly string[] ProbeOffenders = ["CapsuleProbe"];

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
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location));
        var lurpAssembly = Path.Combine(Path.GetDirectoryName(typeof(SqliteIndexStore).Assembly.Location)!, "Lurp.dll");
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
        return CSharpCompilation.Create("Lurp.ContextPresetStructure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static (int Bound, List<string> Offenders) DirectFillCallers(CSharpCompilation compilation, IEnumerable<SyntaxTree> trees)
    {
        var bound = 0;
        var offenders = new List<string>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method ||
                    method.Name != nameof(PageByteCap.LargestFitting) || method.ContainingType?.Name != nameof(PageByteCap))
                    continue;
                bound++;
                var caller = model.GetDeclaredSymbol(invocation.Ancestors().OfType<TypeDeclarationSyntax>().First())!;
                if (caller.ContainingNamespace.ToDisplayString() == "Lurp.Workspace" && caller.Name is not ("QueryPaging" or "ImpactPaging"))
                    offenders.Add(caller.Name);
            }
        }
        return (bound, offenders);
    }

    [Fact]
    public void OneEngine()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);

        foreach (var removed in new[] { "ContextBudgeter", "CapsuleBudgetEnforcer", "SecondDegreeContextTierBuilder" })
            Assert.DoesNotContain(trees, tree => tree.Tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Any(type => type.Identifier.ValueText == removed));

        var assemblerPath = trees.Single(tree => tree.Path.EndsWith("ContextAssembler.cs", StringComparison.Ordinal));
        var assembler = assemblerPath.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == "ContextAssembler");
        var model = compilation.GetSemanticModel(assembler.SyntaxTree);
        var calls = assembler.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .Where(static method => method != null)
            .ToList();
        Assert.Contains(calls, method => method!.Name == "Select" && method.ContainingType?.Name == "GraphQueryEngine");
        Assert.Contains(calls, method => method!.ContainingType?.Name == "QueryPaging");
        Assert.DoesNotContain(calls, method => method!.Name == "LargestFitting" && method.ContainingType?.Name == "PageByteCap");

        var (bound, offenders) = DirectFillCallers(compilation, trees.Select(static tree => tree.Tree));
        var written = trees.Sum(static tree => tree.Tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Count(static access => access.Expression.ToString() == "PageByteCap" && access.Name.Identifier.ValueText == "LargestFitting"));
        Assert.True(written > 0);
        Assert.Equal(written, bound);
        Assert.Empty(offenders);

        var probe = CSharpSyntaxTree.ParseText("""
            namespace Lurp.Workspace;
            internal static class CapsuleProbe
            {
                internal static int? Fill() => Lurp.Shared.PageByteCap.LargestFitting(0, 1, static _ => true);
            }
            """, path: "CapsuleProbe.cs");
        var probed = compilation.AddSyntaxTrees(probe);
        Assert.Equal(ProbeOffenders, DirectFillCallers(probed, [probe]).Offenders);

        var contextSource = string.Join('\n', trees
            .Where(tree => tree.Path.Contains($"{Path.DirectorySeparatorChar}Workspace{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(tree => tree.Tree.GetRoot().ToFullString()));
        Assert.DoesNotContain("capsule-tier", contextSource, StringComparison.Ordinal);

        var reachabilityCreation = assembler.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(creation => creation.Type.ToString() == nameof(ImpactReachability));
        Assert.Contains(".TraversalGraph", reachabilityCreation.ArgumentList!.Arguments[0].Expression.ToString(), StringComparison.Ordinal);
        var detectorCreation = assembler.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(creation => creation.Type.ToString() == nameof(UncertaintyDetector));
        Assert.Contains(".TraversalGraph", detectorCreation.ArgumentList!.Arguments[0].Expression.ToString(), StringComparison.Ordinal);
        var engineCreation = assembler.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(creation => creation.Type.ToString() == nameof(GraphQueryEngine));
        Assert.Contains(".TraversalGraph", engineCreation.ArgumentList!.Arguments[^1].Expression.ToString(), StringComparison.Ordinal);

        var uncertainty = trees.Single(tree => tree.Path.EndsWith("UncertaintyDetector.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(uncertainty.Tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString() == nameof(TraversalGraph));
    }
}
