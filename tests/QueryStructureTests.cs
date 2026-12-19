using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class QueryStructureTests : IntegrationTestBase
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static List<(string Path, SyntaxTree Tree)> SourceTrees()
    {
        var root = TestRepoRoot.Find();
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(static path => (Path: path, Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)))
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
        return CSharpCompilation.Create("Lurp.QueryStructure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static TypeDeclarationSyntax? FindType(IEnumerable<(string Path, SyntaxTree Tree)> trees, string name) =>
        trees.SelectMany(static tree => tree.Tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            .SingleOrDefault(type => type.Identifier.ValueText == name);

    private static MethodDeclarationSyntax? FindMethod(TypeDeclarationSyntax type, string name) =>
        type.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(method => method.Identifier.ValueText == name);

    private static IMethodSymbol? BoundMethod(SemanticModel model, InvocationExpressionSyntax invocation)
    {
        var info = model.GetSymbolInfo(invocation);
        return info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
    }

    [Fact]
    public void SharedWalk()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var engineType = FindType(trees, "GraphQueryEngine");
        Assert.NotNull(engineType);
        var creations = engineType!.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>()
            .Select(static creation => creation is ObjectCreationExpressionSyntax explicitCreation
                ? explicitCreation.Type.ToString()
                : "target-typed")
            .ToList();
        Assert.Contains(nameof(TraversalGraph), creations);
        Assert.Contains(nameof(ReachabilityWalk), creations);

        var model = compilation.GetSemanticModel(engineType.SyntaxTree);
        var calls = engineType.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => BoundMethod(model, invocation))
            .Where(static method => method != null)
            .ToList();
        Assert.Contains(calls, method => method!.Name == "Read" && method.ContainingType?.Name == "EdgeSiteSelection");
        Assert.Contains(calls, method => method!.Name == "GetParts" && method.ContainingType?.Name == nameof(DeclarationRequestCache));
        Assert.Contains(calls, method => method!.Name == "CountIncomingEdges" && method.ContainingType?.Name == nameof(IEdgeStore));
        Assert.Contains(calls, method => method!.Name == "CountOutgoingEdges" && method.ContainingType?.Name == nameof(IEdgeStore));

        var cacheType = FindType(trees, "DeclarationRequestCache");
        Assert.NotNull(cacheType);
        var cacheModel = compilation.GetSemanticModel(cacheType!.SyntaxTree);
        var partsCalls = cacheType.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => BoundMethod(cacheModel, invocation))
            .Where(static method => method != null)
            .ToList();
        Assert.Contains(partsCalls, method => method!.Name == "GetDeclarationParts" &&
                                               method.ContainingType?.Name == nameof(IDeclarationStore));

        var edgeInterface = compilation.GetTypeByMetadataName("Lurp.Storage.IEdgeStore");
        Assert.NotNull(edgeInterface);
        var edgeMemberNames = edgeInterface!.GetMembers().OfType<IMethodSymbol>()
            .Select(static method => method.Name).ToHashSet(StringComparer.Ordinal);
        var queryTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "GraphQueryEngine", "EdgeSiteSelection", "QueryHandler", "QueryRequest", "QueryBinding",
            "QueryResponse", "QueryAnchor", "QuerySpan", "QueryFacet", "QueryUnresolved", "QueryUnresolvedGroup",
            "QueryUnmodeled", "QueryScan", "QueryDirections", "QueryStopReasons", "RegistrationMarkers",
            "QueryCount", "QueryCounts", "QueryRow", "QueryRowSymbol", "QueryRowSite", "QueryGroup", "QueryGroupKeys", "QueryRoutes",
            "QuerySource", "QuerySourceRange", "QueryEvidenceEntry", "QueryEvidenceLevels", "QueryEvidence",
            "QueryEvidencePrepared", "QueryEvidenceRender", "QuerySourceTable"
        };
        var edgeStoreCalls = new HashSet<(string Type, string Method)>();
        var engineCreators = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, tree) in trees)
        {
            foreach (var type in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
                         .Where(type => queryTypes.Contains(type.Identifier.ValueText)))
            {
                var typeModel = compilation.GetSemanticModel(tree);
                foreach (var invocation in type.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var method = BoundMethod(typeModel, invocation);
                    if (method == null)
                        continue;
                    var containing = method.ContainingType;
                    if ((containing?.Name == nameof(IEdgeStore) ||
                         containing?.AllInterfaces.Any(face => face.Name == nameof(IEdgeStore)) == true) &&
                        edgeMemberNames.Contains(method.Name))
                        edgeStoreCalls.Add((type.Identifier.ValueText, method.Name));
                }

                foreach (var creation in type.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                {
                    if (creation is ObjectCreationExpressionSyntax explicitCreation &&
                        explicitCreation.Type.ToString() == "GraphQueryEngine")
                        engineCreators.Add(type.Identifier.ValueText);
                }

                foreach (var literal in type.DescendantNodes().OfType<LiteralExpressionSyntax>()
                             .Where(static literal => literal.IsKind(SyntaxKind.StringLiteralExpression)))
                {
                    var value = typeModel.GetConstantValue(literal);
                    if (!value.HasValue || value.Value is not string text)
                        continue;
                    Assert.DoesNotContain("FROM edges", text, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("JOIN edges", text, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("FROM edge_sites", text, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("JOIN edge_sites", text, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        Assert.Equal(
            new HashSet<(string Type, string Method)>
            {
                ("GraphQueryEngine", "CountIncomingEdges"),
                ("GraphQueryEngine", "CountOutgoingEdges"),
                ("GraphQueryEngine", nameof(IEdgeStore.GetEdgesAtSites)),
                ("EdgeSiteSelection", nameof(IEdgeStore.GetEdgeSites)),
                ("EdgeSiteSelection", nameof(IEdgeStore.GetEdgesAtSites))
            },
            edgeStoreCalls);
        Assert.Equal(["QueryHandler"], engineCreators.ToArray());
    }

    [Fact]
    public void OneSpanReader()
    {
        var trees = SourceTrees();
        var probe = CSharpSyntaxTree.ParseText("""
            namespace Lurp.Storage;
            class ForbiddenSpanBinder
            {
                void Bind(Microsoft.Data.Sqlite.SqliteCommand command)
                {
                    command.CommandText = "SELECT d.full_start, dv.content FROM declarations d JOIN document_versions dv ON dv.document_version_id = d.document_version_id;";
                }
            }
            """);
        var compilation = Compilation(trees).AddSyntaxTrees(probe);

        Assert.DoesNotContain(trees.SelectMany(static tree => tree.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()),
            method => method.Identifier.ValueText == "GetSymbolSpanContents");
        Assert.DoesNotContain(trees.SelectMany(static tree => tree.Tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()),
            type => type.Identifier.ValueText == "SymbolSpanContent");

        var declarationType = FindType(trees, "DeclarationReadStore");
        Assert.NotNull(declarationType);
        var viewColumns = FindMethod(declarationType!, "ViewColumns");
        Assert.NotNull(viewColumns);
        var declarationModel = compilation.GetSemanticModel(declarationType!.SyntaxTree);
        var viewColumnsSymbol = declarationModel.GetDeclaredSymbol(viewColumns!);
        Assert.NotNull(viewColumnsSymbol);
        var references = new List<string>();
        foreach (var (_, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var target = BoundMethod(model, invocation);
                if (!SymbolEqualityComparer.Default.Equals(target, viewColumnsSymbol))
                    continue;
                var enclosing = invocation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                references.Add(enclosing?.Identifier.ValueText ?? string.Empty);
            }
        }
        Assert.NotEmpty(references);
        Assert.All(references, method => Assert.Equal("GetDeclarationParts", method));

        string Callees(string methodName)
        {
            var method = FindMethod(declarationType!, methodName);
            Assert.NotNull(method);
            return string.Join(',', method!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(invocation => BoundMethod(declarationModel, invocation)?.Name)
                .Where(static name => name != null)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal));
        }

        Assert.Contains("ReadSingleSymbolParts", Callees("GetSymbolSource"), StringComparison.Ordinal);
        Assert.Contains("GetDeclarationParts", Callees("ReadSingleSymbolParts"), StringComparison.Ordinal);
        Assert.Contains("ReadSingleSymbolParts", Callees("GetSurroundingLines"), StringComparison.Ordinal);
        Assert.Contains("GetSymbolSource", Callees("GetContainingTypeSource"), StringComparison.Ordinal);

        static string? SqlTextFor(ExpressionSyntax expression, SemanticModel model)
        {
            if (model.GetConstantValue(expression) is { HasValue: true, Value: string constant })
                return constant;
            if (expression is InvocationExpressionSyntax invocation)
            {
                var target = BoundMethod(model, invocation);
                var declaration = target?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                if (declaration != null)
                    return declaration.ToString();
            }
            if (expression is MemberAccessExpressionSyntax memberAccess)
            {
                var symbol = model.GetSymbolInfo(memberAccess).Symbol;
                var declaration = symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                if (declaration != null)
                    return declaration.ToString();
            }
            return expression.ToString();
        }

        var spanPattern = new Regex(@"\b(full_start|full_end|signature_start|signature_end|body_start|body_end|name_start|name_end)\b", RegexOptions.CultureInvariant);
        var contentPattern = new Regex(@"(?<!length\()\bdv\.content\b(?!\s+IS\s+NOT\s+NULL)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var binders = new HashSet<(string Type, string Method)>();
        foreach (var tree in trees.Select(static item => item.Tree).Append(probe))
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var assignment in tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.Left is not MemberAccessExpressionSyntax member ||
                    member.Name.Identifier.ValueText != "CommandText")
                    continue;
                var text = SqlTextFor(assignment.Right, model);
                if (text == null || !spanPattern.IsMatch(text) || !contentPattern.IsMatch(text))
                    continue;
                var enclosingType = assignment.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? string.Empty;
                var enclosingMethod = assignment.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? string.Empty;
                binders.Add((enclosingType, enclosingMethod));
            }
        }

        Assert.Contains(("ForbiddenSpanBinder", "Bind"), binders);
        binders.Remove(("ForbiddenSpanBinder", "Bind"));
        Assert.Equal(
            new HashSet<(string Type, string Method)>
            {
                ("DeclarationReadStore", "GetDeclarationParts"),
                ("DeclarationReadStore", "GetDeclarationLocations"),
                ("DeclarationReadStore", "LoadTransitionCandidates")
            },
            binders);
    }

    private static string FixtureSource() => """
        namespace S;
        public interface IGo { void Go(); }
        public class Base : IGo
        {
            public virtual void Go() { Util(); }
            public void Util() { }
            public int Count { get; set; }
        }
        public class Impl : Base
        {
            public override void Go() { base.Go(); }
        }
        public class Caller
        {
            public void ViaInterface(IGo g) { g.Go(); }
            public void ViaBase(Base b) { b.Go(); _ = b.Count; }
        }
        """;

    private sealed class PageRecorder(IEdgeStore inner) : IEdgeStore
    {
        public List<string> Calls { get; } = [];

        private void Record(string method, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, object? after) =>
            Calls.Add($"{method}|{string.Join(',', ownerIds.Order(StringComparer.Ordinal))}|{(kinds == null ? "*" : string.Join(',', kinds.Order(StringComparer.Ordinal)))}|{after}");

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            Record("ReadIncomingPage", ownerIds, kinds, after);
            return inner.ReadIncomingPage(snapshotId, ownerIds, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            Record("ReadOutgoingPage", ownerIds, kinds, after);
            return inner.ReadOutgoingPage(snapshotId, ownerIds, kinds, after, cancellationToken);
        }

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);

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

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
    }

    private sealed record WalkResult(
        int CompletedDepth, List<string> Seeds, List<string> States, List<string> Witnesses,
        List<string> PathCounts, List<string> LastLevel, List<string> Coverage, List<string> Pages);

    private static string EdgeKey(EdgeRecord? edge) => edge == null
        ? "-"
        : $"{edge.SourceSymbolId}>{edge.TargetSymbolId}:{edge.Kind}:{edge.Provenance}:{edge.SourceDocumentPath}:{edge.SourceStartLine}:{edge.SourceStartColumn}:{edge.SourceEndLine}:{edge.SourceEndColumn}:{edge.IsCrossGenerated}:{edge.TypeArgumentsJson}:{edge.ReceiverTypeConstraintsJson}:{string.Join(';', edge.Sites.Select(static site => $"{site.DocumentPath}:{site.StartLine}:{site.StartColumn}:{site.EndLine}:{site.EndColumn}"))}";

    private static string SupportCandidatesKey(ReachabilityWalk.Witness witness)
    {
        var property = typeof(ReachabilityWalk.Witness).GetProperty("SupportCandidates", InstanceMembers);
        if (property?.GetValue(witness) is not System.Collections.IEnumerable candidates)
            return string.Empty;
        var parts = new List<string>();
        foreach (var candidate in candidates)
        {
            var type = candidate.GetType();
            var edge = type.GetProperty("Edge", InstanceMembers)!.GetValue(candidate) as EdgeRecord;
            var access = type.GetProperty("ParentAccess", InstanceMembers)!.GetValue(candidate);
            var supports = type.GetProperty("Supports", InstanceMembers)!.GetValue(candidate);
            parts.Add($"{EdgeKey(edge)}:{access}:{supports}");
        }
        return string.Join(',', parts);
    }

    private static string WitnessKey(ReachabilityWalk.Witness witness) =>
        $"{witness.Parent}|{EdgeKey(witness.Edge)}|{witness.ParentAccess}|{EdgeKey(witness.Read?.Edge)}|{witness.Read?.ParentAccess}|{EdgeKey(witness.Write?.Edge)}|{witness.Write?.ParentAccess}|{EdgeKey(witness.Dispatch)}|{witness.HasFrameworkEdge}|{EdgeKey(witness.Support?.Edge)}|{witness.Support?.ParentAccess}|{SupportCandidatesKey(witness)}";

    private static WalkResult RunWalk(
        SqliteIndexStore store, string snapshotId, string anchorId, ImpactDirection direction,
        ReachabilityWalk.Policy policy, int mode)
    {
        var recorder = new PageRecorder(store);
        var graph = new TraversalGraph(recorder, store, snapshotId, includeGenerated: false);
        var kinds = ImpactReachability.DefaultTraversalKinds;
        ReachabilityWalk walk;
        if (mode == 0)
        {
            walk = new ReachabilityWalk(graph, anchorId, direction, kinds, null, policy, CancellationToken.None);
        }
        else
        {
            var walkType = typeof(ReachabilityWalk);
            var hooksType = walkType.GetNestedType("Hooks", BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("ReachabilityWalk.Hooks is missing.");
            var hooks = mode == 1
                ? null
                : hooksType.GetConstructors(InstanceMembers).Single(candidate => candidate.GetParameters().Length == 4)
                    .Invoke([null, null, null, null]);
            var constructor = walkType.GetConstructors(InstanceMembers).Single(candidate => candidate.GetParameters().Length == 8);
            walk = (ReachabilityWalk)constructor.Invoke([graph, anchorId, direction, kinds, null, policy, CancellationToken.None, hooks]);
        }

        walk.AdvanceTo(3);
        if (walk.CompletedDepth == 3 && walk.LastLevel.Count > 0)
            walk.PrepareLastLevel();
        return new WalkResult(
            walk.CompletedDepth,
            [.. walk.Seeds],
            walk.DepthByState.OrderBy(static pair => pair.Key, ReachabilityWalk.StateOrder)
                .Select(static pair => $"{pair.Key}={pair.Value}").ToList(),
            walk.Witnesses.OrderBy(static pair => pair.Key, ReachabilityWalk.StateOrder)
                .Select(static pair => $"{pair.Key}=>{WitnessKey(pair.Value)}").ToList(),
            walk.PathCounts.OrderBy(static pair => pair.Key, ReachabilityWalk.StateOrder)
                .Select(static pair => $"{pair.Key}={pair.Value}").ToList(),
            walk.LastLevel.Select(static state => state.ToString()).ToList(),
            walk.Coverage.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => $"{pair.Key}={pair.Value}").ToList(),
            [.. recorder.Calls]);
    }


    [Fact]
    public void OneInterfaceRule()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var graphType = FindType(trees, "TraversalGraph");
        Assert.NotNull(graphType);
        var graphMethod = FindMethod(graphType!, "IsInterfaceMember");
        Assert.NotNull(graphMethod);
        var graphModel = compilation.GetSemanticModel(graphType!.SyntaxTree);
        var target = graphModel.GetDeclaredSymbol(graphMethod!);
        Assert.NotNull(target);

        var callers = new List<(string Type, string Method)>();
        foreach (var (_, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var bound = BoundMethod(model, invocation);
                if (!SymbolEqualityComparer.Default.Equals(bound, target))
                    continue;
                var method = invocation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                var type = invocation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                callers.Add((type?.Identifier.ValueText ?? string.Empty, method?.Identifier.ValueText ?? string.Empty));
            }
        }

        Assert.Contains(("ContextTierContext", "IsProvedInterfaceDispatch"), callers);
        Assert.Contains(callers, caller => caller.Type == "GraphQueryEngine");

        var dispatchReaders = new List<(string Type, string Method)>();
        foreach (var (_, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var member in tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                if (member.Name.Identifier.ValueText != nameof(SymbolMetadataKeys.TypeKind))
                    continue;
                var enclosing = member.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                var enclosingType = member.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                var typeName = enclosingType?.Identifier.ValueText ?? string.Empty;
                var methodName = enclosing?.Identifier.ValueText ?? string.Empty;
                var body = enclosing?.ToFullString() ?? string.Empty;
                if (body.Contains("\"Interface\"", StringComparison.Ordinal))
                    dispatchReaders.Add((typeName, methodName));
            }
        }

        Assert.Equal([("TraversalGraph", "IsInterfaceMember")], dispatchReaders.Distinct().ToList());
    }

    [Fact]
    public async Task NullOptionsKeepTheWalk()
    {
        CreateProject("Struct", new Dictionary<string, string> { ["Struct.cs"] = FixtureSource() });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::S.Base.Go");
        using var store = HandlerBootstrap.OpenStore(DbPath);

        foreach (var (direction, policy) in new[]
                 {
                     (ImpactDirection.Downstream, ReachabilityWalk.Policy.Impact),
                     (ImpactDirection.Upstream, ReachabilityWalk.Policy.CallerTier)
                 })
        {
            var baseline = RunWalk(store, snapshotId, anchorId, direction, policy, 0);
            Assert.True(baseline.States.Count > 1,
                $"No reached states for {direction}/{policy}: {string.Join(",", baseline.States)}");
            Assert.NotEmpty(baseline.Pages);
            var baselineText = JsonSerializer.Serialize(baseline);
            Assert.Equal(baselineText, JsonSerializer.Serialize(RunWalk(store, snapshotId, anchorId, direction, policy, 1)));
            Assert.Equal(baselineText, JsonSerializer.Serialize(RunWalk(store, snapshotId, anchorId, direction, policy, 2)));
        }
    }
}
