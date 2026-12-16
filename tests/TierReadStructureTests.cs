using System.Reflection;
using System.Runtime.ExceptionServices;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class TierReadStructureTests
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
        return CSharpCompilation.Create("Lurp.TierReadStructure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static TypeDeclarationSyntax? FindType(IEnumerable<(string Path, SyntaxTree Tree)> trees, string name) =>
        trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            .SingleOrDefault(type => type.Identifier.ValueText == name);

    private static MethodDeclarationSyntax? FindMethod(SyntaxNode type, string name) =>
        type.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(method => method.Identifier.ValueText == name);

    [Fact]
    public void AllSevenTierBuilders_UseCandidateEnumeration_AndNoEagerBuildOrSingletonReads()
    {
        var trees = SourceTrees();
        var compilation = Compilation(trees);
        var interfaceType = FindType(trees, nameof(IContextTierBuilder));
        Assert.NotNull(interfaceType);
        var interfaceMethods = interfaceType!.Members.OfType<MethodDeclarationSyntax>()
            .Select(method => method.Identifier.ValueText).ToList();
        Assert.Contains(nameof(IContextTierBuilder.EnumerateCandidates), interfaceMethods);
        Assert.Contains("Context", interfaceType.Members.OfType<PropertyDeclarationSyntax>()
            .Select(property => property.Identifier.ValueText));
        Assert.DoesNotContain("Build", interfaceMethods);
        Assert.Equal(7, ContextAssembler.TierNames.Length);

        var builders = trees.SelectMany(tree => tree.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Where(type => type.BaseList?.Types.Any(baseType => baseType.Type.ToString() == nameof(IContextTierBuilder)) == true)
            .ToList();
        Assert.Equal(7, builders.Count);
        Assert.Equal(
            ["ContractsTierBuilder", "DirectCalleesTierBuilder", "DirectCallersTierBuilder",
                "RegisteredImplementationsTierBuilder", "RelevantTestsTierBuilder",
                "SecondDegreeContextTierBuilder", "SurroundingSiblingsTierBuilder"],
            builders.Select(builder => builder.Identifier.ValueText).Order(StringComparer.Ordinal).ToArray());
        foreach (var builder in builders)
        {
            Assert.NotNull(FindMethod(builder, nameof(IContextTierBuilder.EnumerateCandidates)));
            Assert.Null(builder.Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(method => method.Identifier.ValueText == "Build"));
            Assert.DoesNotContain(builder.DescendantNodes(), node => node is ThrowStatementSyntax &&
                (node.ToString().Contains("NotImplementedException", StringComparison.Ordinal) ||
                 node.ToString().Contains("NotSupportedException", StringComparison.Ordinal)));
        }

        var registry = FindType(trees, "ContextAssembler")!
            .Members.OfType<FieldDeclarationSyntax>()
            .Single(field => field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "TierBuilders"));
        Assert.Equal(7, registry.Declaration.Variables.Single().Initializer!.Value.DescendantNodes()
            .Count(node => node is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax));

        var assemblerType = FindType(trees, "ContextAssembler")!;
        var buildTierPage = FindMethod(assemblerType, nameof(ContextAssembler.BuildTierPage))!;
        var model = compilation.GetSemanticModel(buildTierPage.SyntaxTree);
        Assert.Contains(buildTierPage.DescendantNodes().OfType<InvocationExpressionSyntax>(), invocation =>
        {
            var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            return method?.Name == nameof(ContextTierContext.ListEligibleCandidates) &&
                   method.ContainingType?.Name == nameof(ContextTierContext);
        });
        Assert.Contains(buildTierPage.DescendantNodes().OfType<InvocationExpressionSyntax>(), invocation =>
        {
            var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            return method?.Name == nameof(ContextTierContext.MaterializeCandidates) &&
                   method.ContainingType?.Name == nameof(ContextTierContext);
        });

        var budgeterType = FindType(trees, "ContextBudgeter")!;
        var budgeterModel = compilation.GetSemanticModel(budgeterType.SyntaxTree);
        var budgeterNames = budgeterType.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => budgeterModel.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .Where(method => method?.ContainingType?.Name == nameof(ContextTierContext))
            .Select(method => method!.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains(nameof(ContextTierContext.HasEligibleCandidate), budgeterNames);
        Assert.Contains(nameof(ContextTierContext.EnumerateEligibleCandidates), budgeterNames);
        Assert.Contains(nameof(ContextTierContext.MaterializeCandidates), budgeterNames);

        var tierContextType = FindType(trees, "ContextTierContext")!;
        var tierContextModel = compilation.GetSemanticModel(tierContextType.SyntaxTree);
        var filterCalls = tierContextType.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(invocation => (tierContextModel.GetSymbolInfo(invocation).Symbol as IMethodSymbol)?.Name == "FilterEligible")
            .ToList();
        Assert.True(filterCalls.Count >= 3, "List, chunked enumeration and first-match eligibility must share FilterEligible.");

        var tierPathTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(ContextTierContext), nameof(TraversalGraph), nameof(ContextUpstreamProjection),
            nameof(ReachabilityWalk), nameof(DispatchEligibility), nameof(ContractsTierBuilder),
            nameof(DirectCalleesTierBuilder), nameof(DirectCallersTierBuilder),
            nameof(RegisteredImplementationsTierBuilder), nameof(RelevantTestsTierBuilder),
            nameof(SecondDegreeContextTierBuilder), nameof(SurroundingSiblingsTierBuilder),
            nameof(ContextBudgeter), nameof(ContextAssembler), nameof(UncertaintyDetector)
        };
        var singletonNames = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(IDeclarationStore.GetSymbolInfo), nameof(IDeclarationStore.GetSymbolSource),
            nameof(IDeclarationStore.GetDeclarationLocations), "GetAccessorsForSymbol"
        };
        var directReads = new List<string>();
        foreach (var (path, tree) in trees)
        {
            var typeDeclarations = tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(type => tierPathTypes.Contains(type.Identifier.ValueText))
                .ToList();
            if (typeDeclarations.Count == 0)
                continue;
            var treeModel = compilation.GetSemanticModel(tree);
            foreach (var invocation in typeDeclarations.SelectMany(type => type.DescendantNodes().OfType<InvocationExpressionSyntax>()))
            {
                var method = treeModel.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                if (method == null)
                    continue;
                if (!singletonNames.Contains(method.Name) &&
                    method.Name != nameof(IDeclarationStore.GetAccessorsBySymbol))
                    continue;
                if (method.Name is nameof(IDeclarationStore.GetAccessorsBySymbol) &&
                    method.ContainingType?.Name is nameof(IDeclarationStore) or nameof(SqliteIndexStore) or "DeclarationReadStore")
                {
                    directReads.Add($"{path}:{invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {invocation}");
                    continue;
                }
                if (singletonNames.Contains(method.Name) &&
                    method.ContainingType?.Name is nameof(IDeclarationStore) or nameof(SqliteIndexStore) or "DeclarationReadStore")
                    directReads.Add($"{path}:{invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {invocation}");
            }
        }
        Assert.Empty(directReads);
        Assert.DoesNotContain(trees, tree => tree.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Any(method => method.Identifier.ValueText == "GetAccessorsForSymbol"));
    }

    public class DeclarationProbe : DispatchProxy
    {
        public IDeclarationStore Target { get; set; } = null!;
        public List<string> Calls { get; } = [];
        public CancellationTokenSource? CancelOn { get; set; }
        public HashSet<string> CancelMethods { get; } = new(StringComparer.Ordinal);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            object? result;
            try
            {
                result = targetMethod.Invoke(Target, args);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
            if (CancelOn != null && CancelMethods.Contains(targetMethod.Name))
                CancelOn.Cancel();
            return result;
        }
    }

    private static IDeclarationStore Probe(IDeclarationStore target, out DeclarationProbe probe)
    {
        var proxy = DispatchProxy.Create<IDeclarationStore, DeclarationProbe>();
        probe = (DeclarationProbe)(object)proxy;
        probe.Target = target;
        return proxy;
    }

    private static (ContextTierContext Context, IDeclarationStore Store, DeclarationProbe Probe, IEdgeStore Edges)
        Fixture(int callerCount, CancellationToken cancellationToken = default)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        var anchor = SymbolId.Compose("M:Ns.Anchor", "Asm");
        declarations.Add(anchor, "Ns.Anchor");
        var edges = new List<EdgeRecord>();
        for (var index = 0; index < callerCount; index++)
        {
            var caller = SymbolId.Compose($"M:Ns.Caller{index:D3}", "Asm");
            declarations.Add(caller, $"Ns.Caller{index:D3}", IndexedSymbolKind.Method, "source");
            edges.Add(new EdgeRecord
            {
                SnapshotId = "snap",
                SourceSymbolId = caller,
                TargetSymbolId = anchor,
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0"
            });
        }
        var store = Probe(declarations, out var probe);
        var context = new ContextTierContext(new FakeCapsuleEdgeStore(edges), store, "snap",
            SymbolId.Parse(anchor), 1, true, null, cancellationToken);
        return (context, store, probe, new FakeCapsuleEdgeStore(edges));
    }

    [Fact]
    public void TierPage_UsesSharedBatchCache_WithNoSingletonOrPerItemReads()
    {
        var (context, _, probe, _) = Fixture(60);
        var builder = new DirectCallersTierBuilder(context);
        var items = context.MaterializeCandidates(context.ListEligibleCandidates(builder));
        Assert.Equal(60, items.Count);
        Assert.Contains(nameof(IDeclarationStore.GetSymbolInfos), probe.Calls);
        Assert.Contains(nameof(IDeclarationStore.GetDeclarationParts), probe.Calls);
        Assert.Contains(nameof(IDeclarationStore.GetDeclarationDocuments), probe.Calls);
        Assert.DoesNotContain(nameof(IDeclarationStore.GetSymbolInfo), probe.Calls);
        Assert.DoesNotContain("GetAccessorsForSymbol", probe.Calls);
        Assert.DoesNotContain(nameof(IDeclarationStore.GetSymbolSource), probe.Calls);
        Assert.DoesNotContain(nameof(IDeclarationStore.GetDeclarationLocations), probe.Calls);
        Assert.Equal(1, probe.Calls.Count(name => name == nameof(IDeclarationStore.GetDeclarationParts)));
        Assert.Equal(1, probe.Calls.Count(name => name == nameof(IDeclarationStore.GetDeclarationDocuments)));

        var again = context.MaterializeCandidates(context.ListEligibleCandidates(builder));
        Assert.Equal(60, again.Count);
        Assert.Equal(1, probe.Calls.Count(name => name == nameof(IDeclarationStore.GetDeclarationParts)));
        Assert.Equal(1, probe.Calls.Count(name => name == nameof(IDeclarationStore.GetDeclarationDocuments)));
    }

    [Fact]
    public void Cancellation_StopsEligibilityDocumentReadsAndProjection()
    {
        var (preCancelled, _, _, _) = Fixture(4);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (cancelledContext, cancelledStore, cancelledProbe, _) = Fixture(4, cts.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => cancelledContext.ListEligibleCandidates(new DirectCallersTierBuilder(cancelledContext)));
        _ = preCancelled;

        var (eligibilityContext, _, eligibilityProbe, _) = Fixture(4);
        using var eligibilityCts = new CancellationTokenSource();
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(SymbolId.Compose("M:Ns.Anchor", "Asm"), "Ns.Anchor");
        for (var index = 0; index < 4; index++)
            declarations.Add(SymbolId.Compose($"M:Ns.Caller{index:D3}", "Asm"), $"Ns.Caller{index:D3}");
        var probing = Probe(declarations, out var probe);
        probe.CancelOn = eligibilityCts;
        probe.CancelMethods.Add(nameof(IDeclarationStore.GetSymbolInfos));
        var eligibilityEdges = new List<EdgeRecord>();
        for (var index = 0; index < 4; index++)
            eligibilityEdges.Add(new EdgeRecord
            {
                SnapshotId = "snap",
                SourceSymbolId = SymbolId.Compose($"M:Ns.Caller{index:D3}", "Asm"),
                TargetSymbolId = SymbolId.Compose("M:Ns.Anchor", "Asm"),
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0"
            });
        var eligibility = new ContextTierContext(new FakeCapsuleEdgeStore(eligibilityEdges), probing, "snap",
            SymbolId.Parse(SymbolId.Compose("M:Ns.Anchor", "Asm")), 1, true, null, eligibilityCts.Token);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            eligibility.ListEligibleCandidates(new DirectCallersTierBuilder(eligibility)));
        Assert.Contains(nameof(IDeclarationStore.GetSymbolInfos), probe.Calls);

        var (documentContext, documentStore, documentProbe, _) = Fixture(4);
        using var documentCts = new CancellationTokenSource();
        var documentDeclarations = new FakeCapsuleDeclarationStore();
        documentDeclarations.Add(SymbolId.Compose("M:Ns.Anchor", "Asm"), "Ns.Anchor");
        var documentEdges = new List<EdgeRecord>();
        for (var index = 0; index < 2; index++)
        {
            var caller = SymbolId.Compose($"M:Ns.Caller{index:D3}", "Asm");
            documentDeclarations.Add(caller, $"Ns.Caller{index:D3}", IndexedSymbolKind.Method, "source");
            documentEdges.Add(new EdgeRecord
            {
                SnapshotId = "snap",
                SourceSymbolId = caller,
                TargetSymbolId = SymbolId.Compose("M:Ns.Anchor", "Asm"),
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0"
            });
        }
        var documentProbeStore = Probe(documentDeclarations, out var documentProxy);
        documentProxy.CancelOn = documentCts;
        documentProxy.CancelMethods.Add(nameof(IDeclarationStore.GetDeclarationDocuments));
        var documentTierContext = new ContextTierContext(new FakeCapsuleEdgeStore(documentEdges), documentProbeStore,
            "snap", SymbolId.Parse(SymbolId.Compose("M:Ns.Anchor", "Asm")), 1, true, null, documentCts.Token);
        var eligible = documentTierContext.ListEligibleCandidates(new DirectCallersTierBuilder(documentTierContext));
        Assert.ThrowsAny<OperationCanceledException>(() => documentTierContext.MaterializeCandidates(eligible));
        Assert.Contains(nameof(IDeclarationStore.GetDeclarationDocuments), documentProxy.Calls);
        _ = documentContext;
        _ = documentStore;
        _ = documentProbe;

        using var projectionCts = new CancellationTokenSource();
        var projectionDeclarations = new FakeCapsuleDeclarationStore();
        projectionDeclarations.Add(SymbolId.Compose("M:Ns.Anchor", "Asm"), "Ns.Anchor");
        projectionDeclarations.Add(SymbolId.Compose("M:Ns.Caller", "Asm"), "Ns.Caller");
        var projectionEdges = new List<EdgeRecord>
        {
            new()
            {
                SnapshotId = "snap",
                SourceSymbolId = SymbolId.Compose("M:Ns.Caller", "Asm"),
                TargetSymbolId = SymbolId.Compose("M:Ns.Anchor", "Asm"),
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0"
            }
        };
        var projection = new ContextTierContext(new FakeCapsuleEdgeStore(projectionEdges), projectionDeclarations,
            "snap", SymbolId.Parse(SymbolId.Compose("M:Ns.Anchor", "Asm")), 1, true, null, projectionCts.Token);
        var callers = projection.Upstream.BuildCallers(1, 1);
        projectionCts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => callers.ToList());
        _ = cancelledStore;
        _ = cancelledProbe;
        _ = eligibilityContext;
        _ = eligibilityProbe;
    }
}
