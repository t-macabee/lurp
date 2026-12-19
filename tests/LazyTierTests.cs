using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class LazyTierTests
{
    private const string Assembly = "Asm";

    private static string Id(int index) => SymbolId.Compose($"M:Ns.Candidate{index:D3}", Assembly);

    private sealed class CandidateTier : IContextTierBuilder
    {
        private readonly IReadOnlyList<string> _ids;
        public int Enumerated { get; private set; }
        public string Name { get; }
        public string InclusionReason => "candidates";
        public TierBindingScope BindingScope { get; }
        public string? EmptyReason { get; }
        public ContextTierContext Context { get; }

        public CandidateTier(ContextTierContext context, string name, IEnumerable<string> ids,
            TierBindingScope bindingScope = TierBindingScope.CallerProjects, string? emptyReason = null)
        {
            Context = context;
            Name = name;
            _ids = [.. ids];
            BindingScope = bindingScope;
            EmptyReason = emptyReason;
        }

        public IEnumerable<ContextTierCandidate> EnumerateCandidates()
        {
            foreach (var id in _ids)
            {
                Enumerated++;
                yield return new ContextTierCandidate(id, nameof(EdgeKind.Calls), Provenance.CompilerProved);
            }
        }
    }

    private static ContextTierContext Context(FakeCapsuleDeclarationStore declarations, bool includeGenerated = true)
    {
        return new ContextTierContext(new FakeCapsuleEdgeStore([]), declarations, "snap",
            new SymbolId("M:Ns.Anchor", Assembly), 1, includeGenerated);
    }

    private static FakeCapsuleDeclarationStore Declarations(IEnumerable<string> ids, int sourceLength = 10)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        var source = new string('x', sourceLength);
        foreach (var id in ids)
            declarations.Add(id, id, IndexedSymbolKind.Method, source);
        return declarations;
    }

    private static ContextCapsule Capsule(string anchor = "") =>
        new(new CapsuleAnchor("M:Ns.Anchor|Asm", "NS.Anchor", nameof(IndexedSymbolKind.Method), anchor));

    private static BindingObservation Observable => new(false, false, false, false);

    [Fact]
    public void AnchorAloneOverBudget_SkipsAllMaterializers_AndFittingArmCallsThem()
    {
        var ids = new[] { Id(0), Id(1) };
        var declarations = Declarations(ids);
        declarations.ThrowOnParts.Add(Id(0));
        declarations.ThrowOnParts.Add(Id(1));
        var context = Context(declarations);
        var tier = new CandidateTier(context, "direct_callers", ids);
        var over = Capsule();
        ContextBudgeter.Apply(over, context, [tier], 1, Observable);
        Assert.Empty(over.DirectCallers);
        Assert.True(over.Truncated);
        Assert.Equal(["direct_callers"], over.TruncatedCategories);
        Assert.Contains(over.OmittedTiers, static entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });
        Assert.Empty(declarations.PartsRequests);
        Assert.Equal(1, tier.Enumerated);

        declarations.ThrowOnParts.Clear();
        var fits = Capsule();
        var fitting = new CandidateTier(context, "direct_callers", ids);
        ContextBudgeter.Apply(fits, context, [fitting], 5000, Observable);
        Assert.Equal(ids, fits.DirectCallers.Select(item => item.SymbolId).ToArray());
        Assert.False(fits.Truncated);
        Assert.Single(declarations.PartsRequests);
        Assert.Equal(ids.Order(StringComparer.Ordinal).ToArray(),
            declarations.PartsRequests[0].Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ExactFit_OneCharacterMiss_AndCheaperTrailingItem()
    {
        var exactDeclarations = Declarations([Id(0), Id(1)], 16);
        var exactContext = Context(exactDeclarations);
        var probe = Capsule();
        ContextBudgeter.Apply(probe, exactContext, [new CandidateTier(exactContext, "direct_callers", [Id(0), Id(1)])],
            100_000, Observable);
        var exactBudget = CapsuleBudgetEnforcer.Measure(probe);
        var exact = Capsule();
        ContextBudgeter.Apply(exact, exactContext, [new CandidateTier(exactContext, "direct_callers", [Id(0), Id(1)])],
            exactBudget, Observable);
        Assert.Equal(2, exact.DirectCallers.Count);
        Assert.False(exact.Truncated);
        Assert.Empty(exact.OmittedTiers);

        var missDeclarations = new FakeCapsuleDeclarationStore();
        missDeclarations.Add(Id(0), Id(0), IndexedSymbolKind.Method, new string('x', 16));
        missDeclarations.Add(Id(1), Id(1), IndexedSymbolKind.Method, new string('x', 17));
        var missContext = Context(missDeclarations);
        var miss = Capsule();
        ContextBudgeter.Apply(miss, missContext,
            [new CandidateTier(missContext, "direct_callers", [Id(0), Id(1)])], exactBudget, Observable);
        Assert.Equal([Id(0)], miss.DirectCallers.Select(item => item.SymbolId).ToArray());
        Assert.True(miss.Truncated);
        Assert.Contains(miss.OmittedTiers, static entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });
        Assert.Single(missDeclarations.PartsRequests);

        var cheapDeclarations = Declarations([Id(0)], 100);
        cheapDeclarations.Add(Id(1), Id(1), IndexedSymbolKind.Method, "y");
        var cheapContext = Context(cheapDeclarations);
        var cheap = Capsule();
        ContextBudgeter.Apply(cheap, cheapContext,
            [new CandidateTier(cheapContext, "direct_callers", [Id(0), Id(1)])], CapsuleBudgetEnforcer.Measure(Capsule()), Observable);
        Assert.Empty(cheap.DirectCallers);
        Assert.Contains(cheap.OmittedTiers, static entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });

        var cheapFits = Capsule();
        var cheapFitting = new CandidateTier(cheapContext, "direct_callers", [Id(0), Id(1)]);
        ContextBudgeter.Apply(cheapFits, cheapContext, [cheapFitting], 5000, Observable);
        Assert.Equal([Id(0), Id(1)], cheapFits.DirectCallers.Select(item => item.SymbolId).ToArray());
        Assert.DoesNotContain(cheapFits.OmittedTiers, static entry => entry.Category == "direct_callers");
    }

    [Fact]
    public void MidBlockAndBoundaryMiss_StopAtTheBlockAndDoNotEnumerateLaterBlocks()
    {
        var ids = Enumerable.Range(0, 60).Select(Id).ToArray();
        var midDeclarations = Declarations(ids, 10);
        foreach (var id in ids.Skip(25))
            midDeclarations.ThrowOnParts.Add(id);
        var midContext = Context(midDeclarations);
        var midTier = new CandidateTier(midContext, "direct_callers", ids);
        var midProbeContext = Context(Declarations(ids, 10));
        var midProbe = Capsule();
        ContextBudgeter.Apply(midProbe, midProbeContext,
            [new CandidateTier(midProbeContext, "direct_callers", ids.Take(3).ToArray())], 100_000, Observable);
        var midBudget = CapsuleBudgetEnforcer.Measure(midProbe);
        var mid = Capsule();
        ContextBudgeter.Apply(mid, midContext, [midTier], midBudget, Observable);
        Assert.Equal(3, mid.DirectCallers.Count);
        Assert.Equal(25, midTier.Enumerated);
        Assert.Single(midDeclarations.PartsRequests);
        Assert.Equal(25, midDeclarations.PartsRequests[0].Count);
        Assert.Contains(mid.OmittedTiers, static entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });

        var boundaryDeclarations = Declarations(ids, 10);
        foreach (var id in ids.Skip(50))
            boundaryDeclarations.ThrowOnParts.Add(id);
        var boundaryContext = Context(boundaryDeclarations);
        var boundaryTier = new CandidateTier(boundaryContext, "direct_callers", ids);
        var boundaryProbeContext = Context(Declarations(ids, 10));
        var boundaryProbe = Capsule();
        ContextBudgeter.Apply(boundaryProbe, boundaryProbeContext,
            [new CandidateTier(boundaryProbeContext, "direct_callers", ids.Take(25).ToArray())], 100_000, Observable);
        var boundaryBudget = CapsuleBudgetEnforcer.Measure(boundaryProbe);
        var boundary = Capsule();
        ContextBudgeter.Apply(boundary, boundaryContext, [boundaryTier], boundaryBudget, Observable);
        Assert.Equal(25, boundary.DirectCallers.Count);
        Assert.Equal(50, boundaryTier.Enumerated);
        Assert.Equal(2, boundaryDeclarations.PartsRequests.Count);
        Assert.All(boundaryDeclarations.PartsRequests, request => Assert.Equal(25, request.Count));
        Assert.Contains(boundary.OmittedTiers, static entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });

        var fittingDeclarations = Declarations(ids, 10);
        var fittingContext = Context(fittingDeclarations);
        var fittingTier = new CandidateTier(fittingContext, "direct_callers", ids);
        var fitting = Capsule();
        ContextBudgeter.Apply(fitting, fittingContext, [fittingTier], 100_000, Observable);
        Assert.Equal(60, fitting.DirectCallers.Count);
        Assert.Equal(60, fittingTier.Enumerated);
        Assert.Equal(3, fittingDeclarations.PartsRequests.Count);
        Assert.Equal([25, 25, 10], fittingDeclarations.PartsRequests.Select(request => request.Count).ToArray());
    }

    [Fact]
    public void GenuineEmpty_AndEveryOmissionReason()
    {
        var declarations = Declarations([]);
        var context = Context(declarations);
        var empty = Capsule();
        ContextBudgeter.Apply(empty, context, [new CandidateTier(context, "direct_callers", [])], 5000, Observable);
        Assert.Equal("empty", Assert.Single(empty.OmittedTiers).Reason);
        Assert.False(empty.Truncated);

        var unresolved = Capsule();
        ContextBudgeter.Apply(unresolved, context,
            [new CandidateTier(context, "direct_callers", [])], 5000, new BindingObservation(true, false, false, false));
        Assert.Equal("unresolved", Assert.Single(unresolved.OmittedTiers).Reason);

        var depthDeclarations = Declarations([]);
        var depthContext = new ContextTierContext(new FakeCapsuleEdgeStore([]), depthDeclarations, "snap",
            new SymbolId("M:Ns.Anchor", Assembly), 1, true);
        var depth = Capsule();
        ContextBudgeter.Apply(depth, depthContext, [new SecondDegreeContextTierBuilder(depthContext)], 5000, Observable);
        Assert.Equal("depth_bounded", Assert.Single(depth.OmittedTiers).Reason);

        var anchor = SymbolId.Compose("M:Ns.Anchor", Assembly);
        var runtimeDeclarations = Declarations([anchor]);
        var runtimeEdges = new FakeCapsuleEdgeStore([
            new EdgeRecord
            {
                SnapshotId = "snap",
                SourceSymbolId = anchor,
                TargetSymbolId = anchor,
                Kind = nameof(EdgeKind.Registers),
                Provenance = Provenance.RuntimeUnknown,
                ExtractorVersion = "1.0.0"
            }
        ]);
        var runtimeContext = new ContextTierContext(runtimeEdges, runtimeDeclarations, "snap",
            SymbolId.Parse(anchor), 1, true);
        var runtime = Capsule();
        ContextBudgeter.Apply(runtime, runtimeContext,
            [new RegisteredImplementationsTierBuilder(runtimeContext)], 5000, Observable);
        Assert.Equal("unmodeled_construct", Assert.Single(runtime.OmittedTiers).Reason);
        Assert.Empty(runtime.RegisteredImplementations);
        Assert.DoesNotContain(runtimeDeclarations.PartsRequests.SelectMany(request => request),
            id => id == "runtime:unknown");
    }
}
