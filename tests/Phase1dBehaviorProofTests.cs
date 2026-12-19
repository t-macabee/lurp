using System.Text;
using System.Text.Json;
using Lurp.Adapters;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class Phase1dBehaviorProofTests : InMemoryTestBase
{
    private static CapsuleItem Item(string id, string? source) =>
        new(id, nameof(IndexedSymbolKind.Method), id, Provenance.CompilerProved, "Calls", source);

    private sealed class FixedTier(string name, CapsuleItem item, ContextTierContext context) : IContextTierBuilder
    {
        public string Name => name;
        public string InclusionReason => $"Synthetic tier for {name}.";
        public TierBindingScope BindingScope => TierBindingScope.CallerProjects;
        public ContextTierContext Context => context;

        public IEnumerable<ContextTierCandidate> EnumerateCandidates() =>
            [new ContextTierCandidate(item.SymbolId, item.EdgeKind, item.Provenance, item.InclusionReason, item.Relationship, item.Direct)];
    }

    private static ContextTierContext ItemContext(params CapsuleItem[] items)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var item in items)
            declarations.Add(item.SymbolId, item.FullyQualifiedName, Enum.Parse<IndexedSymbolKind>(item.Kind), item.Source);
        return new ContextTierContext(new FakeCapsuleEdgeStore([]), declarations, "snap", new SymbolId("T:Anchor", "fake"), 1, false);
    }

    [Fact]
    public void TierRegistry_OneItemPerTier_OrderedCountsAndSummedCosts()
    {
        var items = new[]
        {
            Item("T:Contracts", null),
            Item("M:Callees", "abcd"),
            Item("M:Callers", string.Empty),
            Item("T:Registered", "xy"),
            Item("M:Tests", null),
            Item("M:SecondDegree", "z"),
            Item("T:Surrounding", "12345")
        };
        var context = ItemContext(items);
        var builders = new IContextTierBuilder[]
        {
            new FixedTier("contracts", items[0], context),
            new FixedTier("direct_callees", items[1], context),
            new FixedTier("direct_callers", items[2], context),
            new FixedTier("registered_implementations", items[3], context),
            new FixedTier("relevant_tests", items[4], context),
            new FixedTier("second_degree_context", items[5], context),
            new FixedTier("surrounding_source", items[6], context)
        };
        var observation = new BindingObservation(false, false, false, false);

        var fits = new ContextCapsule(new CapsuleAnchor("T:Anchor", "Anchor", nameof(IndexedSymbolKind.Type), string.Empty));
        var total = ContextBudgeter.Apply(fits, context, builders, 1000, 0, observation);

        Assert.Equal(164, total);
        Assert.Equal(
            ["contracts", "direct_callees", "direct_callers", "registered_implementations", "relevant_tests", "second_degree_context", "surrounding_source"],
            ContextAssembler.TierNames);
        foreach (var tierName in ContextAssembler.TierNames)
            Assert.Single(ContextAssembler.GetTierItems(fits, tierName)!);
        Assert.Equal(
            ["T:Contracts", "M:Callees", "M:Callers", "T:Registered", "M:Tests", "M:SecondDegree", "T:Surrounding"],
            ContextAssembler.EnumerateTierItems(fits).Select(static item => item.SymbolId).ToList());
        Assert.All(
            [fits.Contracts.Count, fits.DirectCallees.Count, fits.DirectCallers.Count, fits.RegisteredImplementations.Count,
             fits.RelevantTests.Count, fits.SecondDegreeContext.Count, fits.SurroundingSource.Count],
            static count => Assert.Equal(1, count));

        var over = new ContextCapsule(new CapsuleAnchor("T:Anchor", "Anchor", nameof(IndexedSymbolKind.Type), string.Empty));
        var overTotal = ContextBudgeter.Apply(over, context, builders, 163, 0, observation);

        Assert.Equal(162, overTotal);
        Assert.Empty(over.SurroundingSource);
        Assert.Equal(["surrounding_source"], over.TruncatedCategories);
        Assert.Contains(over.OmittedTiers, static entry => entry.Category == "surrounding_source" && entry.Reason == "budget_exhausted");
        foreach (var tierName in ContextAssembler.TierNames.Where(static name => name != "surrounding_source"))
            Assert.Single(ContextAssembler.GetTierItems(over, tierName)!);
    }

    private sealed class ProofEdgeStore(List<EdgeRecord> edges) : IEdgeStore
    {
        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            [.. edges.Where(e => e.SnapshotId == snapshotId && (symbolId == null || e.SourceSymbolId == symbolId || e.TargetSymbolId == symbolId))];

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
            FakeEdgePages.ReadIncomingPage(edges, snapshotId, ownerIds, kinds, after, cancellationToken);

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
            FakeEdgePages.ReadOutgoingPage(edges, snapshotId, ownerIds, kinds, after, cancellationToken);

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            FakeEdgePages.CountIncoming(edges, snapshotId, ownerIds, kinds);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            FakeEdgePages.CountOutgoing(edges, snapshotId, ownerIds, kinds);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            FakeEdgePages.ReadScopedEvidence(edges, snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples) => [];

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated) => [];

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) => throw new NotSupportedException();

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static EdgeRecord ProofEdge(string source, string target, string kind = "Calls") => new()
    {
        SnapshotId = "test-snapshot",
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = Provenance.CompilerProved,
        ExtractorVersion = "1.0.0"
    };

    [Fact]
    public void WitnessLeafPaths_HandSortedEqualDepthBranches_AndExactCursors()
    {
        var reachability = new ImpactReachability(new ProofEdgeStore([
            ProofEdge("A", "B"), ProofEdge("B", "X"), ProofEdge("B", "Y"),
            ProofEdge("A", "C"), ProofEdge("C", "Z"),
            ProofEdge("A", "D"), ProofEdge("D", "A"),
            ProofEdge("A", "E", "Reads")
        ]), "test-snapshot");
        var result = reachability.Trace("A", ImpactDirection.Downstream, maxDepth: 10);

        var leaves = result.WitnessLeafPaths();
        Assert.Equal(["D", "E", "X", "Y", "Z"], leaves.Select(static path => path.Hops[^1].TargetSymbolId).ToList());
        Assert.Equal([1, 1, 2, 2, 2], leaves.Select(static path => path.TotalSteps).ToList());
        Assert.All(leaves, static path => Assert.False(path.Truncated));
        Assert.Empty(result.WitnessPath("A"));

        var page = ImpactPaging.BuildSymbolsResponse(
            "test-snapshot", new { }, "A", ImpactDirection.Downstream, 10, result, reachability, [], 0, 1, "fp", "impact", _ => 0);
        var cursor = CursorOf(page);
        Assert.Equal(ExpectedCursor(1), cursor);

        var resumed = ImpactPaging.BuildSymbolsResponse(
            "test-snapshot", new { }, "A", ImpactDirection.Downstream, 10, result, reachability, [], 1, 1, "fp", "impact", _ => 0);
        Assert.Equal(ExpectedCursor(2), CursorOf(resumed));
        Assert.NotEqual(page.symbols[0].symbol_id, resumed.symbols[0].symbol_id);

        static string ExpectedCursor(int offset) => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"SnapshotId\":\"test-snapshot\",\"Fingerprint\":\"fp\",\"Kind\":\"impact\",\"Offset\":" + offset + "}"));

        static string CursorOf(ImpactResponse response)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(response));
            return document.RootElement.GetProperty("page").GetProperty("next_cursor").GetString()!;
        }
    }

    [Fact]
    public void WitnessLeafPaths_NoEdges_EmptyPath()
    {
        var reachability = new ImpactReachability(new ProofEdgeStore([]), "test-snapshot");
        var result = reachability.Trace("A", ImpactDirection.Downstream, maxDepth: 10);
        Assert.Empty(result.Symbols);
        Assert.Empty(result.WitnessLeafPaths());
        Assert.Empty(result.WitnessPath("A"));
    }

    [Fact]
    public void CanonicalReaders_NestedDuplicatesBlanksFlatLegacyAndInvalidJson()
    {
        Assert.Equal("""[["T:A"],["T:B","T:A","T:B"]]""",
            EdgeMerge.SerializeTypeArguments([["T:B", "T:A", "T:B"], ["T:A"], []]));
        Assert.Equal("""[]""", EdgeMerge.SerializeTypeArguments([[" "]]));

        Assert.Equal([["T:B","T:A","T:B"]], EdgeMerge.DeserializeTypeArguments("""[["T:B","T:A","T:B"]]"""));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments("""[[" ","T:A","",null]]"""));
        Assert.Equal([["T:B","T:A","T:A"]], EdgeMerge.DeserializeTypeArguments("""["T:B","T:A","T:A"]"""));
        Assert.Equal([["T:A"]], EdgeMerge.DeserializeTypeArguments("""[["T:A"],["T:A"]]"""));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments("""[["T:A"],"x",["T:B"]]"""));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments("""[" ",""]"""));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments("[]"));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments(null));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments(" "));
        Assert.Empty(EdgeMerge.DeserializeTypeArguments("not json"));

        Assert.Equal([["T:A", "T:B"]], ReceiverTypeConstraints.Deserialize("""[["T:B","T:A","T:B"]]"""));
        Assert.Equal([["T:B"]], ReceiverTypeConstraints.Deserialize("""[["T:A"," "],["T:B"]]"""));
        Assert.Equal([["T:A"]], ReceiverTypeConstraints.Deserialize("""[[],["T:A"]]"""));
        Assert.Equal([["T:A"], ["T:B"]], ReceiverTypeConstraints.Deserialize("""[["T:B"],["T:A"]]"""));
        Assert.Empty(ReceiverTypeConstraints.Deserialize("""["T:A"]"""));
        Assert.Empty(ReceiverTypeConstraints.Deserialize(null));
        Assert.Empty(ReceiverTypeConstraints.Deserialize("not json"));
    }

    private static List<(string Source, string Target, string Provenance)> RegistersOf(Extraction extraction) =>
        [.. extraction.Result.Edges
            .Where(static edge => edge.Kind == nameof(EdgeKind.Registers))
            .Select(static edge => (DocId(edge.SourceSymbolId), DocId(edge.TargetSymbolId), edge.Provenance))
            .Distinct()
            .Order()];

    private static string DocId(string id) => id.IndexOf('|', StringComparison.Ordinal) is var bar and >= 0 ? id[..bar] : id;

    private static Dictionary<string, string> MixedSource() => new()
    {
        ["Mixed.cs"] = """
                       using System.Text.Json;
                       using System.Text.Json.Serialization;
                       using Microsoft.Extensions.DependencyInjection;
                       namespace N;
                       public interface IA { }
                       public class A : IA { }
                       public class Dto { [JsonPropertyName("a")] public int A { get; set; } }
                       public static class Reg
                       {
                           public static void Register(IServiceCollection s) { s.AddScoped<IA, A>(); }
                           public static string Write() => JsonSerializer.Serialize(new Dto());
                       }
                       """
    };

    [Fact]
    public async Task MixedAdapters_EnabledOnly_ThroughOneExtraction()
    {
        var expectedRegisters = new List<(string, string, string)>
        {
            ("M:N.Reg.Register(Microsoft.Extensions.DependencyInjection.IServiceCollection)", "T:N.A", Provenance.FrameworkDerived),
            ("T:N.IA", "T:N.A", Provenance.FrameworkDerived)
        }.Order().ToList();

        var all = await ExtractAsync(MixedSource(), runAdapters: true);
        Assert.Equal(expectedRegisters, RegistersOf(all));
        Assert.Single(all.Result.Annotations, static a => a.Kind == "serialization_contract" && a.Value == "name=a");

        var serializationOnly = await ExtractAsync(MixedSource(), adapterProvider: _ => [new SerializationAdapter()]);
        Assert.Empty(RegistersOf(serializationOnly));
        Assert.Single(serializationOnly.Result.Annotations, static a => a.Kind == "serialization_contract" && a.Value == "name=a");

        var diOnly = await ExtractAsync(MixedSource(), adapterProvider: _ => [new DependencyInjectionAdapter()]);
        Assert.Equal(expectedRegisters, RegistersOf(diOnly));
        Assert.DoesNotContain(diOnly.Result.Annotations, static a => a.Kind == "serialization_contract");
    }

    [Fact]
    public async Task ReflectionKinds_ExactCountsAndOrderInOneTree()
    {
        var extraction = await ExtractAsync(new Dictionary<string, string>
        {
            ["Source.cs"] = """
                            using System;
                            namespace N;
                            public class Target
                            {
                                public string Name { get; set; } = "";
                                public void Run() { }
                            }
                            public class User
                            {
                                public void Use(string name)
                                {
                                    var t = typeof(Target);
                                    var n = nameof(Target.Name);
                                    var m = typeof(Target).GetMethod("Run");
                                    var u = typeof(Target).GetMethod(name);
                                }
                            }
                            """
        });

        var sourceId = extraction.ResolveId("global::N.User.Use");
        var reflection = extraction.Result.Edges
            .Where(edge => edge.SourceSymbolId == sourceId && edge.Kind.StartsWith("Reflection", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(
            ["ReflectionTypeRef", "ReflectionTypeRef", "ReflectionTypeRef", "ReflectionMemberRef", "ReflectionNameCandidate", "ReflectionTargetUnknown", "ReflectionTargetUnknown"],
            reflection.Select(static edge => edge.Kind).ToList());
        Assert.Equal(7, reflection.Count);
        Assert.Equal(7, reflection.Select(static edge => (edge.Kind, edge.SourceStartLine, edge.SourceStartColumn)).Distinct().Count());
    }
}
