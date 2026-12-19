using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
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

    /// <param name="losses">
    ///     Replaces the stored binding rows when not empty. <paramref name="missingReader" />
    ///     removes the binding reader.
    /// </param>
    private JsonElement Assemble(string snapshot, string symbolId, int budget, bool missingReader = false,
        bool includeGenerated = false, params BindingIncompletenessRecord[] losses)
    {
        using var store = OpenStore(DbPath);
        IBindingIncompletenessStore? bindings = missingReader ? null
            : losses.Length == 0 ? store
            : new CapsuleCharacterizationTests.CapsuleBindingReader([.. losses]);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, symbolId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, budget, ContextRequest.DefaultMaxHops, includeGenerated), bindings, store);
        var json = ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Indented);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string? OmittedReason(JsonElement capsule, string category) =>
        capsule.GetProperty("omitted_tiers").EnumerateArray()
            .Where(entry => entry.GetProperty("category").GetString() == category)
            .Select(entry => entry.GetProperty("reason").GetString())
            .SingleOrDefault();

    private static void AssertSurfaceNeutralRecovery(JsonElement capsule)
    {
        var recovery = capsule.GetProperty("inclusion_reasons")
            .GetProperty("omitted_tiers_budget_exhausted").GetString()!;
        Assert.Contains("omitted tier", recovery, StringComparison.Ordinal);
        Assert.Contains("this anchor", recovery, StringComparison.Ordinal);
        Assert.Contains("next_cursor", recovery, StringComparison.Ordinal);
        Assert.DoesNotContain("--tier=", recovery, StringComparison.Ordinal);
        Assert.DoesNotContain("--content-budget", recovery, StringComparison.Ordinal);
    }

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

    [Fact]
    public async Task CutPublicCallers_MarkSurfacesBudgetExhausted_PartialThenAbsent()
    {
        var padding = new string('x', 3_000);
        var callerA = $"public void CallA() {{ var pad = \"{padding}\"; new Target().Hit(); }}";
        var callerB = $"public void CallB() {{ var pad = \"{padding}\"; new Target().Hit(); }}";
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace Dup; internal class Target { internal void Hit() { } }",
            ["CallerA.cs"] = $"namespace Dup; public class CallerA {{ {callerA} }}",
            ["CallerB.cs"] = $"namespace Dup; public class CallerB {{ {callerB} }}"
        });
        var anchor = ResolveSymbolId(snapshot, "global::Dup.Target.Hit");
        var callerAId = ResolveSymbolId(snapshot, "global::Dup.CallerA.CallA");
        var callerBId = ResolveSymbolId(snapshot, "global::Dup.CallerB.CallB");

        List<string> SurfaceIds(JsonElement capsule) => capsule.GetProperty("affected_public_surfaces").EnumerateArray()
            .Select(surface => surface.GetProperty("symbol_id").GetString()!).ToList();
        List<string> CallerIds(JsonElement capsule) => capsule.GetProperty("direct_callers").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!).ToList();
        int SurfaceRecords(JsonElement capsule) => capsule.GetProperty("omitted_tiers").EnumerateArray()
            .Count(entry => entry.GetProperty("category").GetString() == "affected_public_surfaces");

        var full = Assemble(snapshot, anchor, 50_000);
        Assert.Equal([callerAId, callerBId], SurfaceIds(full));
        Assert.Equal(["direct_callers", "direct_callers"],
            full.GetProperty("affected_public_surfaces").EnumerateArray()
                .Select(surface => surface.GetProperty("from_tier").GetString()));
        Assert.All(full.GetProperty("affected_public_surfaces").EnumerateArray(),
            surface => Assert.Contains(surface.GetProperty("symbol_id").GetString(), CallerIds(full)));
        Assert.Equal(0, SurfaceRecords(full));
        Assert.Equal(1, Occurrences(full, callerA));
        Assert.Equal(1, Occurrences(full, callerB));

        JsonElement? partial = null;
        for (var budget = 1_000; budget <= 3_000; budget += 50)
        {
            var candidate = Assemble(snapshot, anchor, budget);
            if (CallerIds(candidate).SequenceEqual([callerAId]) && SurfaceIds(candidate).SequenceEqual([callerAId]))
            {
                partial = candidate;
                break;
            }
        }

        Assert.True(partial != null, "no budget admitted exactly the first public caller with its surface");
        var partialCapsule = partial!.Value;
        Assert.Equal("budget_exhausted", OmittedReason(partialCapsule, "affected_public_surfaces"));
        Assert.Equal(1, SurfaceRecords(partialCapsule));
        Assert.Contains("affected_public_surfaces",
            partialCapsule.GetProperty("truncated_categories").EnumerateArray().Select(entry => entry.GetString()));
        Assert.Equal("direct_callers",
            partialCapsule.GetProperty("affected_public_surfaces")[0].GetProperty("from_tier").GetString());
        Assert.Contains("larger content budget",
            partialCapsule.GetProperty("inclusion_reasons").GetProperty("omitted_tiers_budget_exhausted").GetString(),
            StringComparison.Ordinal);

        JsonElement? absent = null;
        for (var budget = 200; budget <= 2_000; budget += 25)
        {
            var candidate = Assemble(snapshot, anchor, budget);
            if (CallerIds(candidate).Count == 0 && SurfaceIds(candidate).Count == 0
                && candidate.GetProperty("anchor").GetProperty("source").GetString() == "internal void Hit() { }")
            {
                absent = candidate;
                break;
            }
        }

        Assert.True(absent != null, "no budget admitted zero public callers with the anchor intact");
        var absentCapsule = absent!.Value;
        Assert.Equal("budget_exhausted", OmittedReason(absentCapsule, "affected_public_surfaces"));
        Assert.Equal(1, SurfaceRecords(absentCapsule));
        Assert.Contains("affected_public_surfaces",
            absentCapsule.GetProperty("truncated_categories").EnumerateArray().Select(entry => entry.GetString()));
    }

    [Fact]
    public async Task PrivateOnlySurfaces_AtFullBudget_AreProvedEmpty()
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace Dup; internal class Target { internal void Hit() { } }",
            ["Caller.cs"] = "namespace Dup; internal class Caller { private void Call() { new Target().Hit(); } }"
        });
        var anchor = ResolveSymbolId(snapshot, "global::Dup.Target.Hit");

        var capsule = Assemble(snapshot, anchor, 50_000);

        Assert.Empty(capsule.GetProperty("affected_public_surfaces").EnumerateArray());
        Assert.Equal("empty", OmittedReason(capsule, "affected_public_surfaces"));
        Assert.Single(capsule.GetProperty("omitted_tiers").EnumerateArray(),
            entry => entry.GetProperty("category").GetString() == "affected_public_surfaces");
        Assert.DoesNotContain("affected_public_surfaces",
            capsule.GetProperty("truncated_categories").EnumerateArray().Select(entry => entry.GetString()));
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

    private async Task<string> IndexNestedTypeAsync()
    {
        return await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Outer.cs"] = """
                namespace Dup;
                public class Outer
                {
                    public class A
                    {
                        public int InsideA() { return 1; }
                        public class Inner { public int InsideInner() { return 11; } }
                    }
                    public class B { public int InsideB() { return 2; } }
                    public int OuterMethod() { return 3; }
                    public int OuterField = 4;
                }
                """
        });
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
    public async Task NestedTypeAnchor_ShowsItsNestedSiblingsOnceAndNoOuterMembers()
    {
        var snapshot = await IndexNestedTypeAsync();
        var a = ResolveSymbolId(snapshot, "global::Dup.Outer.A");
        var b = ResolveSymbolId(snapshot, "global::Dup.Outer.B");
        var outerMethod = ResolveSymbolId(snapshot, "global::Dup.Outer.OuterMethod");
        var outerField = ResolveSymbolId(snapshot, "global::Dup.Outer.OuterField");
        var insideA = ResolveSymbolId(snapshot, "global::Dup.Outer.A.InsideA");
        var inner = ResolveSymbolId(snapshot, "global::Dup.Outer.A.Inner");

        var capsule = Assemble(snapshot, a, 50_000);
        var items = capsule.GetProperty("surrounding_source").EnumerateArray().ToList();
        var ids = items.Select(item => item.GetProperty("symbol_id").GetString()).ToList();

        Assert.Equal([b], ids);
        Assert.Equal(nameof(EdgeKind.Contains),
            items.Single(item => item.GetProperty("symbol_id").GetString() == b).GetProperty("edge_kind").GetString());
        Assert.DoesNotContain(outerMethod, ids);
        Assert.DoesNotContain(outerField, ids);
        Assert.DoesNotContain(insideA, ids);
        Assert.DoesNotContain(inner, ids);
        Assert.DoesNotContain(a, ids);
    }

    [Fact]
    public async Task MemberAnchor_SeesEveryPeerOfItsContainingType()
    {
        var snapshot = await IndexNestedTypeAsync();
        var a = ResolveSymbolId(snapshot, "global::Dup.Outer.A");
        var b = ResolveSymbolId(snapshot, "global::Dup.Outer.B");
        var outerMethod = ResolveSymbolId(snapshot, "global::Dup.Outer.OuterMethod");
        var outerField = ResolveSymbolId(snapshot, "global::Dup.Outer.OuterField");
        var insideA = ResolveSymbolId(snapshot, "global::Dup.Outer.A.InsideA");
        var inner = ResolveSymbolId(snapshot, "global::Dup.Outer.A.Inner");

        var capsule = Assemble(snapshot, outerMethod, 50_000);
        var ids = capsule.GetProperty("surrounding_source").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!).ToList();

        var expected = new[] { a, b, outerField }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, ids.Order(StringComparer.Ordinal).ToList());
        Assert.DoesNotContain(outerMethod, ids);

        var nestedCapsule = Assemble(snapshot, insideA, 50_000);
        var nestedIds = nestedCapsule.GetProperty("surrounding_source").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!).ToList();
        Assert.Equal([inner], nestedIds);
    }

    [Fact]
    public async Task NestedTypeTierPage_ListsOwnChildrenAndNestedSiblingsAcrossAllPages()
    {
        var snapshot = await IndexNestedTypeAsync();
        var a = ResolveSymbolId(snapshot, "global::Dup.Outer.A");
        var b = ResolveSymbolId(snapshot, "global::Dup.Outer.B");
        var insideA = ResolveSymbolId(snapshot, "global::Dup.Outer.A.InsideA");
        var inner = ResolveSymbolId(snapshot, "global::Dup.Outer.A.Inner");

        using var store = OpenStore(DbPath);
        var items = new List<CapsuleItem>();
        for (var offset = 0; ;)
        {
            var page = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(a),
                "surrounding_source", ContextRequest.DefaultMaxHops, false, offset, 1);
            Assert.Equal(3, page.TotalItems);
            items.AddRange(page.Items);
            offset += page.Items.Count;
            if (!page.HasMore)
                break;
            Assert.True(offset < 20, "the tier page does not advance");
        }

        var expected = new[] { b, insideA, inner }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, items.Select(item => item.SymbolId).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(items.Count, items.Select(item => item.SymbolId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(nameof(EdgeKind.Declares), items.Single(item => item.SymbolId == insideA).EdgeKind);
        Assert.Equal(nameof(EdgeKind.Contains), items.Single(item => item.SymbolId == inner).EdgeKind);
        Assert.Equal(nameof(EdgeKind.Contains), items.Single(item => item.SymbolId == b).EdgeKind);
    }

    [Fact]
    public async Task DuplicateSiblingEdge_ShowsTheSymbolOnceWithItsFirstSortedEdge()
    {
        var snapshot = await IndexNestedTypeAsync();
        var outer = ResolveSymbolId(snapshot, "global::Dup.Outer");
        var b = ResolveSymbolId(snapshot, "global::Dup.Outer.B");
        var outerMethod = ResolveSymbolId(snapshot, "global::Dup.Outer.OuterMethod");

        using (var connection = OpenDbConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO edges (snapshot_id, source_symbol_id, target_symbol_id, kind, provenance, extractor_version, source_document_path, source_start_line, source_start_column, source_end_line, source_end_column, is_cross_generated, type_arguments_json, receiver_type_constraints_json)
                SELECT snapshot_id, source_symbol_id, @target, 'Contains', provenance, extractor_version, source_document_path, source_start_line, source_start_column, source_end_line, source_end_column, is_cross_generated, type_arguments_json, receiver_type_constraints_json
                FROM edges
                WHERE snapshot_id = @snapshot AND source_symbol_id = @source AND target_symbol_id = @containsTarget AND kind = 'Contains';
                """;
            command.Parameters.AddWithValue("@snapshot", snapshot);
            command.Parameters.AddWithValue("@source", outer);
            command.Parameters.AddWithValue("@containsTarget", b);
            command.Parameters.AddWithValue("@target", outerMethod);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        using var store = OpenStore(DbPath);
        var page = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(outer),
            "surrounding_source", ContextRequest.DefaultMaxHops, false, 0, 100);

        Assert.Equal(4, page.TotalItems);
        var matches = page.Items.Where(item => item.SymbolId == outerMethod).ToList();
        Assert.Single(matches);
        Assert.Equal(nameof(EdgeKind.Contains), matches[0].EdgeKind);
        Assert.Equal(page.Items.Count, page.Items.Select(item => item.SymbolId).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task NestedTypeAnchor_GeneratedSibling_FollowsIncludeGenerated()
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Outer.cs"] = """
                namespace Dup;
                public class Outer
                {
                    public class A { public int InsideA() { return 1; } }
                    public class B { public int InsideB() { return 2; } }
                    public int OuterMethod() { return 3; }
                }
                """,
            ["Gen.g.cs"] = """
                // <auto-generated/>
                namespace Dup;
                public partial class Outer
                {
                    public class Gen { public int InsideGen() { return 5; } }
                }
                """
        });
        var a = ResolveSymbolId(snapshot, "global::Dup.Outer.A");
        var b = ResolveSymbolId(snapshot, "global::Dup.Outer.B");
        var gen = ResolveSymbolId(snapshot, "global::Dup.Outer.Gen");

        var capsule = Assemble(snapshot, a, 50_000);
        var ids = capsule.GetProperty("surrounding_source").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!).ToList();
        Assert.Equal([b], ids);

        var generatedCapsule = Assemble(snapshot, a, 50_000, includeGenerated: true);
        var generatedIds = generatedCapsule.GetProperty("surrounding_source").EnumerateArray()
            .Select(item => item.GetProperty("symbol_id").GetString()!).ToList();
        var expected = new[] { b, gen }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, generatedIds.Order(StringComparer.Ordinal).ToList());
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
        // tier is not a proved absence: it is budget_exhausted and recoverable with a tier fetch.
        Assert.Empty(capsule.GetProperty("surrounding_source").EnumerateArray());
        Assert.Equal("budget_exhausted", OmittedReason(capsule, "surrounding_source"));
        AssertSurfaceNeutralRecovery(capsule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CutTypeAnchor_UnobservableSiblingTier_IsStillBudgetExhausted(bool missingReader)
    {
        var padding = new string('x', 3_000);
        var (snapshot, part, _) = await IndexPartialTypeAsync($"public string AlphaMethod() {{ return \"{padding}\"; }}");
        // Without the binding reader, or with a loss that covers the whole project, the empty
        // tiers of the anchor documents are unresolved.
        BindingIncompletenessRecord[] losses = missingReader
            ? []
            : [new BindingIncompletenessRecord("Dup", null, BindingIncompletenessReason.CompilerError, 1, "0.0.0")];

        var capsule = Assemble(snapshot, part, 300, missingReader, losses: losses);

        Assert.DoesNotContain("BetaMethod", capsule.GetProperty("anchor").GetProperty("source").GetString(),
            StringComparison.Ordinal);
        // The two members were observed and the cut dropped them: a budget loss.
        Assert.Equal("budget_exhausted", OmittedReason(capsule, "surrounding_source"));
        var reasons = capsule.GetProperty("inclusion_reasons");
        AssertSurfaceNeutralRecovery(capsule);
        // Part has no contract, so that tier stays unresolved and keeps its explanation.
        Assert.Equal("unresolved", OmittedReason(capsule, "contracts"));
        Assert.True(reasons.TryGetProperty("omitted_tiers_unresolved", out _));
    }

    [Fact]
    public async Task CutTypeAnchor_WithOneUnresolvedTier_ReplacesItsExplanationAtEveryBudget()
    {
        var snapshot = await IndexFullAsync("Dup", new Dictionary<string, string>
        {
            ["Part.cs"] = $$"""
                namespace Dup;
                public class Part : IPart
                {
                    public int AlphaMethod() { return Helper.Seed(); }
                    {{BetaSource}}
                }
                """,
            ["Other.cs"] = "namespace Dup; public interface IPart { } public static class Helper { public static int Seed() { return 1; } }"
        });
        var part = ResolveSymbolId(snapshot, "global::Dup.Part");
        var anchor = Assemble(snapshot, part, 50_000).GetProperty("anchor");
        var fullSource = anchor.GetProperty("source").GetString()!;
        // The loss names the anchor document and a project outside the snapshot, so only the
        // anchor documents are unobservable. Part has a contract and a callee, so
        // surrounding_source is the one tier that can be unresolved.
        var loss = new BindingIncompletenessRecord("Outside",
            anchor.GetProperty("locations")[0].GetProperty("document_path").GetString(),
            BindingIncompletenessReason.CompilerError, 1, "0.0.0");

        var cutBudgets = 0;
        var wholeBudgets = 0;
        // The range runs from a budget that empties the anchor to one that fits the capsule. It
        // crosses the budgets where the anchor fits only without the unresolved explanation.
        for (var budget = 100; budget <= 1_500; budget += 10)
        {
            var capsule = Assemble(snapshot, part, budget, false, losses: [loss]);
            var cut = capsule.GetProperty("anchor").GetProperty("source").GetString() != fullSource;
            var reasons = capsule.GetProperty("inclusion_reasons");
            var expected = cut ? "budget_exhausted" : "unresolved";

            Assert.True(expected == OmittedReason(capsule, "surrounding_source"),
                $"budget {budget}, anchor cut {cut}: surrounding_source is {OmittedReason(capsule, "surrounding_source")}");
            Assert.True(!cut == reasons.TryGetProperty("omitted_tiers_unresolved", out _),
                $"budget {budget}, anchor cut {cut}: wrong presence of omitted_tiers_unresolved");
            if (cut)
            {
                cutBudgets++;
                AssertSurfaceNeutralRecovery(capsule);
            }
            else
            {
                wholeBudgets++;
            }
        }

        Assert.True(cutBudgets > 0 && wholeBudgets > 0, $"cut {cutBudgets}, whole {wholeBudgets}");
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
            cursor = page.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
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
                using var response = JsonDocument.Parse(McpToolText.Of(tool.LurpContext(symbol: part, tier: "surrounding_source", tier_limit: 1, cursor: cursor)));
                var page = response.RootElement.GetProperty("tier_page");
                mcpIds.AddRange(page.GetProperty("items").EnumerateArray()
                    .Select(item => item.GetProperty("symbol_id").GetString()!));
                cursor = page.GetProperty("page").GetProperty("next_cursor").GetString();
                Assert.True(mcpIds.Count < 20, "the cursor does not advance");
            } while (cursor != null);
        }

        var expected = members.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, cliIds.Order(StringComparer.Ordinal));
        Assert.Equal(expected, mcpIds.Order(StringComparer.Ordinal));
    }
}
