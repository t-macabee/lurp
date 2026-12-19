using System.Reflection;
using System.Runtime.ExceptionServices;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class DetectorOwnershipTests : IntegrationTestBase
{
    private sealed class CountingEdgeStore(IEdgeStore inner) : IEdgeStore
    {
        public int ScopedReads { get; private set; }
        public List<string> ScopedAnchors { get; } = [];
        public List<string> ScopedRoots { get; } = [];
        public List<string> ReturnedKinds { get; } = [];
        public int IncomingPages { get; private set; }
        public int OutgoingPages { get; private set; }

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            IncomingPages++;
            return inner.ReadIncomingPage(snapshotId, ownerIds, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            OutgoingPages++;
            return inner.ReadOutgoingPage(snapshotId, ownerIds, kinds, after, cancellationToken);
        }

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default)
        {
            ScopedReads++;
            ScopedAnchors.Add(anchorSymbolId);
            ScopedRoots.AddRange(rootSymbolIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            var evidence = inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
            ReturnedKinds.AddRange(evidence.Edges.Select(static edge => edge.Kind));
            return evidence;
        }

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples) =>
            inner.GetEdgeSites(snapshotId, edgeTriples);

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

    public class DeclarationProbe : DispatchProxy
    {
        public IDeclarationStore Target { get; set; } = null!;
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            try
            {
                return targetMethod.Invoke(Target, args);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
        }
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

    private static CSharpCompilation Compilation(IEnumerable<SyntaxTree> trees, string name)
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
        return CSharpCompilation.Create(name,
            trees.Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private sealed record Invocation(string Type, string Method, string TargetType, string TargetMethod, bool Bound);

    private static List<Invocation> InspectInvocations(IEnumerable<(string Path, SyntaxTree Tree)> trees, CSharpCompilation compilation)
    {
        var calls = new List<Invocation>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                var enclosing = invocation.Ancestors().Select(ancestor => model.GetDeclaredSymbol(ancestor))
                    .OfType<IMethodSymbol>().FirstOrDefault();
                var targetType = method?.ContainingType?.Name ?? string.Empty;
                var targetMethod = method?.Name ?? string.Empty;
                calls.Add(new Invocation(
                    enclosing?.ContainingType?.Name ?? string.Empty,
                    enclosing?.Name ?? string.Empty,
                    targetType,
                    targetMethod,
                    method != null));
            }
        }
        return calls;
    }

    private static List<Invocation> InspectTree((string Path, SyntaxTree Tree) tree)
    {
        var compilation = Compilation([tree.Tree], "Lurp.DetectorForbidden");
        var model = compilation.GetSemanticModel(tree.Tree);
        var calls = new List<Invocation>();
        foreach (var invocation in tree.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            var enclosing = invocation.Ancestors().Select(ancestor => model.GetDeclaredSymbol(ancestor))
                .OfType<IMethodSymbol>().FirstOrDefault();
            calls.Add(new Invocation(
                enclosing?.ContainingType?.Name ?? string.Empty,
                enclosing?.Name ?? string.Empty,
                method?.ContainingType?.Name ?? string.Empty,
                method?.Name ?? string.Empty,
                method != null));
        }
        return calls;
    }

    [Fact]
    public void Roslyn_AssembledAndRecomputedPaths_BindSameGraphAndEvidenceProjection()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees.Select(static tree => tree.Tree), "Lurp.DetectorOwnership");
        var calls = InspectInvocations(trees, compilation);
        var relevant = calls.Where(call =>
            call.TargetMethod is nameof(IEdgeStore.ReadScopedEvidence) or nameof(TraversalGraph.ReadUncertaintyEvidence) or
                nameof(UncertaintyDetector.PopulateUncertainties) or nameof(UncertaintyDetector.ComputeUncertainties) or
                nameof(IEdgeStore.ReadIncomingPage) or nameof(IEdgeStore.ReadOutgoingPage)).ToList();
        Assert.All(relevant, call => Assert.True(call.Bound, $"Unbound {call.TargetType}.{call.TargetMethod} in {call.Type}.{call.Method}"));

        var scopedCalls = relevant.Where(call => call.TargetMethod == nameof(IEdgeStore.ReadScopedEvidence) && call.Bound).ToList();
        Assert.Contains(scopedCalls, call => call.Type == nameof(TraversalGraph) && call.Method == "LoadScopedEvidence");
        Assert.Contains(scopedCalls, call => call.Type == nameof(SqliteIndexStore) && call.Method == nameof(SqliteIndexStore.ReadScopedEvidence));
        Assert.All(scopedCalls, call => Assert.True(
            call.Type == nameof(TraversalGraph) && call.Method == "LoadScopedEvidence" ||
            call.Type == nameof(SqliteIndexStore) && call.Method == nameof(SqliteIndexStore.ReadScopedEvidence)));

        var graphEvidenceCalls = relevant.Where(call => call.TargetMethod == nameof(TraversalGraph.ReadUncertaintyEvidence) && call.Bound).ToList();
        var detectorEvidenceCall = Assert.Single(graphEvidenceCalls);
        Assert.Equal(nameof(UncertaintyDetector), detectorEvidenceCall.Type);
        Assert.Equal(nameof(UncertaintyDetector.PopulateUncertainties), detectorEvidenceCall.Method);

        var populateCalls = relevant.Where(call => call.TargetMethod == nameof(UncertaintyDetector.PopulateUncertainties) && call.Bound).ToList();
        Assert.Contains(populateCalls, call => call.Type == nameof(ContextAssembler));
        Assert.Contains(populateCalls, call => call.Type == nameof(UncertaintyDetector) && call.Method == nameof(UncertaintyDetector.ComputeUncertainties));

        var computeCalls = relevant.Where(call => call.TargetMethod == nameof(UncertaintyDetector.ComputeUncertainties) && call.Bound).ToList();
        Assert.DoesNotContain(computeCalls, call => call.Type == nameof(UncertaintyDetector));

        var detectorType = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Single(type => type.Identifier.ValueText == nameof(UncertaintyDetector));
        var detectorMethodCalls = relevant.Where(call => call.Type == nameof(UncertaintyDetector)).ToList();
        Assert.DoesNotContain(detectorMethodCalls, call => call.TargetType == nameof(IEdgeStore));
        Assert.DoesNotContain(detectorType.DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString() == nameof(TraversalGraph));

        var assemblerType = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Single(type => type.Identifier.ValueText == nameof(ContextAssembler));
        var detectorCreations = assemblerType.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Where(creation => creation.Type.ToString() == nameof(UncertaintyDetector)).ToList();
        var detectorCreation = Assert.Single(detectorCreations);
        Assert.Contains(".TraversalGraph", detectorCreation.ArgumentList!.Arguments[0].Expression.ToString(), StringComparison.Ordinal);

        var graphCreations = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            .Where(creation => creation.Type.ToString() == nameof(TraversalGraph)).ToList();
        Assert.Equal(3, graphCreations.Count);
        Assert.Contains(graphCreations, creation =>
            creation.Ancestors().OfType<ClassDeclarationSyntax>().Any(type => type.Identifier.ValueText == "GraphQueryEngine"));
        Assert.DoesNotContain(graphCreations, creation =>
            creation.Ancestors().OfType<ClassDeclarationSyntax>().Any(type => type.Identifier.ValueText == nameof(UncertaintyDetector)));

        var forbidden = new List<string>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                if (method == null) continue;
                var enclosing = invocation.Ancestors().OfType<ClassDeclarationSyntax>()
                    .FirstOrDefault()?.Identifier.ValueText;
                if (enclosing == nameof(UncertaintyDetector) &&
                    (method.ContainingType?.Name is nameof(IEdgeStore) or nameof(DeclarationReadStore) or nameof(SqliteIndexStore)) &&
                    (method.Name is nameof(IEdgeStore.ReadIncomingPage) or nameof(IEdgeStore.ReadOutgoingPage) or
                        nameof(IDeclarationStore.GetSymbolSource) or nameof(IDeclarationStore.GetDeclarationLocations) or
                        nameof(IDeclarationStore.GetAccessorsBySymbol)))
                    forbidden.Add($"{Path.GetFileName(path)}: {method.ContainingType?.Name}.{method.Name}");
            }
        }
        Assert.Empty(forbidden);

        var control = CSharpSyntaxTree.ParseText("""
            namespace Synthetic;
            public sealed class UncertaintyDetector
            {
                private readonly IEdgeStore _store = null!;
                private readonly IDeclarationStore _declarations = null!;
                private readonly string _snapshot = string.Empty;
                public void Bad()
                {
                    _ = _store.ReadIncomingPage(_snapshot, [], null);
                    _ = _store.ReadOutgoingPage(_snapshot, [], null);
                    _ = _declarations.GetSymbolSource("id", _snapshot, default);
                    _ = _declarations.GetDeclarationLocations("id", _snapshot);
                    _ = _declarations.GetAccessorsBySymbol(_snapshot, []);
                    _ = new TraversalGraph(_store, _declarations, _snapshot);
                }
            }
            """, path: "ForbiddenSpecimen.cs");
        var controlCalls = InspectTree(("ForbiddenSpecimen.cs", control));
        Assert.Contains(controlCalls, call => call.TargetType == nameof(IEdgeStore) && call.TargetMethod == nameof(IEdgeStore.ReadIncomingPage));
        Assert.Contains(controlCalls, call => call.TargetType == nameof(IEdgeStore) && call.TargetMethod == nameof(IEdgeStore.ReadOutgoingPage));
        Assert.Contains(controlCalls, call => call.TargetType == nameof(IDeclarationStore) && call.TargetMethod == nameof(IDeclarationStore.GetSymbolSource));
        Assert.Contains(controlCalls, call => call.TargetType == nameof(IDeclarationStore) && call.TargetMethod == nameof(IDeclarationStore.GetDeclarationLocations));
        Assert.Contains(controlCalls, call => call.TargetType == nameof(IDeclarationStore) && call.TargetMethod == nameof(IDeclarationStore.GetAccessorsBySymbol));
        Assert.Contains(control.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString() == nameof(TraversalGraph));
    }

    [Fact]
    public async Task Detection_UsesOneScopedReadAndNoSourceReads_ReusingCacheOnRecompute()
    {
        CreateProject("Detect", new Dictionary<string, string>
        {
            ["Detect.cs"] = """
                namespace Detect;
                public class Foo { }
                public static class Entry
                {
                    public static void Run()
                    {
                        System.Type.GetType("Detect.Foo");
                    }
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::Detect.Entry.Run");
        using var store = OpenStore(DbPath);
        var edges = new CountingEdgeStore(store);
        var declarationsProxy = DispatchProxy.Create<IDeclarationStore, DeclarationProbe>();
        var declarationProbe = (DeclarationProbe)declarationsProxy;
        declarationProbe.Target = store;
        var graph = new TraversalGraph(edges, declarationsProxy, snapshotId, false);
        graph.RequestCache.PrepareDeclarationFacts([anchorId], CancellationToken.None);
        declarationProbe.Calls.Clear();
        var detector = new UncertaintyDetector(graph, declarationsProxy, snapshotId, SymbolId.Parse(anchorId), false, null, [],
            CancellationToken.None);
        var capsule = new ContextCapsule(new CapsuleAnchor(anchorId, "Detect.Entry.Run", "Method", "public static void Run() { }"));
        capsule.Contracts.Rows.Add(new QueryRow(QueryDirections.Incoming, QueryRoutes.Direct, nameof(EdgeKind.Calls),
            Provenance.CompilerProved, new QueryRowSymbol(anchorId, "Detect.Entry.Run", "Method", null, null),
            anchorId, anchorId, 0, false, [], []));

        detector.PopulateUncertainties(capsule, []);
        Assert.Equal(1, edges.ScopedReads);
        Assert.Equal([anchorId], edges.ScopedAnchors);
        Assert.Contains(nameof(EdgeKind.ReflectionNameCandidate), edges.ReturnedKinds);
        Assert.Contains(nameof(EdgeKind.ReflectionTargetUnknown), edges.ReturnedKinds);
        Assert.Equal(0, edges.IncomingPages);
        Assert.Equal(0, edges.OutgoingPages);
        Assert.Equal([nameof(IDeclarationStore.GetGeneratedOnlySourceSymbolIds)], declarationProbe.Calls.Distinct().ToList());

        var recomputed = detector.ComputeUncertainties(capsule, []);
        Assert.Equal(1, edges.ScopedReads);
        Assert.Equal(0, edges.IncomingPages);
        Assert.Equal(0, edges.OutgoingPages);
        Assert.Equal([nameof(IDeclarationStore.GetGeneratedOnlySourceSymbolIds)], declarationProbe.Calls.Distinct().ToList());
        Assert.Contains(recomputed.SelectMany(static group => group.Items), entry => entry.RelationshipKind == nameof(EdgeKind.ReflectionNameCandidate));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledEdges = new CountingEdgeStore(store);
        var cancelledGraph = new TraversalGraph(cancelledEdges, declarationsProxy, snapshotId, false);
        var cancelledDetector = new UncertaintyDetector(cancelledGraph, declarationsProxy, snapshotId, SymbolId.Parse(anchorId),
            false, null, [], cancelled.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => cancelledDetector.PopulateUncertainties(capsule, []));
        Assert.Equal(0, cancelledEdges.ScopedReads);
    }
}
