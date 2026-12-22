using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class CapsuleFitCostTests : IntegrationTestBase
{
    private const int HubCallers = 754;

    private async Task<string> IndexHubAsync(string name, int callers, int anchorTextLength = 0)
    {
        var source = new StringBuilder();
        source.AppendLine(CultureInfo.InvariantCulture, $"namespace {name};");
        source.AppendLine("public class Target");
        source.AppendLine("{");
        source.AppendLine("    public void Hit()");
        source.AppendLine("    {");
        source.AppendLine(CultureInfo.InvariantCulture, $"        var text = \"{new string('x', anchorTextLength)}\";");
        source.AppendLine("    }");
        source.AppendLine("}");
        source.AppendLine("public static class Callers");
        source.AppendLine("{");
        for (var i = 0; i < callers; i++)
            source.AppendLine(CultureInfo.InvariantCulture, $"    public static void C{i:D4}(Target target) => target.Hit();");
        source.AppendLine("}");
        CreateProject(name, new Dictionary<string, string> { ["Hub.cs"] = source.ToString() });
        return await RunFullIndexAsync(DbPath);
    }

    private (ContextCapsule Capsule, int Measures, List<string> Rendered) Assemble(string snapshot, string anchor, int budget)
    {
        using var store = OpenStore(DbPath);
        var measures = 0;
        var rendered = new List<string>();
        ContextCapsuleJson.MeasureObserver.Value = () => measures++;
        QueryEvidencePrepared.RenderObserver.Value = rendered.Add;
        try
        {
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, budget, 3), store, store);
            return (capsule, measures, rendered);
        }
        finally
        {
            ContextCapsuleJson.MeasureObserver.Value = null;
            QueryEvidencePrepared.RenderObserver.Value = null;
        }
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(20_000, 3)]
    public async Task MeasureCountIndependentOfTotals(int anchorTextLength, int expected)
    {
        await IndexHubAsync("Small", 5, anchorTextLength);
        var snapshot = await IndexHubAsync("Large", HubCallers, anchorTextLength);

        var small = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Small.Target.Hit"), 24_000);
        var large = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Large.Target.Hit"), 24_000);

        Assert.Equal(5, small.Capsule.DirectCallers.Total);
        Assert.Equal(HubCallers, large.Capsule.DirectCallers.Total);
        Assert.InRange(large.Capsule.DirectCallers.Returned, 1, HubCallers - 1);
        Assert.Equal(expected, small.Measures);
        Assert.Equal(expected, large.Measures);
    }

    [Fact]
    public async Task RowThatNeverFitsLeavesTheAnchorSourceWhole()
    {
        const int budget = 24_000;
        var anchorText = new string('x', 15_000);
        CreateProject("Wide", new Dictionary<string, string>
        {
            ["Wide.cs"] = $$"""
                            namespace Wide;
                            public class Target
                            {
                                public void Hit()
                                {
                                    var text = "{{anchorText}}";
                                }
                            }
                            public static class Callers
                            {
                                public static void Call(Target target) { target.Hit(); var text = "{{new string('y', 30_000)}}"; }
                            }
                            """
        });
        var snapshot = await RunFullIndexAsync(DbPath);

        var (capsule, _, _) = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Wide.Target.Hit"), budget);

        Assert.Equal(1, capsule.DirectCallers.Total);
        Assert.Equal(0, capsule.DirectCallers.Returned);
        Assert.Contains(anchorText, capsule.Anchor.Source, StringComparison.Ordinal);
        Assert.DoesNotContain(capsule.OmittedTiers, static entry => entry.Category == "anchor");
        Assert.InRange(ContextCapsuleJson.Measure(capsule), 15_000, budget);
    }

    [Fact]
    public async Task RowsBeyondTheFillAreNotRendered()
    {
        var snapshot = await IndexHubAsync("Large", HubCallers);

        var (capsule, _, rendered) = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Large.Target.Hit"), 8_000);

        Assert.Equal(HubCallers, capsule.DirectCallers.Total);
        var callers = rendered.Distinct(StringComparer.Ordinal)
            .Count(static id => id.StartsWith("M:Large.Callers.", StringComparison.Ordinal));
        Assert.InRange(callers, 1, capsule.DirectCallers.Returned + 1);
    }

    [Fact]
    public async Task RowsThatCannotFitAreNotRead()
    {
        const int budget = 8_000;
        const int smallestRow = 200;
        var snapshot = await IndexHubAsync("Large", HubCallers);
        var anchor = ResolveSymbolId(snapshot, "global::Large.Target.Hit");
        using var store = OpenStore(DbPath);
        var declarations = DispatchProxy.Create<IDeclarationStore, DeclarationReadProbe>();
        var probe = (DeclarationReadProbe)declarations;
        probe.Target = store;

        var capsule = ContextAssembler.ResolveAndAssemble(store, declarations, new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, budget, 3), store, store);

        Assert.Equal(HubCallers, capsule.DirectCallers.Total);
        Assert.InRange(probe.PartIds.Count(static id => id.StartsWith("M:Large.Callers.", StringComparison.Ordinal)),
            1, budget / smallestRow);
    }

    [Theory]
    [InlineData("global::Large.Target.Hit")]
    [InlineData("global::Large.Target")]
    [InlineData("global::Large.Callers")]
    public async Task AlwaysWithinBudget(string anchorName)
    {
        var snapshot = await IndexHubAsync("Large", HubCallers, 6_000);
        var anchor = ResolveSymbolId(snapshot, anchorName);
        var mandatory = ContextCapsuleJson.Measure(Assemble(snapshot, anchor, 1_000).Capsule);
        Assert.InRange(mandatory, 1_000, 4_000);

        for (var budget = 2_000; budget <= 150_000; budget += 4_000)
        {
            var (capsule, _, _) = Assemble(snapshot, anchor, budget);
            var size = ContextCapsuleJson.Measure(capsule);
            Assert.True(size <= Math.Max(budget, mandatory), $"budget {budget}: capsule is {size} bytes, mandatory {mandatory}");
        }
    }

    public class DeclarationReadProbe : DispatchProxy
    {
        public IDeclarationStore Target { get; set; } = null!;

        public HashSet<string> PartIds { get; } = new(StringComparer.Ordinal);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IDeclarationStore.GetDeclarationParts) && args![1] is IEnumerable<string> ids)
                PartIds.UnionWith(ids);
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
}
