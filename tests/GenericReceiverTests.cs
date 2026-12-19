using System.Globalization;
using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class GenericReceiverTests : IntegrationTestBase
{
    private string CleanDbPath => Path.Combine(TestDir, "clean-generic.db");

    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static string Constraints(params string[][] alternatives) => JsonSerializer.Serialize(alternatives);

    private static string Tuples(params string[][] alternatives) => EdgeMerge.SerializeTypeArguments(alternatives);

    private static EdgeRecord E(string source, string target, string kind,
        string provenance = Provenance.CompilerProved, string? receiver = null, string? typeArguments = null,
        string? document = null, int? line = null) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        SourceDocumentPath = document,
        SourceStartLine = line,
        SourceStartColumn = line.HasValue ? 0 : null,
        SourceEndLine = line,
        SourceEndColumn = line.HasValue ? 1 : null,
        ReceiverTypeConstraintsJson = receiver,
        TypeArgumentsJson = typeArguments
    };

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
        {
            var kind = SymbolId.DocCommentIdOf(id) is ['T', ':', ..] ? IndexedSymbolKind.Type
                : SymbolId.DocCommentIdOf(id) is ['P', ':', ..] ? IndexedSymbolKind.Property
                : SymbolId.DocCommentIdOf(id) is ['E', ':', ..] ? IndexedSymbolKind.Event
                : IndexedSymbolKind.Method;
            declarations.Add(id, id, kind);
        }
        return declarations;
    }

    private static ContextTierContext Ctx(IEdgeStore edges, IDeclarationStore declarations, string anchorId,
        int maxHops = 5, bool includeGenerated = false, string snapshotId = "snap") =>
        new(edges, declarations, snapshotId, SymbolId.Parse(anchorId), maxHops, includeGenerated);

    private static ImpactReachabilityResult Trace(IEdgeStore edges, IDeclarationStore declarations, string anchor,
        ImpactDirection direction, int depth, IReadOnlySet<string>? kinds = null, bool includeGenerated = false) =>
        new ImpactReachability(edges, "snap", declarations, includeGenerated)
            .Trace(anchor, direction, depth, kinds);

    private static List<CapsuleItem> DirectCallees(IEdgeStore edges, IDeclarationStore declarations, string anchor,
        string snapshotId = "snap") =>
        BuildDirectCallees(Ctx(edges, declarations, anchor, snapshotId: snapshotId));

    private static List<CapsuleItem> BuildDirectCallees(ContextTierContext context)
    {
        var engine = new GraphQueryEngine(context.EdgeStore, context.DeclarationStore, context.SnapshotId,
            context.IncludeGenerated, null, null, context.TraversalGraph);
        var relations = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(EdgeKind.Calls), nameof(EdgeKind.StaticallyCalls), nameof(EdgeKind.Constructs),
            nameof(EdgeKind.MethodGroupRef), nameof(EdgeKind.Reads), nameof(EdgeKind.Writes),
            nameof(EdgeKind.Throws), nameof(EdgeKind.Catches)
        };
        var selection = engine.Select(context.SymbolId.Value, [ImpactDirection.Downstream], relations,
            true, true, new GraphQueryEngine.QueryNodeFilter(null, false, null), null, CancellationToken.None);
        return [.. selection.Rows.Select(row => new CapsuleItem(row.symbol.symbol_id, row.symbol.kind ?? "Method",
            row.symbol.fqn ?? row.symbol.symbol_id, row.provenance, row.relation, null, null,
            row.inclusion_reason, row.relationship, row.direct))];
    }

    private static string SymbolWithDocComment(SqliteIndexStore store, string snapshot, string docCommentId)
    {
        return store.GetSymbolIdsInSnapshot(snapshot)
            .Single(id => SymbolId.DocCommentIdOf(id) == docCommentId);
    }

    private static string SymbolWithDocPrefix(SqliteIndexStore store, string snapshot, string prefix)
    {
        return store.GetSymbolIdsInSnapshot(snapshot)
            .Single(id => SymbolId.DocCommentIdOf(id).StartsWith(prefix, StringComparison.Ordinal));
    }

    private static CSharpCompilation Compile(params string[] sources)
    {
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists)
                .Select(static path => MetadataReference.CreateFromFile(path)));
        return CSharpCompilation.Create("GenericReceiverProbe",
            sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, path: $"Probe{index}.cs")),
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static string RawSitePayload(SqliteConnection connection, string snapshot, string source, string target,
        string kind, string document, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT es.{column}
            FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
            WHERE e.snapshot_id = @snapshot AND e.source_symbol_id = @source AND e.target_symbol_id = @target
              AND e.kind = @kind AND es.document_path = @document;
            """;
        command.Parameters.AddWithValue("@snapshot", snapshot);
        command.Parameters.AddWithValue("@source", source);
        command.Parameters.AddWithValue("@target", target);
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@document", document);
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static void SetAccessSites(SqliteConnection connection, string snapshot, string source, string target,
        string kind, string document, string? constraints, string? typeArgs, bool generated = false)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE edge_sites
            SET receiver_type_constraints_json = @constraints,
                type_arguments_json = @typeArgs,
                is_cross_generated = @generated
            WHERE edge_id IN (SELECT edge_id FROM edges WHERE snapshot_id = @snapshot
                              AND source_symbol_id = @source AND target_symbol_id = @target AND kind = @kind)
              AND document_path = @document;
            """;
        command.Parameters.AddWithValue("@snapshot", snapshot);
        command.Parameters.AddWithValue("@source", source);
        command.Parameters.AddWithValue("@target", target);
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@document", document);
        command.Parameters.AddWithValue("@constraints", (object?)constraints ?? DBNull.Value);
        command.Parameters.AddWithValue("@typeArgs", (object?)typeArgs ?? DBNull.Value);
        command.Parameters.AddWithValue("@generated", generated ? 1 : 0);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    [Fact]
    public async Task CallerGo()
    {
        const string original = """
            namespace App;
            public interface IControl { void Run(); }
            public class ControlBase { public void Run() { } }
            public class ControlImpl : ControlBase, IControl { }
            public interface IFoo<T> { void Run(); }
            public class IntImpl : IFoo<int> { public void Run() { } }
            public class StrImpl : IFoo<string> { public void Run() { } }
            public class IntBase { public void Run() { } }
            public class IntInherit : IntBase, IFoo<int> { }
            public class StrBase { public void Run() { } }
            public class StrInherit : StrBase, IFoo<string> { }
            public static class Callers
            {
                public static void ControlCall(IControl x) => x.Run();
                public static void Go(IFoo<int> x) => x.Run();
                public static void GoStr(IFoo<string> x) => x.Run();
            }
            """;
        CreateProject("App", new Dictionary<string, string> { ["C.cs"] = original });

        var compilation = Compile(original);
        var foo = (INamedTypeSymbol)compilation.GetTypeByMetadataName("App.IFoo`1")!;
        var intFoo = foo.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        var stringFoo = foo.Construct(compilation.GetSpecialType(SpecialType.System_String));
        var run = Assert.Single(intFoo.GetMembers("Run"));
        var intImpl = (INamedTypeSymbol)compilation.GetTypeByMetadataName("App.IntImpl")!;
        var strImpl = (INamedTypeSymbol)compilation.GetTypeByMetadataName("App.StrImpl")!;
        Assert.True(SymbolEqualityComparer.Default.Equals(
            intImpl.GetMembers("Run").Single(),
            intImpl.FindImplementationForInterfaceMember(run)));
        var strRun = Assert.Single(stringFoo.GetMembers("Run"));
        Assert.True(SymbolEqualityComparer.Default.Equals(
            strImpl.GetMembers("Run").Single(), strImpl.FindImplementationForInterfaceMember(strRun)));
        Assert.False(SymbolEqualityComparer.Default.Equals(
            strImpl.GetMembers("Run").Single(), intImpl.FindImplementationForInterfaceMember(run)));

        var snapshotA = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var controlCall = ResolveSymbolId(snapshotA, "global::App.Callers.ControlCall");
        var go = ResolveSymbolId(snapshotA, "global::App.Callers.Go");
        var goStr = ResolveSymbolId(snapshotA, "global::App.Callers.GoStr");
        var controlRun = SymbolWithDocComment(store, snapshotA, "M:App.IControl.Run");
        var controlBase = SymbolWithDocComment(store, snapshotA, "M:App.ControlBase.Run");
        var ifooRun = SymbolWithDocComment(store, snapshotA, "M:App.IFoo`1.Run");
        var intRun = SymbolWithDocComment(store, snapshotA, "M:App.IntImpl.Run");
        var strRunId = SymbolWithDocComment(store, snapshotA, "M:App.StrImpl.Run");
        var intBaseRun = SymbolWithDocComment(store, snapshotA, "M:App.IntBase.Run");
        var strBaseRun = SymbolWithDocComment(store, snapshotA, "M:App.StrBase.Run");


        var reach = new ImpactReachability(store, snapshotA);
        var downGo = reach.Trace(go, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
        var downGoIds = downGo.Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(ifooRun, downGoIds);
        Assert.Contains(intRun, downGoIds);
        Assert.Contains(intBaseRun, downGoIds);
        Assert.DoesNotContain(strRunId, downGoIds);
        Assert.DoesNotContain(strBaseRun, downGoIds);

        var downGoStr = reach.Trace(goStr, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
        var downGoStrIds = downGoStr.Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(strRunId, downGoStrIds);
        Assert.Contains(strBaseRun, downGoStrIds);
        Assert.DoesNotContain(intRun, downGoStrIds);
        Assert.DoesNotContain(intBaseRun, downGoStrIds);

        Assert.Contains(DirectCallees(store, store, go, snapshotA), item => item.SymbolId == intRun);
        Assert.Contains(DirectCallees(store, store, go, snapshotA), item => item.SymbolId == intBaseRun);
        Assert.DoesNotContain(DirectCallees(store, store, go, snapshotA), item => item.SymbolId == strRunId);
        Assert.DoesNotContain(DirectCallees(store, store, go, snapshotA), item => item.SymbolId == strBaseRun);

        var upInt = reach.Trace(intRun, ImpactDirection.Upstream, 3, ImpactReachability.DefaultTraversalKinds);
        var upIntIds = upInt.Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(go, upIntIds);
        Assert.DoesNotContain(goStr, upIntIds);
        var upStr = reach.Trace(strRunId, ImpactDirection.Upstream, 3, ImpactReachability.DefaultTraversalKinds);
        Assert.Contains(upStr.Symbols, item => item.SymbolId == goStr);
        Assert.DoesNotContain(upStr.Symbols, item => item.SymbolId == go);

        var connection = WriteObserver.GetStoreConnection(store);
        Assert.Equal("[[\"int\"]]", RawSitePayload(connection, snapshotA, go, ifooRun, nameof(EdgeKind.Calls), "src/App/C.cs", "type_arguments_json"));
        Assert.Equal("[[\"int\"]]", RawSitePayload(connection, snapshotA, ifooRun, intRun, nameof(EdgeKind.MayDispatchTo), "src/App/C.cs", "type_arguments_json"));
        Assert.Equal("[[\"string\"]]", RawSitePayload(connection, snapshotA, ifooRun, strRunId, nameof(EdgeKind.MayDispatchTo), "src/App/C.cs", "type_arguments_json"));

        var removed = original
            .Replace("public class IntImpl : IFoo<int> { public void Run() { } }", "public class IntImpl { public void Run() { } }")
            .Replace("public class IntInherit : IntBase, IFoo<int> { }", "public class IntInherit : IntBase { }");
        WriteFile("App", "C.cs", removed);
        var snapshotB = await RunIncrementalIndexAsync();
        Assert.NotEqual(snapshotA, snapshotB);
        using (var updated = OpenStore(DbPath))
        {
            Assert.Equal(SnapshotBuildStrategies.Incremental, updated.LoadSnapshotMetadata(snapshotB)!.BuildStrategy);
            var downRemoved = new ImpactReachability(updated, snapshotB)
                .Trace(go, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
            var ids = downRemoved.Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(ifooRun, ids);
            Assert.DoesNotContain(intRun, ids);
            Assert.DoesNotContain(intBaseRun, ids);
            Assert.Contains(strRunId,
                new ImpactReachability(updated, snapshotB)
                    .Trace(goStr, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds)
                    .Symbols.Select(static symbol => symbol.SymbolId));
            var changes = updated.GetSemanticChanges(snapshotA, snapshotB);
            Assert.Contains(changes, change => change.ChangeType == ChangeType.EdgeRemoved &&
                change.SymbolId == ifooRun && change.DetailJson!.Contains("IntImpl.Run", StringComparison.Ordinal));
        }

        WriteFile("App", "C.cs", original.Replace("namespace App;", "namespace App;\n// restored", StringComparison.Ordinal));
        var snapshotC = await RunIncrementalIndexAsync();
        using (var updated = OpenStore(DbPath))
        {
            var downRestored = new ImpactReachability(updated, snapshotC)
                .Trace(go, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
            var ids = downRestored.Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(intRun, ids);
            Assert.Contains(intBaseRun, ids);
            Assert.DoesNotContain(strRunId, ids);
            Assert.DoesNotContain(strBaseRun, ids);
            var changes = updated.GetSemanticChanges(snapshotB, snapshotC);
            Assert.Contains(changes, change => change.ChangeType == ChangeType.EdgeAdded &&
                change.SymbolId == ifooRun && change.DetailJson!.Contains("IntImpl.Run", StringComparison.Ordinal));
        }

        var clean = await RunFullIndexAsync(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, snapshotC, CleanDbPath, clean);
    }

    [Fact]
    public async Task AccessTupleExtraction()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = """
                namespace App;
                public interface IBox<T>
                {
                    int Value { get; set; }
                    event System.Action Changed;
                    void Run<TMethod>(TMethod value);
                }
                public class BoxImpl : IBox<int>
                {
                    public int Value { get; set; }
                    public event System.Action Changed;
                    public void Run<TMethod>(TMethod value) { }
                }
                public interface IOut<out T> { int Get(); }
                public class OutImpl : IOut<string> { public int Get() => 1; }
                public class OpenRunner<T>
                {
                    public void Call(IBox<T> box) => box.Run<T>(default!);
                    public void CallOut(IOut<string> value) => value.Get();
                }
                public static class Users
                {
                    public static void MethodCall(IBox<int> box) => box.Run<string>("x");
                    public static int PropertyRead(IBox<int> box) => box.Value;
                    public static void PropertyWrite(IBox<int> box) { box.Value = 1; }
                    public static void EventWrite(IBox<int> box) { box.Changed += () => { }; }
                    public static void MethodGroup(IBox<int> box) { System.Action<string> action = box.Run; action("x"); }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var boxRun = SymbolWithDocPrefix(store, snapshot, "M:App.IBox`1.Run``1");
        var boxValue = SymbolWithDocComment(store, snapshot, "P:App.IBox`1.Value");
        var boxChanged = SymbolWithDocComment(store, snapshot, "E:App.IBox`1.Changed");
        var outGet = SymbolWithDocComment(store, snapshot, "M:App.IOut`1.Get");
        var edges = store.GetEdges(snapshot);
        string Edge(string prefix, string target, string kind)
        {
            var source = SymbolWithDocPrefix(store, snapshot, prefix);
            return Assert.Single(edges, edge => edge.SourceSymbolId == source &&
                edge.TargetSymbolId == target && edge.Kind == kind).TypeArgumentsJson ?? string.Empty;
        }
        Assert.Equal("[[\"int\"]]", Edge("M:App.Users.MethodCall", boxRun, nameof(EdgeKind.Calls)));
        Assert.Equal("[[\"int\"]]", Edge("M:App.Users.PropertyRead", boxValue, nameof(EdgeKind.Reads)));
        Assert.Equal("[[\"int\"]]", Edge("M:App.Users.PropertyWrite", boxValue, nameof(EdgeKind.Writes)));
        Assert.Equal("[[\"int\"]]", Edge("M:App.Users.EventWrite", boxChanged, nameof(EdgeKind.Writes)));
        Assert.Equal(string.Empty, Edge("M:App.Users.MethodGroup", boxRun, nameof(EdgeKind.MethodGroupRef)));
        Assert.Equal(string.Empty, Edge("M:App.OpenRunner`1.Call(", boxRun, nameof(EdgeKind.Calls)));
        Assert.Equal(string.Empty, Edge("M:App.OpenRunner`1.CallOut(", outGet, nameof(EdgeKind.Calls)));
    }

    [Fact]
    public async Task SitePairing()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = """
                namespace App;
                public interface IFoo<T> { void Run(); }
                public class ImplA : IFoo<int> { public void Run() { } }
                public class ImplB : IFoo<string> { public void Run() { } }
                public static class Caller { public static void Go(IFoo<int> value) => value.Run(); }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var caller = ResolveSymbolId(snapshot, "global::App.Caller.Go");
        var ifooRun = SymbolWithDocComment(store, snapshot, "M:App.IFoo`1.Run");
        var implA = ResolveSymbolId(snapshot, "global::App.ImplA");
        var implB = ResolveSymbolId(snapshot, "global::App.ImplB");
        var implARun = SymbolWithDocComment(store, snapshot, "M:App.ImplA.Run");
        var implBRun = SymbolWithDocComment(store, snapshot, "M:App.ImplB.Run");
        store.SaveEdges(snapshot,
        [
            new EdgeRecord
            {
                SnapshotId = snapshot,
                SourceSymbolId = caller,
                TargetSymbolId = ifooRun,
                Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved,
                ExtractorVersion = VersionConstants.ExtractorVersion,
                SourceDocumentPath = "src/App/Synthetic.cs",
                SourceStartLine = 90,
                SourceStartColumn = 0,
                SourceEndLine = 90,
                SourceEndColumn = 5
            }
        ]);
        var connection = WriteObserver.GetStoreConnection(store);
        SetAccessSites(connection, snapshot, caller, ifooRun, nameof(EdgeKind.Calls), "src/App/C.cs",
            Constraints([implA]), Tuples(["string"]));
        SetAccessSites(connection, snapshot, caller, ifooRun, nameof(EdgeKind.Calls), "src/App/Synthetic.cs",
            Constraints([implB]), Tuples(["int"]));

        var reach = new ImpactReachability(store, snapshot);
        var both = reach.Trace(caller, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(implARun, both);
        Assert.DoesNotContain(implBRun, both);

        SetAccessSites(connection, snapshot, caller, ifooRun, nameof(EdgeKind.Calls), "src/App/C.cs",
            Constraints([implA]), Tuples(["int"]));
        var first = reach.Trace(caller, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(implARun, first);
        Assert.DoesNotContain(implBRun, first);

        SetAccessSites(connection, snapshot, caller, ifooRun, nameof(EdgeKind.Calls), "src/App/C.cs",
            null, null);
        var nullSite = reach.Trace(caller, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(implARun, nullSite);

        SetAccessSites(connection, snapshot, caller, ifooRun, nameof(EdgeKind.Calls), "src/App/C.cs",
            Constraints([implA]), "not-json");
        var malformed = reach.Trace(caller, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(implARun, malformed);
    }

    [Fact]
    public void ReceiverMatrixAndWork()
    {
        var iFoo = Id("T:Ns.IFoo`1");
        var iBox = Id("T:Ns.IBox`1");
        var implInt = Id("T:Ns.ImplInt");
        var implStr = Id("T:Ns.ImplStr");
        var implMixed = Id("T:Ns.ImplMixed");
        var ifooRun = Id("M:Ns.IFoo`1.Run");
        var ifooPair = Id("M:Ns.IFoo`2.Pair");
        var boxValue = Id("P:Ns.IBox`1.Value");
        var implIntRun = Id("M:Ns.ImplInt.Run");
        var implStrRun = Id("M:Ns.ImplStr.Run");
        var implMixedRun = Id("M:Ns.ImplMixed.Run");
        var boxIntType = Id("T:Ns.BoxInt");
        var implBoxInt = Id("M:Ns.BoxInt.Run");
        var callInt = Id("M:Ns.Caller.Int");
        var callStr = Id("M:Ns.Caller.Str");
        var callPair = Id("M:Ns.Caller.Pair");
        var callBox = Id("M:Ns.Caller.Box");
        var callOpen = Id("M:Ns.Caller.Open");
        var callVariant = Id("M:Ns.Caller.Variant");
        var callMissing = Id("M:Ns.Caller.Missing");
        var callMalformed = Id("M:Ns.Caller.Malformed");
        var testCaller = Id("M:Ns.TestCaller.Go", "TestAsm");
        var declarations = Decls(iFoo, iBox, implInt, implStr, implMixed, ifooRun, ifooPair, boxValue,
            implIntRun, implStrRun, implMixedRun, boxIntType, implBoxInt, callInt, callStr, callPair, callBox,
            callOpen, callVariant, callMissing, callMalformed, testCaller);

        var edges = new List<EdgeRecord>
        {
            E(implInt, iFoo, nameof(EdgeKind.Implements)),
            E(implStr, iFoo, nameof(EdgeKind.Implements)),
            E(implMixed, iBox, nameof(EdgeKind.Implements)),
            E(implMixed, iFoo, nameof(EdgeKind.Implements)),
            E(implInt, implIntRun, nameof(EdgeKind.Declares)),
            E(implStr, implStrRun, nameof(EdgeKind.Declares)),
            E(implMixed, implMixedRun, nameof(EdgeKind.Declares)),
            E(boxIntType, implBoxInt, nameof(EdgeKind.Declares)),
            E(boxIntType, iBox, nameof(EdgeKind.Implements)),
            E(ifooRun, implIntRun, nameof(EdgeKind.MayDispatchTo), Provenance.Possible, typeArguments: Tuples(["int"])),
            E(ifooRun, implStrRun, nameof(EdgeKind.MayDispatchTo), Provenance.Possible, typeArguments: Tuples(["string"])),
            E(ifooRun, implMixedRun, nameof(EdgeKind.MayDispatchTo), Provenance.Possible, typeArguments: Tuples(["int"], ["string"])),
            E(ifooPair, implBoxInt, nameof(EdgeKind.MayDispatchTo), Provenance.Possible, typeArguments: Tuples(["Order", "Order"])),
            E(boxValue, implBoxInt, nameof(EdgeKind.MayDispatchTo), Provenance.Possible, typeArguments: Tuples(["int"])),
            E(callInt, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo]), typeArguments: Tuples(["int"])),
            E(callInt, ifooRun, nameof(EdgeKind.StaticallyCalls)),
            E(callStr, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo]), typeArguments: Tuples(["string"])),
            E(callStr, ifooRun, nameof(EdgeKind.StaticallyCalls)),
            E(callPair, ifooPair, nameof(EdgeKind.Calls), receiver: Constraints([iFoo]), typeArguments: Tuples(["string", "int"])),
            E(callPair, ifooPair, nameof(EdgeKind.StaticallyCalls)),
            E(callBox, boxValue, nameof(EdgeKind.Reads), receiver: Constraints([iBox]), typeArguments: Tuples(["int"])),
            E(callBox, boxValue, nameof(EdgeKind.StaticallyCalls)),
            E(callOpen, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo])),
            E(callOpen, ifooRun, nameof(EdgeKind.StaticallyCalls)),
            E(callVariant, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo])),
            E(callVariant, ifooRun, nameof(EdgeKind.StaticallyCalls)),
            E(callMissing, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo])),
            E(callMissing, ifooRun, nameof(EdgeKind.StaticallyCalls)),
            E(callMalformed, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo]), typeArguments: "not-json"),
            E(callMalformed, ifooRun, nameof(EdgeKind.StaticallyCalls)),
            E(testCaller, ifooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo]), typeArguments: Tuples(["int"])),
            E(testCaller, ifooRun, nameof(EdgeKind.StaticallyCalls))
        };
        var fake = new FakeCapsuleEdgeStore(edges);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;
        var intDown = Trace(fake, declarations, callInt, ImpactDirection.Downstream, 3, defaultKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(implIntRun, intDown);
        Assert.Contains(implMixedRun, intDown);
        Assert.DoesNotContain(implStrRun, intDown);

        var strDown = Trace(fake, declarations, callStr, ImpactDirection.Downstream, 3, defaultKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(implStrRun, strDown);
        Assert.Contains(implMixedRun, strDown);
        Assert.DoesNotContain(implIntRun, strDown);

        var pairDown = Trace(fake, declarations, callPair, ImpactDirection.Downstream, 3, defaultKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(implBoxInt, pairDown);

        var boxDown = Trace(fake, declarations, callBox, ImpactDirection.Downstream, 3, defaultKinds)
            .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(implBoxInt, boxDown);

        foreach (var caller in new[] { callOpen, callVariant, callMissing, callMalformed })
        {
            var down = Trace(fake, declarations, caller, ImpactDirection.Downstream, 3, defaultKinds)
                .Symbols.Select(static symbol => symbol.SymbolId).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(implIntRun, down);
            Assert.Contains(implStrRun, down);
        }

        var projects = ProjectFacts.FromRows([
            new ProjectRow { Name = "App", AssemblyName = "Asm" },
            new ProjectRow
            {
                Name = "TestProject",
                AssemblyName = "TestAsm",
                MetadataReferenceIdentitiesJson = "[\"xunit.core, Version=1.0.0.0\"]"
            }
        ]);
        var productionCtx = new ContextTierContext(fake, declarations, "snap", SymbolId.Parse(callInt), 5, false, projects);
        var productionCallees = BuildDirectCallees(productionCtx);
        Assert.DoesNotContain(productionCallees, item => item.SymbolId == implStrRun);
        var testDown = Trace(new FakeCapsuleEdgeStore(edges), declarations, testCaller,
            ImpactDirection.Downstream, 2, defaultKinds);
        Assert.Contains(testDown.Symbols, item => item.SymbolId == implIntRun);
        var testPairCtx = new ContextTierContext(fake, declarations, "snap", SymbolId.Parse(testCaller), 5, false, projects);
        var testPairCallees = BuildDirectCallees(testPairCtx);
        Assert.Contains(testPairCallees, item => item.SymbolId == implIntRun);

        var frontier = Trace(fake, declarations, callInt, ImpactDirection.Downstream, 1, defaultKinds);
        Assert.True(frontier.Symbols.Single(item => item.SymbolId == ifooRun).IsFrontier);
        var oneHop = Trace(fake, declarations, callInt, ImpactDirection.Downstream, 2, defaultKinds);
        Assert.Contains(oneHop.Symbols, item => item.SymbolId == implIntRun);
        var upstreamInt = Trace(fake, declarations, implIntRun, ImpactDirection.Upstream, 2, defaultKinds);
        Assert.Contains(upstreamInt.Symbols, item => item.SymbolId == callInt);
        Assert.DoesNotContain(upstreamInt.Symbols, item => item.SymbolId == callStr);
    }

    [Fact]
    public void OneDispatchDecision()
    {
        var root = TestRepoRoot.Find();
        var trees = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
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
        var compilation = CSharpCompilation.Create("Lurp.GenericReceiverTests",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var calls = new List<(string Owner, string Type, string Member)>();
        var assignabilityDefinitions = new List<string>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is MethodDeclarationSyntax method && method.Identifier.Text == "IsAssignableTo")
                    assignabilityDefinitions.Add(Path.GetFileName(path));
                if (node is not InvocationExpressionSyntax invocation)
                    continue;
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target)
                    continue;
                var owner = model.GetEnclosingSymbol(invocation.SpanStart)?.ContainingType?.Name;
                if (owner == null)
                    continue;
                calls.Add((owner, target.ContainingType?.Name ?? string.Empty, target.Name));
            }
        }
        Assert.Single(assignabilityDefinitions);
        Assert.Equal("DispatchEligibility.cs", assignabilityDefinitions[0]);
        Assert.Contains(("ReachabilityWalk", "DispatchEligibility", "EvaluateAccessKind"), calls);
        var evaluateDefinitions = trees.SelectMany(item => item.Tree.GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Where(method => method.Identifier.Text == "EvaluateAccessKind"))
            .Count();
        Assert.Equal(1, evaluateDefinitions);
    }
}
