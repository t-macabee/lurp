using System.Text.RegularExpressions;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class ImpactGroupStructureTests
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
        return CSharpCompilation.Create("Lurp.ImpactGroupStructure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private sealed record CallSite(string File, string EnclosingType, string EnclosingMethod,
        string TargetType, string TargetMethod, bool Bound, InvocationExpressionSyntax Node);

    private static List<CallSite> Invocations(IEnumerable<(string Path, SyntaxTree Tree)> trees, CSharpCompilation compilation)
    {
        var sites = new List<CallSite>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                var enclosingMethod = invocation.Ancestors().Select(ancestor => model.GetDeclaredSymbol(ancestor))
                    .OfType<IMethodSymbol>().FirstOrDefault();
                sites.Add(new CallSite(
                    path,
                    enclosingMethod?.ContainingType?.Name ?? string.Empty,
                    enclosingMethod?.Name ?? string.Empty,
                    method?.ContainingType?.Name ?? string.Empty,
                    method?.Name ?? string.Empty,
                    method != null,
                    invocation));
            }
        }
        return sites;
    }

    private static bool IsNamed(InvocationExpressionSyntax invocation, string name) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == name,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText == name,
            _ => false
        };

    private static bool ConditionIsOffsetZero(IfStatementSyntax statement) =>
        Regex.IsMatch(statement.Condition.ToString(), @"\boffset\s*==\s*0\b");

    private static bool IsInThenBranch(InvocationExpressionSyntax invocation) =>
        invocation.Ancestors().OfType<IfStatementSyntax>().Any(statement =>
            ConditionIsOffsetZero(statement) && statement.Statement.Span.Contains(invocation.Span));

    private static bool IsInElseBranch(InvocationExpressionSyntax invocation) =>
        invocation.Ancestors().OfType<IfStatementSyntax>().Any(statement =>
            ConditionIsOffsetZero(statement) && statement.Else?.Statement.Span.Contains(invocation.Span) == true);

    private static bool RequiresIncludeGroups(ExpressionSyntax condition) =>
        condition switch
        {
            ParenthesizedExpressionSyntax parenthesized => RequiresIncludeGroups(parenthesized.Expression),
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText == "includeGroups",
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression) =>
                RequiresIncludeGroups(binary.Left) || RequiresIncludeGroups(binary.Right),
            _ => false
        };

    private static bool IsUnderIncludeGroupsCondition(InvocationExpressionSyntax invocation) =>
        invocation.Ancestors().OfType<IfStatementSyntax>().Any(statement =>
            RequiresIncludeGroups(statement.Condition) && statement.Statement.Span.Contains(invocation.Span));

    private static bool IsInsideCompose(InvocationExpressionSyntax invocation) =>
        invocation.Ancestors().OfType<LocalFunctionStatementSyntax>()
            .Any(local => local.Identifier.ValueText == "Compose");

    private static bool IsWindowSelectLambda(InvocationExpressionSyntax invocation)
    {
        var lambda = invocation.Ancestors().OfType<LambdaExpressionSyntax>().FirstOrDefault();
        if (lambda?.Parent is not ArgumentSyntax argument ||
            argument.Parent is not ArgumentListSyntax argumentList ||
            argumentList.Parent is not InvocationExpressionSyntax selectInvocation ||
            selectInvocation.Expression is not MemberAccessExpressionSyntax member ||
            member.Name.Identifier.ValueText != "Select")
            return false;
        return member.Expression.ToString() == "window";
    }

    [Fact]
    public void OneWitnessSelector_SharedByWitnessPathAndGroupAggregation()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var sites = Invocations(trees, compilation);

        var selectorCalls = sites.Where(site => site.TargetMethod == "HopFor" && site.Bound).ToList();
        var selector = Assert.Single(selectorCalls);
        Assert.Equal(nameof(ImpactReachabilityResult.WitnessEdges), selector.EnclosingMethod);
        Assert.Equal(nameof(ImpactReachabilityResult), selector.EnclosingType);
        Assert.All(selectorCalls, site => Assert.True(site.Bound, $"Unbound {site.TargetMethod} in {site.EnclosingType}.{site.EnclosingMethod}"));

        var selectorMethod = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Single(method => method.Identifier.ValueText == nameof(ImpactReachabilityResult.WitnessEdges));
        Assert.True(selectorMethod.Ancestors().OfType<TypeDeclarationSyntax>().Single().Identifier.ValueText == nameof(ImpactReachabilityResult));
        Assert.Equal("IEnumerable<EdgeRecord>", selectorMethod.ReturnType.ToString());
        Assert.Contains("internal", selectorMethod.Modifiers.Select(modifier => modifier.ValueText));

        var witnessEdgesCalls = sites.Where(site => site.TargetMethod == nameof(ImpactReachabilityResult.WitnessEdges) && site.Bound).ToList();
        Assert.Equal(
            [
                (nameof(ImpactPaging), "FirstHopEdge"),
                (nameof(ImpactReachabilityResult), nameof(ImpactReachabilityResult.WitnessPath))
            ],
            witnessEdgesCalls.OrderBy(site => site.EnclosingType, StringComparer.Ordinal)
                .ThenBy(site => site.EnclosingMethod, StringComparer.Ordinal)
                .Select(site => (site.EnclosingType, site.EnclosingMethod)).ToList());

        var firstHopCalls = sites.Where(site => site.TargetMethod == "FirstHopEdge" && site.Bound).ToList();
        Assert.Equal(
            [
                (nameof(ImpactPaging), "BuildFirstHopGroups"),
                (nameof(ImpactPaging), "CountFirstHopGroups")
            ],
            firstHopCalls.OrderBy(site => site.EnclosingType, StringComparer.Ordinal)
                .ThenBy(site => site.EnclosingMethod, StringComparer.Ordinal)
                .Select(site => (site.EnclosingType, site.EnclosingMethod)).ToList());
        Assert.All(firstHopCalls, site => Assert.Equal(nameof(ImpactPaging), site.EnclosingType));

        var impactPagingWitnessPath = sites.Where(site =>
            site.TargetMethod == nameof(ImpactReachabilityResult.WitnessPath) &&
            site.TargetType == nameof(ImpactReachabilityResult) &&
            site.File.EndsWith("ImpactPaging.cs", StringComparison.Ordinal)).ToList();
        var windowCall = Assert.Single(impactPagingWitnessPath);
        Assert.True(windowCall.Bound);
        Assert.Equal(nameof(ImpactPaging), windowCall.EnclosingType);
        Assert.Equal(nameof(ImpactPaging.BuildSymbolsResponse), windowCall.EnclosingMethod);
        Assert.True(IsWindowSelectLambda(windowCall.Node), "WitnessPath must be called only for the requested window.");

        var firstHopMethod = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Single(method => method.Identifier.ValueText == "FirstHopEdge");
        Assert.DoesNotContain(firstHopMethod.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            invocation => IsNamed(invocation, nameof(ImpactReachabilityResult.WitnessPath)));
        Assert.DoesNotContain(firstHopMethod.DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString().Contains("ImpactHop", StringComparison.Ordinal));

        var countMethod = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Single(method => method.Identifier.ValueText == "CountFirstHopGroups");
        Assert.Equal("int", countMethod.ReturnType.ToString());
        Assert.DoesNotContain(countMethod.DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString() == nameof(ImpactSymbolGroup));
        Assert.DoesNotContain(countMethod.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            invocation => invocation.Expression is MemberAccessExpressionSyntax member &&
                          member.Name.Identifier.ValueText is "OrderBy" or "OrderByDescending" or "ThenBy" or "ToList");

        var buildMethod = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Single(method => method.Identifier.ValueText == "BuildFirstHopGroups");
        Assert.Contains(buildMethod.DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString() == nameof(ImpactSymbolGroup));
        Assert.Contains(buildMethod.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            invocation => invocation.Expression is MemberAccessExpressionSyntax member &&
                          member.Name.Identifier.ValueText == "OrderByDescending");

        var negative = CSharpSyntaxTree.ParseText("""
            namespace Synthetic;
            public sealed class DuplicateSelector
            {
                private readonly ReachabilityWalk.Witness witness = null!;
                public IEnumerable<EdgeRecord> WitnessEdges(MemberAccess access)
                {
                    yield return witness.HopFor(access).Edge;
                }
                public List<ImpactHop> WitnessPath(MemberAccess access)
                {
                    return [ImpactReachability.BuildHop(witness.HopFor(access).Edge, true)];
                }
            }
            """, path: "DuplicateSelector.cs");
        var negativeHopForCalls = negative.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Count(invocation => IsNamed(invocation, "HopFor"));
        Assert.Equal(2, negativeHopForCalls);
    }

    [Fact]
    public void GroupAggregation_IsComputedOnceOutsideCompose_AndBranchesByOffset()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var sites = Invocations(trees, compilation);
        var buildCalls = sites.Where(site =>
            site.TargetMethod == "BuildFirstHopGroups" && site.EnclosingType == nameof(ImpactPaging) && site.Bound).ToList();
        var countCalls = sites.Where(site =>
            site.TargetMethod == "CountFirstHopGroups" && site.EnclosingType == nameof(ImpactPaging) && site.Bound).ToList();
        var build = Assert.Single(buildCalls);
        var count = Assert.Single(countCalls);
        Assert.Equal(nameof(ImpactPaging.BuildSymbolsResponse), build.EnclosingMethod);
        Assert.Equal(nameof(ImpactPaging.BuildSymbolsResponse), count.EnclosingMethod);
        Assert.False(IsInsideCompose(build.Node), "First-page group aggregation must run once outside Compose.");
        Assert.False(IsInsideCompose(count.Node), "Later-page count must run once outside Compose.");
        Assert.True(IsInThenBranch(build.Node), "First-page group aggregation must be in the offset == 0 branch.");
        Assert.False(IsInElseBranch(build.Node));
        Assert.True(IsInElseBranch(count.Node), "Later-page distinct triple count must be in the positive offset branch.");
        Assert.False(IsInThenBranch(count.Node));
        Assert.True(IsUnderIncludeGroupsCondition(build.Node), "First-page group aggregation must be gated by includeGroups.");
        Assert.True(IsUnderIncludeGroupsCondition(count.Node), "Later-page group count must be gated by includeGroups.");

        var populateCalls = sites.Where(site =>
            site.TargetMethod == nameof(ImpactReachability.PopulateSites) &&
            site.EnclosingType == nameof(ImpactPaging) && site.Bound).ToList();
        var populate = Assert.Single(populateCalls);
        Assert.Equal(nameof(ImpactPaging.BuildSymbolsResponse), populate.EnclosingMethod);
        Assert.False(IsInsideCompose(populate.Node));

        var good = CSharpSyntaxTree.ParseText("""
            class Good
            {
                void Run(int offset, List<ImpactReachedSymbol> symbols, ImpactReachabilityResult reachability, ImpactDirection direction)
                {
                    if (offset == 0)
                    {
                        var all = BuildFirstHopGroups(symbols, reachability, direction);
                    }
                    else
                    {
                        var total = CountFirstHopGroups(symbols, reachability);
                    }
                }
                List<ImpactSymbolGroup> BuildFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r, ImpactDirection d) => [];
                int CountFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r) => 0;
            }
            """, path: "Good.cs");
        var goodBuild = good.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "BuildFirstHopGroups"));
        var goodCount = good.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "CountFirstHopGroups"));
        Assert.True(IsInThenBranch(goodBuild));
        Assert.True(IsInElseBranch(goodCount));

        var unconditional = CSharpSyntaxTree.ParseText("""
            class Bad
            {
                void Run(int offset, List<ImpactReachedSymbol> symbols, ImpactReachabilityResult reachability, ImpactDirection direction)
                {
                    var all = BuildFirstHopGroups(symbols, reachability, direction);
                    var total = CountFirstHopGroups(symbols, reachability);
                }
                List<ImpactSymbolGroup> BuildFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r, ImpactDirection d) => [];
                int CountFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r) => 0;
            }
            """, path: "Bad.cs");
        var badBuild = unconditional.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "BuildFirstHopGroups"));
        var badCount = unconditional.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "CountFirstHopGroups"));
        Assert.False(IsInThenBranch(badBuild));
        Assert.False(IsInElseBranch(badCount));
        Assert.False(IsUnderIncludeGroupsCondition(badBuild));
        Assert.False(IsUnderIncludeGroupsCondition(badCount));

        var negated = CSharpSyntaxTree.ParseText("""
            class Negated
            {
                void Run(bool includeGroups, bool other, List<ImpactReachedSymbol> symbols, ImpactReachabilityResult reachability, ImpactDirection direction)
                {
                    if (!includeGroups)
                    {
                        var all = BuildFirstHopGroups(symbols, reachability, direction);
                    }
                    if (includeGroups || other)
                    {
                        var total = CountFirstHopGroups(symbols, reachability);
                    }
                }
                List<ImpactSymbolGroup> BuildFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r, ImpactDirection d) => [];
                int CountFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r) => 0;
            }
            """, path: "Negated.cs");
        Assert.False(IsUnderIncludeGroupsCondition(negated.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "BuildFirstHopGroups"))));
        Assert.False(IsUnderIncludeGroupsCondition(negated.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "CountFirstHopGroups"))));

        var swapped = CSharpSyntaxTree.ParseText("""
            class Swapped
            {
                void Run(int offset, List<ImpactReachedSymbol> symbols, ImpactReachabilityResult reachability, ImpactDirection direction)
                {
                    if (offset == 0)
                    {
                        var total = CountFirstHopGroups(symbols, reachability);
                    }
                    else
                    {
                        var all = BuildFirstHopGroups(symbols, reachability, direction);
                    }
                }
                List<ImpactSymbolGroup> BuildFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r, ImpactDirection d) => [];
                int CountFirstHopGroups(List<ImpactReachedSymbol> s, ImpactReachabilityResult r) => 0;
            }
            """, path: "Swapped.cs");
        var swappedBuild = swapped.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "BuildFirstHopGroups"));
        var swappedCount = swapped.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => IsNamed(invocation, "CountFirstHopGroups"));
        Assert.False(IsInThenBranch(swappedBuild));
        Assert.True(IsInElseBranch(swappedBuild));
        Assert.True(IsInThenBranch(swappedCount));
        Assert.False(IsInElseBranch(swappedCount));
    }
}
