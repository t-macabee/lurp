using Lurp.Storage;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class BoundaryNodeIdentityTests : IntegrationTestBase
{
    private const string ExtLib1Identity = "ExtLib, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string ExtLib2Identity = "ExtLib, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string BoomNode = "T:Ext.Boom|external";

    private const string GuardedSource = """
        namespace Core;
        public static class Guarded
        {
            public static void Run()
            {
                try { System.Console.WriteLine(); }
                catch (Ext.Boom) { }
            }
        }
        """;

    [Fact]
    public async Task OneNodePerDocCommentId()
    {
        WriteTwoVariantsOfCore();
        var snapshot = await RunFullIndexAsync(DbPath);

        Assert.Equal([BoomNode], BoomNodes(snapshot));
        Assert.Equal(["M:Core.Guarded.Run"], CatchSources(snapshot, BoomNode));
    }

    [Fact]
    public async Task IdentitiesAreReadFromSites()
    {
        WriteTwoVariantsOfCore();
        var snapshot = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        Assert.Equal([ExtLib1Identity, ExtLib2Identity], store.ReadBoundaryIdentities(snapshot, BoomNode));
    }

    [Fact]
    public async Task IncrementalMatchesFullWhenAProjectStopsUsingTheType()
    {
        var lib1 = EmitExtLib("lib1", "1.0.0.0");
        var lib2 = EmitExtLib("lib2", "2.0.0.0");
        CreateProject("X", new Dictionary<string, string> { ["X.cs"] = CatchingSource("X") }, metadataReferences: [lib1]);
        CreateProject("Y", new Dictionary<string, string> { ["Y.cs"] = CatchingSource("Y") }, metadataReferences: [lib2]);
        await RunFullIndexAsync(DbPath);

        WriteFile("Y", "Y.cs", "namespace Y; public static class Guarded { public static void Run() { } }");
        var incremental = await RunIncrementalIndexAsync();
        var cleanDb = Path.Combine(TestDir, "clean.db");
        var full = await RunFullIndexAsync(cleanDb);

        foreach (var (dbPath, snapshot) in new[] { (DbPath, incremental), (cleanDb, full) })
        {
            using var store = OpenStore(dbPath);
            var catches = store.GetEdgesByKind(snapshot, nameof(EdgeKind.Catches))
                .Where(static edge => edge.TargetSymbolId.StartsWith("T:Ext.Boom|", StringComparison.Ordinal))
                .Select(static edge => (SymbolId.DocCommentIdOf(edge.SourceSymbolId), edge.TargetSymbolId))
                .ToList();
            Assert.Equal([("M:X.Guarded.Run", BoomNode)], catches);
            Assert.Equal([ExtLib1Identity], store.ReadBoundaryIdentities(snapshot, BoomNode));
        }

        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, incremental, cleanDb, full);
    }

    [Fact]
    public async Task CrossProjectInheritanceKeepsDeclaredTarget()
    {
        CreateProject("ProjectA", new Dictionary<string, string> { ["Base.cs"] = "public class Base { }" });
        CreateProject("ProjectB", new Dictionary<string, string> { ["Derived.cs"] = "class Derived : Base { }" },
            projectReferences: ["ProjectA"]);
        var snapshot = await RunFullIndexAsync(DbPath);
        var baseId = ResolveSymbolId(snapshot, "global::Base");
        Assert.StartsWith("T:Base|ProjectA, Version=", baseId, StringComparison.Ordinal);

        using var store = OpenStore(DbPath);
        var inherits = store.GetEdges(snapshot, baseId)
            .Where(edge => edge.Kind == nameof(EdgeKind.Inherits) && edge.TargetSymbolId == baseId)
            .Select(static edge => SymbolId.DocCommentIdOf(edge.SourceSymbolId))
            .ToList();
        Assert.Equal(["T:Derived"], inherits);
    }

    [Fact]
    public async Task ExternalInterfaceIsOneNode()
    {
        CreateProject("Core", new Dictionary<string, string> { ["Res.cs"] = "public class Res : System.IDisposable { public void Dispose() { } }" },
            targetFramework: "net9.0;net10.0");
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        var targets = store.GetEdgesByKind(snapshot, nameof(EdgeKind.Implements))
            .Where(static edge => SymbolId.DocCommentIdOf(edge.SourceSymbolId) == "T:Res")
            .Select(static edge => edge.TargetSymbolId)
            .ToList();
        Assert.Equal(["T:System.IDisposable|external"], targets);
        var identities = store.ReadBoundaryIdentities(snapshot, "T:System.IDisposable|external");
        Assert.Equal(2, identities.Count);
        Assert.All(identities, static identity => Assert.StartsWith("System.Runtime, Version=", identity, StringComparison.Ordinal));
        Assert.Contains(identities, static identity => identity.StartsWith("System.Runtime, Version=9.0.0.0", StringComparison.Ordinal));
        Assert.Contains(identities, static identity => identity.StartsWith("System.Runtime, Version=10.0.0.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DllReferencedSiblingKeepsDeclaredTarget()
    {
        CreateProject("ProjectA", new Dictionary<string, string> { ["Base.cs"] = "public class Base { }" });
        var libDir = Path.Combine(TestDir, "lib");
        Directory.CreateDirectory(libDir);
        var dll = Path.Combine(libDir, "ProjectA.dll");
        EmitTo(dll, "ProjectA", "[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")] public class Base { }");
        CreateProject("ProjectB", new Dictionary<string, string> { ["Derived.cs"] = "class Derived : Base { }" },
            metadataReferences: [dll]);
        var snapshot = await RunFullIndexAsync(DbPath);
        var baseId = ResolveSymbolId(snapshot, "global::Base");

        using var store = OpenStore(DbPath);
        var target = Assert.Single(store.GetEdgesByKind(snapshot, nameof(EdgeKind.Inherits)),
            static edge => SymbolId.DocCommentIdOf(edge.SourceSymbolId) == "T:Derived").TargetSymbolId;
        Assert.Equal(baseId, target);
    }

    private void WriteTwoVariantsOfCore()
    {
        var lib1 = EmitExtLib("lib1", "1.0.0.0");
        var lib2 = EmitExtLib("lib2", "2.0.0.0");
        var sameAssembly = new Dictionary<string, string> { ["AssemblyName"] = "Core" };
        CreateProject("Core.A", new Dictionary<string, string> { ["Guarded.cs"] = GuardedSource },
            msbuildProperties: sameAssembly, metadataReferences: [lib1]);
        CreateProject("Core.B", new Dictionary<string, string> { ["Guarded.cs"] = GuardedSource },
            msbuildProperties: sameAssembly, metadataReferences: [lib2]);
    }

    private static string CatchingSource(string ns) => $$"""
        namespace {{ns}};
        public static class Guarded
        {
            public static void Run()
            {
                try { System.Console.WriteLine(); }
                catch (Ext.Boom) { }
            }
        }
        """;

    private List<string> BoomNodes(string snapshot) =>
        Strings("""
            SELECT DISTINCT target_symbol_id FROM edges
            WHERE snapshot_id = @s AND target_symbol_id LIKE 'T:Ext.Boom|%'
            ORDER BY target_symbol_id;
            """, ("@s", snapshot));

    private List<string> CatchSources(string snapshot, string target)
    {
        using var store = OpenStore(DbPath);
        return store.GetEdgesByKind(snapshot, nameof(EdgeKind.Catches))
            .Where(edge => edge.TargetSymbolId == target)
            .Select(static edge => SymbolId.DocCommentIdOf(edge.SourceSymbolId))
            .ToList();
    }

    private string EmitExtLib(string folder, string version)
    {
        var dir = Path.Combine(TestDir, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ExtLib.dll");
        EmitTo(path, "ExtLib", $$"""
            [assembly: System.Reflection.AssemblyVersion("{{version}}")]
            namespace Ext;
            public class Boom : System.Exception { }
            """);
        return path;
    }

    private static void EmitTo(string path, string assemblyName, string source)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator)
            .Where(static p => !string.IsNullOrEmpty(p))
            .Select(static p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }
}
