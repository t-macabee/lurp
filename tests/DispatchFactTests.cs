using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class DispatchFactTests : IntegrationTestBase
{
    private string CleanDbPath => Path.Combine(TestDir, "clean-dispatch.db");

    private string FileHash(string project, string file) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
            Path.Combine(TestDir, "src", project, file))));

    private static List<EdgeRecord> MayDispatchEdges(SqliteIndexStore store, string snapshotId) =>
        store.GetEdges(snapshotId)
            .Where(edge => edge.Kind == nameof(EdgeKind.MayDispatchTo))
            .ToList();

    private static string RawSitePayload(SqliteConnection connection, string snapshotId, string doc, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT es.{column}
            FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
            WHERE e.snapshot_id = @snapshotId AND es.document_path = @doc
              AND es.type_arguments_json IS NOT NULL;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@doc", doc);
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    [Fact]
    public async Task Phantom()
    {
        CreateProject("Contracts", new Dictionary<string, string>
        {
            ["IFoo.cs"] = "namespace Contracts; public interface IFoo { void Run(); }"
        });
        CreateProject("Base", new Dictionary<string, string>
        {
            ["Base.cs"] = "namespace BaseNs; public class Base { public void Run() { } }"
        });
        CreateProject("Consumer", new Dictionary<string, string>
        {
            ["Derived.cs"] = "using Contracts; using BaseNs; namespace Consumer; public class Derived : Base, IFoo { }"
        }, projectReferences: ["Contracts", "Base"]);

        var contractsHash = FileHash("Contracts", "IFoo.cs");
        var baseHash = FileHash("Base", "Base.cs");
        var snapshotA = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var ifaceId = ResolveSymbolId(snapshotA, "global::Contracts.IFoo.Run");
        var baseId = ResolveSymbolId(snapshotA, "global::BaseNs.Base.Run");
        var edge = Assert.Single(MayDispatchEdges(store, snapshotA),
            item => item.SourceSymbolId == ifaceId && item.TargetSymbolId == baseId);
        Assert.Equal("src/Consumer/Derived.cs", edge.SourceDocumentPath);
        Assert.Equal(Provenance.Possible, edge.Provenance);
        var sites = store.GetEdgeSites(snapshotA, [(ifaceId, baseId, nameof(EdgeKind.MayDispatchTo))]);
        var site = Assert.Single(sites[(ifaceId, baseId, nameof(EdgeKind.MayDispatchTo))]);
        Assert.Equal("src/Consumer/Derived.cs", site.DocumentPath);
        var oldEdgeId = Assert.Single(store.GetEdges(snapshotA), e => e.SourceSymbolId == ifaceId && e.TargetSymbolId == baseId);
        Assert.NotNull(oldEdgeId.SourceDocumentPath);

        WriteFile("Consumer", "Derived.cs", "using BaseNs; namespace Consumer; public class Derived : Base { }");
        var snapshotB = await RunIncrementalIndexAsync();
        Assert.NotEqual(snapshotA, snapshotB);
        using (var updated = OpenStore(DbPath))
        {
            Assert.Equal(SnapshotBuildStrategies.Incremental, updated.LoadSnapshotMetadata(snapshotB)!.BuildStrategy);
            Assert.DoesNotContain(MayDispatchEdges(updated, snapshotB),
                item => item.SourceSymbolId == ifaceId && item.TargetSymbolId == baseId);
            Assert.Empty(updated.GetEdgeSites(snapshotB, [(ifaceId, baseId, nameof(EdgeKind.MayDispatchTo))]));
            var changes = updated.GetSemanticChanges(snapshotA, snapshotB);
            Assert.Contains(changes, change => change.ChangeType == ChangeType.EdgeRemoved &&
                change.SymbolId == ifaceId);
        }
        Assert.Equal(contractsHash, FileHash("Contracts", "IFoo.cs"));
        Assert.Equal(baseHash, FileHash("Base", "Base.cs"));

        var clean = await RunFullIndexAsync(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotB, CleanDbPath, clean);
    }

    [Fact]
    public async Task TwoMappingProjects()
    {
        CreateProject("Contracts", new Dictionary<string, string>
        {
            ["IFoo.cs"] = "namespace Contracts; public interface IFoo<T> { void Run(); }"
        });
        CreateProject("Base", new Dictionary<string, string>
        {
            ["Base.cs"] = "namespace BaseNs; public class Base { public void Run() { } }"
        });
        CreateProject("ConsumerA", new Dictionary<string, string>
        {
            ["DerivedA.cs"] = "using Contracts; using BaseNs; namespace ConsumerA; public class DerivedA : Base, IFoo<int> { }"
        }, projectReferences: ["Contracts", "Base"]);
        CreateProject("ConsumerB", new Dictionary<string, string>
        {
            ["DerivedB.cs"] = "using Contracts; using BaseNs; namespace ConsumerB; public class DerivedB : Base, IFoo<string> { }"
        }, projectReferences: ["Contracts", "Base"]);
        CreateProject("Padding", new Dictionary<string, string>
        {
            ["Padding.cs"] = "namespace Padding; public class Padding { public void Keep() { } }"
        });

        var snapshotA = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string sourceId;
        string targetId;
        var connection = WriteObserver.GetStoreConnection(store);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT source_symbol_id, target_symbol_id FROM edges
                WHERE snapshot_id = @snapshotId AND kind = 'MayDispatchTo';
                """;
            command.Parameters.AddWithValue("@snapshotId", snapshotA);
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            sourceId = reader.GetString(0);
            targetId = reader.GetString(1);
            Assert.False(reader.Read());
        }
        Assert.Equal("M:Contracts.IFoo`1.Run", SymbolId.DocCommentIdOf(sourceId));
        Assert.Equal("M:BaseNs.Base.Run", SymbolId.DocCommentIdOf(targetId));
        var edge = Assert.Single(MayDispatchEdges(store, snapshotA));
        Assert.Equal("""[["int"],["string"]]""", edge.TypeArgumentsJson);
        var sites = Assert.Single(store.GetEdgeSites(snapshotA,
            [(sourceId, targetId, nameof(EdgeKind.MayDispatchTo))])).Value;
        Assert.Equal(
            ["src/ConsumerA/DerivedA.cs", "src/ConsumerB/DerivedB.cs"],
            sites.Select(site => site.DocumentPath).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("""[["int"]]""", RawSitePayload(connection, snapshotA, "src/ConsumerA/DerivedA.cs", "type_arguments_json"));
        Assert.Equal("""[["string"]]""", RawSitePayload(connection, snapshotA, "src/ConsumerB/DerivedB.cs", "type_arguments_json"));

        var consumerBHash = FileHash("ConsumerB", "DerivedB.cs");
        WriteFile("ConsumerA", "DerivedA.cs", "using BaseNs; namespace ConsumerA; public class DerivedA : Base { }");
        var snapshotB = await RunIncrementalIndexAsync();
        Assert.NotEqual(snapshotA, snapshotB);
        using (var updated = OpenStore(DbPath))
        {
            Assert.Equal(SnapshotBuildStrategies.Incremental, updated.LoadSnapshotMetadata(snapshotB)!.BuildStrategy);
            var surviving = Assert.Single(MayDispatchEdges(updated, snapshotB));
            Assert.Equal(sourceId, surviving.SourceSymbolId);
            Assert.Equal(targetId, surviving.TargetSymbolId);
            Assert.Equal("""[["string"]]""", surviving.TypeArgumentsJson);
            var survivingSites = Assert.Single(updated.GetEdgeSites(snapshotB,
                [(sourceId, targetId, nameof(EdgeKind.MayDispatchTo))])).Value;
            Assert.Equal(["src/ConsumerB/DerivedB.cs"], survivingSites.Select(site => site.DocumentPath).ToArray());
            var changes = updated.GetSemanticChanges(snapshotA, snapshotB);
            Assert.Contains(changes, change => change.ChangeType == ChangeType.EdgeEvidenceChanged &&
                change.SymbolId == sourceId && change.DetailJson!.Contains("string", StringComparison.Ordinal));
            var oldEdge = Assert.Single(MayDispatchEdges(updated, snapshotA));
            Assert.Equal("""[["int"],["string"]]""", oldEdge.TypeArgumentsJson);
        }
        Assert.Equal(consumerBHash, FileHash("ConsumerB", "DerivedB.cs"));

        var clean = await RunFullIndexAsync(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotB, CleanDbPath, clean);
    }

    [Fact]
    public void CodecOwnership()
    {
        var trees = Directory.EnumerateFiles(Path.Combine(TestRepoRoot.Find(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path: path, Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)))
            .ToList();
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists)
                .Select(static path => MetadataReference.CreateFromFile(path)));
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                     .Where(static path => !Path.GetFileName(path).StartsWith("Lurp.Tests", StringComparison.Ordinal)))
            references.Add(MetadataReference.CreateFromFile(path));
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location));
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
            global using Lurp.Helpers;
            global using Lurp.Shared;
            global using Lurp.Storage;
            global using Lurp.Workspace;
            """);
        var compilation = CSharpCompilation.Create("Lurp.DispatchFactTests",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var refs = new List<(string Owner, string Type, string Member)>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                ISymbol? target = node switch
                {
                    Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax invocation =>
                        model.GetSymbolInfo(invocation).Symbol,
                    Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax member =>
                        model.GetSymbolInfo(member).Symbol,
                    _ => null
                };
                if (target is not IMethodSymbol method)
                    continue;
                var owner = model.GetEnclosingSymbol(node.SpanStart)?.ContainingType?.Name;
                if (owner == null)
                    continue;
                refs.Add((owner, method.ContainingType?.Name ?? string.Empty, method.Name));
            }
        }
        Assert.Contains(("InterfaceDispatchExtractor", "EdgeMerge", nameof(EdgeMerge.SerializeTypeArguments)), refs);
        Assert.Contains(("ReceiverTypeConstraints", "CanonicalSetJson", "Serialize"), refs);
        Assert.Contains(("ReceiverTypeConstraints", "CanonicalSetJson", "Deserialize"), refs);
        Assert.DoesNotContain(refs, item => item.Owner == "ReceiverTypeConstraints" && item.Type == "EdgeMerge");
        Assert.Contains(("SemanticDiffer", "EdgeMerge", nameof(EdgeMerge.DeserializeTypeArguments)), refs);
        Assert.Contains(("SemanticDiffer", "CanonicalSetJson", "Deserialize"), refs);
        Assert.Null(typeof(EdgeMerge).GetMethod("MergeReceiverTypeConstraints"));
    }

    [Fact]
    public async Task ProjectionOwnership()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = "namespace App; public class C { public void Run() { } }"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        const string source = "M:App.C.Run|App";
        const string target = "M:App.C.Other|App";
        const string kind = "Calls";
        EdgeRecord Site(string doc, int line, string provenance, bool generated, string? typeArgs, string? constraints, string version = "1.0.0") => new()
        {
            SnapshotId = snapshot,
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = provenance,
            ExtractorVersion = version,
            IsCrossGenerated = generated,
            SourceDocumentPath = doc,
            SourceStartLine = line,
            SourceStartColumn = 0,
            SourceEndLine = line,
            SourceEndColumn = 5,
            TypeArgumentsJson = typeArgs,
            ReceiverTypeConstraintsJson = constraints
        };

        store.SaveEdges(snapshot,
        [
            Site("src/App/C.cs", 1, Provenance.CompilerProved, false, """[["TA"]]""", """[["R1"]]"""),
            Site("src/App/C.cs", 1, Provenance.CompilerProved, false, """[["TC"]]""", """[["R3"]]""", "0.5.0"),
            Site("src/App/G.cs", 2, Provenance.Possible, true, """[["TG"]]""", """[["RG"]]""")
        ]);
        var edge = Assert.Single(store.GetEdges(snapshot), item => item.SourceSymbolId == source && item.TargetSymbolId == target && item.Kind == kind);
        Assert.Equal("""[["TA"],["TC"],["TG"]]""", edge.TypeArgumentsJson);
        Assert.Equal("""[["R1"],["R3"],["RG"]]""", edge.ReceiverTypeConstraintsJson);
        Assert.Equal("src/App/C.cs", edge.SourceDocumentPath);
        Assert.False(edge.IsCrossGenerated);
        store.SaveEdges(snapshot,
        [
            Site("src/App/C.cs", 1, Provenance.CompilerProved, false, """[["TD"]]""", """[["RD"]]""", "0.1.0")
        ]);
        edge = Assert.Single(store.GetEdges(snapshot), item => item.SourceSymbolId == source && item.TargetSymbolId == target && item.Kind == kind);
        Assert.Equal("""[["TA"],["TC"],["TD"],["TG"]]""", edge.TypeArgumentsJson);
        Assert.Equal("""[["R1"],["R3"],["RD"],["RG"]]""", edge.ReceiverTypeConstraintsJson);
        var connection = WriteObserver.GetStoreConnection(store);
        {
            Assert.Equal("""[["TA"],["TC"],["TD"]]""",
                RawSitePayload(connection, snapshot, "src/App/C.cs", "type_arguments_json"));
            Assert.Equal("""[["TG"]]""", RawSitePayload(connection, snapshot, "src/App/G.cs", "type_arguments_json"));
        }

        var visible = store.GetEdgesAtSites(snapshot,
            [new EdgeRecord { SourceSymbolId = source, TargetSymbolId = target, Kind = kind }], includeGenerated: false);
        var visibleEdge = EdgeMerge.CollapseBatch(Assert.Single(visible).Value).Single();
        Assert.Equal("""[["TA"],["TC"],["TD"]]""", visibleEdge.TypeArgumentsJson);
        Assert.Equal("""[["R1"],["R3"],["RD"]]""", visibleEdge.ReceiverTypeConstraintsJson);
        Assert.Equal("src/App/C.cs", visibleEdge.SourceDocumentPath);

        const string dispatchSource = "M:App.C.Target|App";
        const string dispatchTarget = "M:App.C.Impl|App";
        store.SaveEdges(snapshot,
        [
            new EdgeRecord
            {
                SnapshotId = snapshot,
                SourceSymbolId = dispatchSource,
                TargetSymbolId = dispatchTarget,
                Kind = nameof(EdgeKind.MayDispatchTo),
                Provenance = Provenance.Possible,
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/App/C.cs",
                SourceStartLine = 8,
                SourceStartColumn = 0,
                SourceEndLine = 8,
                SourceEndColumn = 5
            },
            new EdgeRecord
            {
                SnapshotId = snapshot,
                SourceSymbolId = source,
                TargetSymbolId = dispatchSource,
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/App/C.cs",
                SourceStartLine = 10,
                SourceStartColumn = 0,
                SourceEndLine = 10,
                SourceEndColumn = 5,
                ReceiverTypeConstraintsJson = """[["Visible"]]"""
            },
            new EdgeRecord
            {
                SnapshotId = snapshot,
                SourceSymbolId = source,
                TargetSymbolId = dispatchSource,
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = "1.0.0",
                IsCrossGenerated = true,
                SourceDocumentPath = "src/App/G.cs",
                SourceStartLine = 12,
                SourceStartColumn = 0,
                SourceEndLine = 12,
                SourceEndColumn = 5,
                ReceiverTypeConstraintsJson = """[["Hidden"]]"""
            }
        ]);
        var visibleScoped = store.ReadScopedEvidence(snapshot, source, [], includeGenerated: false);
        var visibleCall = Assert.Single(visibleScoped.Edges, item => item.Kind == nameof(EdgeKind.Calls) && item.TargetSymbolId == dispatchSource);
        Assert.Equal("""[["Visible"]]""", visibleCall.ReceiverTypeConstraintsJson);
        var allScoped = store.ReadScopedEvidence(snapshot, source, [], includeGenerated: true);
        var allCall = Assert.Single(allScoped.Edges, item => item.Kind == nameof(EdgeKind.Calls) && item.TargetSymbolId == dispatchSource);
        Assert.Equal("""[["Hidden"],["Visible"]]""", allCall.ReceiverTypeConstraintsJson);
    }
}
