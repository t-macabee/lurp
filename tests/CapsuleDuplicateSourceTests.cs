using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
///     P09 contract: an assembled capsule delivers each piece of source once.
///     <c>affected_public_surfaces</c> holds references with no source, and
///     <c>surrounding_source</c> leaves out the siblings whose source the anchor already
///     delivers. Standalone tier pages carry no anchor source and keep every sibling. Each
///     expected value follows from the fixture text and that contract. The tests read only the
///     serialized capsule and the page JSON, so they also compile against the build before P09.
/// </summary>
public sealed class CapsuleDuplicateSourceTests : IntegrationTestBase
{
    private const string CallerSource = "public void CallsHitOnce() { new Target().Hit(); }";
    private const string AlphaSource = "public int AlphaMethod() { return 101; }";
    private const string BetaSource = "public int BetaMethod() { return 202; }";

    /// <summary>
    ///     Counts <paramref name="value" /> in every decoded string of <paramref name="element" />.
    ///     The raw JSON text is not searched: the serializer escapes characters such as <c>+</c>.
    /// </summary>
    private static int Occurrences(JsonElement element, string value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return element.EnumerateObject().Sum(property => Occurrences(property.Value, value));
            case JsonValueKind.Array:
                return element.EnumerateArray().Sum(item => Occurrences(item, value));
            case JsonValueKind.String:
                var text = element.GetString()!;
                var count = 0;
                for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
                     index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
                    count++;
                return count;
            default:
                return 0;
        }
    }

    private JsonElement Assemble(string snapshot, string symbolId, int budget)
    {
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, symbolId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, budget, ContextRequest.DefaultMaxHops), store, store);
        var json = ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Indented);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string? OmittedReason(JsonElement capsule, string category) =>
        capsule.GetProperty("omitted_tiers").EnumerateArray()
            .Where(entry => entry.GetProperty("category").GetString() == category)
            .Select(entry => entry.GetProperty("reason").GetString())
            .SingleOrDefault();

    [Fact]
    public async Task PublicSurface_IsAReference_SoTheCallerSourceAppearsOnce()
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace Dup; public class Target { public void Hit() { } }",
            ["Caller.cs"] = $"namespace Dup; public class Caller {{ {CallerSource} }}"
        });
        var anchor = ResolveSymbolId(snapshot, "global::Dup.Target.Hit");
        var caller = ResolveSymbolId(snapshot, "global::Dup.Caller.CallsHitOnce");

        var capsule = Assemble(snapshot, anchor, 50_000);

        // The public caller is a direct caller and a public surface. Its source belongs to
        // direct_callers only.
        Assert.Contains(capsule.GetProperty("direct_callers").EnumerateArray(),
            item => item.GetProperty("symbol_id").GetString() == caller);
        Assert.Equal(1, Occurrences(capsule, CallerSource));

        // Both public symbols are surfaces: the anchor, then the caller, each a reference to
        // the section that holds its source.
        var surfaces = capsule.GetProperty("affected_public_surfaces").EnumerateArray().ToList();
        Assert.Equal([anchor, caller], surfaces.Select(surface => surface.GetProperty("symbol_id").GetString()));
        Assert.Equal(["anchor", "direct_callers"], surfaces.Select(surface => surface.GetProperty("from_tier").GetString()));
        Assert.All(surfaces, surface => Assert.False(surface.TryGetProperty("source", out _)));
        Assert.Equal(["Caller.cs"], surfaces.Skip(1).Select(surface =>
            Path.GetFileName(surface.GetProperty("document_path").GetString())));
    }

    private async Task<(string Snapshot, string Part, string[] Members)> IndexPartialTypeAsync(string alphaBody)
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["A.cs"] = $$"""
                namespace Dup;
                public partial class Part
                {
                    {{alphaBody}}
                }
                """,
            ["B.cs"] = $$"""
                namespace Dup;
                public partial class Part
                {
                    {{BetaSource}}
                }
                """
        });
        // The implicit constructor has no declaring syntax and is not stored (D38), so the
        // two methods are the only members.
        string[] members =
        [
            ResolveSymbolId(snapshot, "global::Dup.Part.AlphaMethod"),
            ResolveSymbolId(snapshot, "global::Dup.Part.BetaMethod")
        ];
        return (snapshot, ResolveSymbolId(snapshot, "global::Dup.Part"), members);
    }

    [Fact]
    public async Task PartialTypeAnchor_HoldsEveryMember_SoSurroundingSourceRepeatsNone()
    {
        var (snapshot, part, _) = await IndexPartialTypeAsync(AlphaSource);

        var capsule = Assemble(snapshot, part, 50_000);
        var anchorSource = capsule.GetProperty("anchor").GetProperty("source").GetString()!;

        // The anchor joins both declaration parts, so it holds both members.
        Assert.Contains(AlphaSource, anchorSource, StringComparison.Ordinal);
        Assert.Contains(BetaSource, anchorSource, StringComparison.Ordinal);

        // Part has no other sibling: it is not nested, and every member lies inside a part.
        Assert.Empty(capsule.GetProperty("surrounding_source").EnumerateArray());
        Assert.Equal("empty", OmittedReason(capsule, "surrounding_source"));
        Assert.Equal(1, Occurrences(capsule, AlphaSource));
        Assert.Equal(1, Occurrences(capsule, BetaSource));
    }

    [Fact]
    public async Task SinglePartTypeAnchor_SurroundingSourceRepeatsNoMember()
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Single.cs"] = $$"""
                namespace Dup;
                public class Single
                {
                    {{AlphaSource}}
                    {{BetaSource}}
                }
                """
        });
        var single = ResolveSymbolId(snapshot, "global::Dup.Single");

        var capsule = Assemble(snapshot, single, 50_000);

        Assert.Equal(1, Occurrences(capsule, AlphaSource));
        Assert.Equal(1, Occurrences(capsule, BetaSource));
        Assert.DoesNotContain(capsule.GetProperty("surrounding_source").EnumerateArray(),
            item => item.GetProperty("symbol_id").GetString() is { } id && (id.Contains("AlphaMethod", StringComparison.Ordinal)
                                                                             || id.Contains("BetaMethod", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task NestedTypeAnchor_KeepsItsSiblingsOutsideTheAnchor()
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Outer.cs"] = """
                namespace Dup;
                public class Outer
                {
                    public class First { public int InsideFirst() { return 1; } }
                    public int OuterMethod() { return 3; }
                }
                """
        });
        var first = ResolveSymbolId(snapshot, "global::Dup.Outer.First");
        var outerMethod = ResolveSymbolId(snapshot, "global::Dup.Outer.OuterMethod");
        var insideFirst = ResolveSymbolId(snapshot, "global::Dup.Outer.First.InsideFirst");

        var capsule = Assemble(snapshot, first, 50_000);
        var ids = capsule.GetProperty("surrounding_source").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()).ToList();

        // OuterMethod is a member that Outer declares beside First and lies outside First's
        // span: it stays. InsideFirst lies inside the anchor: it leaves.
        Assert.Contains(outerMethod, ids);
        Assert.DoesNotContain(insideFirst, ids);
    }

    [Fact]
    public async Task PropertyAnchor_SurroundingSourceRepeatsNoAccessor()
    {
        const string setter = "set { _backing = value + 7; }";
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Holder.cs"] = $$"""
                namespace Dup;
                public class Holder
                {
                    private int _backing;
                    public int Value { get { return _backing; } {{setter}} }
                    public void Other() { _backing = 3; }
                }
                """
        });
        var value = ResolveSymbolId(snapshot, "global::Dup.Holder.Value");
        var other = ResolveSymbolId(snapshot, "global::Dup.Holder.Other");

        var capsule = Assemble(snapshot, value, 50_000);

        // The accessors lie inside the property declaration; Other lies outside it.
        Assert.Equal(1, Occurrences(capsule, setter));
        Assert.Contains(capsule.GetProperty("surrounding_source").EnumerateArray(),
            item => item.GetProperty("symbol_id").GetString() == other);
    }

    [Fact]
    public async Task CutTypeAnchor_MarksSurroundingSourceBudgetExhausted()
    {
        // AlphaMethod carries 3,000 characters, so a 300-token budget (900 characters) cuts
        // the anchor inside part A, before BetaMethod in part B.
        var padding = new string('x', 3_000);
        var (snapshot, part, _) = await IndexPartialTypeAsync($"public string AlphaMethod() {{ return \"{padding}\"; }}");

        var capsule = Assemble(snapshot, part, 300);
        var anchorSource = capsule.GetProperty("anchor").GetProperty("source").GetString()!;

        Assert.DoesNotContain("BetaMethod", anchorSource, StringComparison.Ordinal);
        Assert.Equal("summarized", OmittedReason(capsule, "anchor"));

        // The anchor no longer delivers the members that surrounding_source left out, so the
        // tier is not a proved absence: it is budget_exhausted and recoverable with --tier=.
        Assert.Empty(capsule.GetProperty("surrounding_source").EnumerateArray());
        Assert.Equal("budget_exhausted", OmittedReason(capsule, "surrounding_source"));
        Assert.Contains("--tier=<category>",
            capsule.GetProperty("inclusion_reasons").GetProperty("omitted_tiers_budget_exhausted").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task StandaloneTierPages_KeepEveryMember()
    {
        var (_, part, members) = await IndexPartialTypeAsync(AlphaSource);

        // CLI JSON pages of one item each.
        var cliIds = new List<string>();
        string? cursor = null;
        do
        {
            var args = new List<string>
            {
                "--mode=context", $"--symbol={part}", "--tier=surrounding_source", "--tier-limit=1",
                $"--output-dir={TestDir}", "--output=json"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var result = CapturingOutputSink.Capture(sink => ContextHandler.Run([.. args], sink));
            Assert.Null(result.Failure);
            using var page = JsonDocument.Parse(result.Stdout);
            cliIds.AddRange(page.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("symbol_id").GetString()!));
            cursor = page.RootElement.GetProperty("next_cursor").GetString();
            Assert.True(cliIds.Count < 20, "the cursor does not advance");
        } while (cursor != null);

        // MCP pages of one item each.
        var mcpIds = new List<string>();
        await using (var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]))
        {
            var tool = new ContextTool(session);
            cursor = null;
            do
            {
                using var response = JsonDocument.Parse(tool.LurpContext(symbol: part, tier: "surrounding_source", tier_limit: 1, cursor: cursor));
                var page = response.RootElement.GetProperty("tier_page");
                mcpIds.AddRange(page.GetProperty("items").EnumerateArray()
                    .Select(item => item.GetProperty("symbol_id").GetString()!));
                cursor = page.GetProperty("next_cursor").GetString();
                Assert.True(mcpIds.Count < 20, "the cursor does not advance");
            } while (cursor != null);
        }

        var expected = members.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, cliIds.Order(StringComparer.Ordinal));
        Assert.Equal(expected, mcpIds.Order(StringComparer.Ordinal));
    }
}
