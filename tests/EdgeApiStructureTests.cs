using System.Text;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class EdgeApiStructureTests : IntegrationTestBase
{
    [Fact]
    public void MemberSpanTests_OneSpanRule()
    {
        var trees = SourceTrees();
        var probe = CSharpSyntaxTree.ParseText("""
            namespace Lurp.Storage;
            class ForbiddenReader
            {
                object Parse(string text) => Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseMemberDeclaration(text);
            }
            """);
        var compilation = Compilation(trees).AddSyntaxTrees(probe);
        var calls = new HashSet<(string Owner, string Target)>();
        foreach (var tree in trees.Select(t => t.Tree).Append(probe))
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol target)
                    continue;
                var owner = model.GetEnclosingSymbol(call.SpanStart)?.ContainingType;
                if (owner == null)
                    continue;
                calls.Add((owner.Name, target.ContainingType.Name + "." + target.Name));
                if (owner.ContainingNamespace.ToDisplayString() == "Lurp.Storage" &&
                    target.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
                    Assert.Same(probe, tree);
            }
        }

        Assert.Contains(("ForbiddenReader", "SyntaxFactory.ParseMemberDeclaration"), calls);
        Assert.Contains(("SymbolDeclarationExtractor", "EdgeLocationResolver.DeclarationNode"), calls);
        Assert.Contains(("SymbolDeclarationExtractor", "DeclarationSpanComputer.ComputeSpans"), calls);
        Assert.Contains(("DeclarationSpanComputer", "DeclarationSpanComputer.BodyRange"), calls);
        Assert.Contains(("SemanticDiffer", "DeclarationSpanComputer.BodyRange"), calls);
        Assert.Contains(("SemanticDiffer", "IDeclarationStore.GetSymbolSource"), calls);
        Assert.Contains(("DeclarationReadStore", "SourceLineMap.SliceUtf8"), calls);
    }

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
        return CSharpCompilation.Create("Lurp.EdgeApiStructure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    [Fact]
    public void RegistrationFactTests_NoSinkProducer()
    {
        var trees = SourceTrees();
        var probe = CSharpSyntaxTree.ParseText("""
            class Forbidden
            {
                const string Target = "runtime:" + "unknown";
                void Emit(AdapterExtractionContext context, string owner) =>
                    context.MakeEdge(owner, Target, "Registers", "runtime_unknown", "fixture", default);
            }
            """);
        var compilation = Compilation(trees).AddSyntaxTrees(probe);
        var ids = compilation.Assembly.GetTypeByMetadataName("Lurp.Storage.GraphNodeIds");
        Assert.NotNull(ids);
        Assert.Contains(ids.GetMembers().OfType<IFieldSymbol>(), field => field.ConstantValue is "route://");
        Assert.DoesNotContain(ids.GetMembers().OfType<IFieldSymbol>(), field => field.ConstantValue is "runtime:unknown");
        var calls = new List<(string Owner, string Method)>();
        foreach (var tree in trees.Select(item => item.Tree).Append(probe))
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => null
                };
                if (name is not ("MakeEdge" or "WriteCollapsed" or "ReadRawOutgoing" or "IsNeighbor" or "NeighborSql"))
                    continue;
                if (model.GetOperation(invocation) is not Microsoft.CodeAnalysis.Operations.IInvocationOperation operation)
                    continue;
                var owner = model.GetEnclosingSymbol(invocation.SpanStart)!.ContainingType.Name;
                var method = operation.TargetMethod;
                calls.Add((owner, method.Name));
                var forbidden = operation.Arguments.Any(argument => argument.Value.ConstantValue is { HasValue: true, Value: "runtime:unknown" });
                Assert.Equal(tree == probe, forbidden);
            }
        }
        Assert.Contains(("Forbidden", "MakeEdge"), calls);
        Assert.Contains(("RegistrationCall", "MakeEdge"), calls);
        Assert.Contains(("EdgeOperationsStore", "WriteCollapsed"), calls);
        Assert.Contains(("RegistrationMarkers", "ReadRawOutgoing"), calls);
        Assert.Contains(("TraversalGraph", "IsNeighbor"), calls);
        Assert.Contains(("EdgeOperationsStore", "NeighborSql"), calls);
        Assert.Contains(("DeadCandidateStore", "NeighborSql"), calls);
    }

    [Fact]
    public void PageMethods_BindOnlyToGraphAndStoreImplementation()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var calls = new List<(string Path, string? Type, string? Method, string Name, bool Bound)>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => string.Empty
                };
                if (name is not (nameof(IEdgeStore.ReadIncomingPage) or nameof(IEdgeStore.ReadOutgoingPage)))
                    continue;
                var info = model.GetSymbolInfo(invocation);
                var method = info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                var enclosingMethod = invocation.Ancestors().Select(ancestor => model.GetDeclaredSymbol(ancestor))
                    .OfType<IMethodSymbol>().FirstOrDefault();
                calls.Add((path, enclosingMethod?.ContainingType?.Name, enclosingMethod?.Name, name,
                    method != null && method.Name == name));
            }
        }

        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.True(call.Bound, $"Unbound page call {call.Name} in {call.Path}"));
        Assert.Contains(calls, call => call is { Type: "TraversalGraph", Method: "FetchWave", Name: "ReadIncomingPage" });
        Assert.Contains(calls, call => call is { Type: "TraversalGraph", Method: "FetchWave", Name: "ReadOutgoingPage" });
        Assert.Contains(calls, call => call is { Type: "SqliteIndexStore", Method: "ReadIncomingPage" });
        Assert.Contains(calls, call => call is { Type: "SqliteIndexStore", Method: "ReadOutgoingPage" });
        Assert.All(calls, call => Assert.True(
            call.Type == "TraversalGraph" && call.Method == "FetchWave" ||
            call.Type == "SqliteIndexStore" && call.Method == call.Name,
            $"Unexpected page call {call.Type}.{call.Method} -> {call.Name} in {call.Path}"));

        var iEdgeStore = trees.Single(tree => tree.Path.EndsWith($"{Path.DirectorySeparatorChar}IEdgeStore.cs", StringComparison.Ordinal));
        var interfaceDeclaration = iEdgeStore.Tree.GetRoot().DescendantNodes().OfType<InterfaceDeclarationSyntax>()
            .Single(node => node.Identifier.ValueText == nameof(IEdgeStore));
        var methods = interfaceDeclaration.Members.OfType<MethodDeclarationSyntax>()
            .Select(method => method.Identifier.ValueText).ToList();
        Assert.Contains(nameof(IEdgeStore.ReadIncomingPage), methods);
        Assert.Contains(nameof(IEdgeStore.ReadOutgoingPage), methods);
        Assert.DoesNotContain("GetIncomingEdges", methods);
        Assert.DoesNotContain("GetOutgoingEdges", methods);
    }

    [Fact]
    public void OneGraphOwnerPerRequest_AndNoSecondGraphInsideCapsuleAssembly()
    {
        var trees = SourceTrees();
        var creations = new List<(string Type, string Method, string Expression)>();
        foreach (var (path, tree) in trees)
        {
            foreach (var creation in tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                         .Where(node => node.Type.ToString() == nameof(TraversalGraph)))
            {
                var type = creation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? string.Empty;
                var method = creation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? string.Empty;
                creations.Add((type, method, creation.ToString()));
            }
        }
        Assert.Equal(3, creations.Count);
        Assert.Contains(creations, creation => creation.Type == "ContextTierContext");
        Assert.Contains(creations, creation => creation.Type == "ImpactReachability");
        Assert.Contains(creations, creation => creation.Type == "GraphQueryEngine");

        var uncertainty = trees.Single(tree => tree.Path.EndsWith("UncertaintyDetector.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(uncertainty.Tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString() == nameof(TraversalGraph));

        var assembler = trees.Single(tree => tree.Path.EndsWith("ContextAssembler.cs", StringComparison.Ordinal));
        var reachabilityCreation = assembler.Tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(creation => creation.Type.ToString() == nameof(ImpactReachability));
        Assert.Contains(".TraversalGraph", reachabilityCreation.ArgumentList!.Arguments[0].Expression.ToString(), StringComparison.Ordinal);
        var detectorCreation = assembler.Tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(creation => creation.Type.ToString() == nameof(UncertaintyDetector));
        Assert.Contains(".TraversalGraph", detectorCreation.ArgumentList!.Arguments[0].Expression.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DeadCandidateStore_HasNoPerCandidateEdgeReadsAndNoObsoleteInterface()
    {
        var trees = SourceTrees();
        var obsolete = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(invocation =>
            {
                var name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => string.Empty
                };
                return name is "GetIncomingEdges" or "GetOutgoingEdges" or nameof(IEdgeStore.ReadIncomingPage) or nameof(IEdgeStore.ReadOutgoingPage);
            })
            .Select(invocation => (File: Path.GetFileName(tree.Path), Text: invocation.ToString()))
            .Where(item => item.File == "DeadCandidateStore.cs"))
            .ToList();
        Assert.Empty(obsolete);

        var compilation = Compilation(trees);
        var dead = trees.Single(tree => tree.Path.EndsWith("DeadCandidateStore.cs", StringComparison.Ordinal));
        var model = compilation.GetSemanticModel(dead.Tree);
        var edgeStoreCalls = dead.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(invocation =>
            {
                var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                return method?.ContainingType?.Name == nameof(IEdgeStore) ||
                       method?.ContainingType?.AllInterfaces.Any(face => face.Name == nameof(IEdgeStore)) == true;
            })
            .Select(invocation => invocation.ToString())
            .ToList();
        Assert.Empty(edgeStoreCalls);
    }

    [Fact]
    public async Task CapsuleAssembly_ExercisesOneSharedGraphWithoutDuplicatePageCoverage()
    {
        CreateProject("Probe", new Dictionary<string, string>
        {
            ["Probe.cs"] = """
                           namespace Probe;
                           public class C
                           {
                               public void A() { }
                               public void B() => A();
                               public void D() => B();
                           }
                           """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Probe.C.B");
        using var store = OpenStore(DbPath);
        var probe = new DelegatingEdgeStore(store);
        _ = ContextAssembler.ResolveAndAssemble(probe, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 3), store, store, store);
        Assert.NotEmpty(probe.Pages);
        Assert.Contains(probe.Pages, page => page.Method == nameof(IEdgeStore.ReadIncomingPage));
        Assert.Contains(probe.Pages, page => page.Method == nameof(IEdgeStore.ReadOutgoingPage));
        var duplicates = probe.Pages
            .GroupBy(page => (page.Method, Owners: string.Join('\u001f', page.Owners),
                Kinds: page.Kinds == null ? "*" : string.Join('\u001f', page.Kinds), page.After))
            .Where(group => group.Count() > 1)
            .ToList();
        Assert.True(duplicates.Count == 0,
            "Duplicate page coverage from a second graph: " + string.Join("; ", duplicates.Select(group => group.Key)));
    }

    private sealed record Page(string Method, string[] Owners, string[]? Kinds, string After);

    private sealed class DelegatingEdgeStore(IEdgeStore inner) : IEdgeStore
    {
        public List<Page> Pages { get; } = [];

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            var kindArray = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, StringComparer.Ordinal).ToArray();
            Pages.Add(new Page(nameof(IEdgeStore.ReadIncomingPage), owners, kindArray, after?.ToString() ?? string.Empty));
            return inner.ReadIncomingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            var kindArray = kinds?.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, StringComparer.Ordinal).ToArray();
            Pages.Add(new Page(nameof(IEdgeStore.ReadOutgoingPage), owners, kindArray, after?.ToString() ?? string.Empty));
            return inner.ReadOutgoingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges) =>
            inner.GetEdgeSites(snapshotId, edges);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated) =>
            inner.GetEdgesAtSites(snapshotId, edges, includeGenerated);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) =>
            inner.GetAnnotations(snapshotId, symbolId);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds) =>
            inner.GetAnnotations(snapshotId, symbolIds);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);
    }
}
