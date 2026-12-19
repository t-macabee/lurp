using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class CapsuleCharacterizationTests : IntegrationTestBase
{
    private static readonly string[] PagedCallers = ["CallerA.A", "CallerB.B", "CallerC.C"];

    private const string AnchorSource = """
                                        namespace TestProject;

                                        public class Anchor
                                        {
                                            public int UsedByCaller(int x) => x;

                                            public void Unused() { }

                                            public string LargeAnchor(int p1, string p2, bool p3, double p4, long p5)
                                            {
                                                // Padding to make this method large enough that a low budget
                                                // forces the "anchor" budget_exhausted contract for D2 floor.
                                                var a = p1 + p5;
                                                var b = p2 ?? "default";
                                                var c = p3 && p4 > 0;
                                                var d = new System.Collections.Generic.List<int> { p1, (int)p5 };
                                                var e = d.Count > 0 ? d[0] : -1;
                                                return b + ":" + a + "/" + e + "/" + c;
                                            }
                                        }

                                        public class Caller
                                        {
                                            public int CallAnchor() => new Anchor().UsedByCaller(42);

                                            public string CallLargeAnchor() => new Anchor().LargeAnchor(1, "x", true, 0.5, 10);
                                        }
                                        // -- D5 gap-anchor comment target (line 28) --
                                        """;

    private const string StandaloneSource = """
                                            namespace TestProject;

                                            public class Standalone
                                            {
                                                public void NoCallers() { }
                                            }
                                            """;

    private async
        Task<(string SnapshotId, string UnusedId, string UsedId, string StandaloneId, string LargeAnchorId, string
            AnchorFile)> IndexFixtureAsync()
    {
        CreateProject("TestProject",
            new Dictionary<string, string>
            {
                ["Anchor.cs"] = AnchorSource,
                ["Standalone.cs"] = StandaloneSource
            });
        var snapshotId = await RunFullIndexAsync(DbPath);

        var unusedId = ResolveSymbolId(snapshotId, "global::TestProject.Anchor.Unused");
        var usedId = ResolveSymbolId(snapshotId, "global::TestProject.Anchor.UsedByCaller");
        var standaloneId = ResolveSymbolId(snapshotId, "global::TestProject.Standalone.NoCallers");
        var largeAnchorId = ResolveSymbolId(snapshotId, "global::TestProject.Anchor.LargeAnchor");
        const string anchorFile = "src/TestProject/Anchor.cs";

        return (snapshotId, unusedId, usedId, standaloneId, largeAnchorId, anchorFile);
    }

    private static ContextAssemblyOptions DefaultOptions(int budget = 5000, int maxHops = 1)
    {
        return new ContextAssemblyOptions(ContextIntent.Inspect, budget, maxHops);
    }

    // ── D2 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capsule_RespectsContentBudget_Generous()
    {
        var (snapshotId, _, usedId, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, usedId, null, null);
            var options = DefaultOptions(5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            Assert.True(capsule.EstimatedTokens <= 5000,
                $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded generous budget (5000).");
            Assert.False(capsule.Truncated,
                "Capsule should not be truncated at generous budget.");
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_RespectsContentBudget_Mid()
    {
        var (snapshotId, _, usedId, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, usedId, null, null);
            var options = DefaultOptions(200, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            Assert.True(capsule.EstimatedTokens <= 200,
                $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded mid budget (200).");
            Assert.True(capsule.Truncated, "Capsule should be truncated at mid budget.");
            Assert.NotEmpty(capsule.OmittedTiers);
            Assert.Contains(capsule.OmittedTiers, e => e.Reason == "budget_exhausted");
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_RespectsContentBudget_SmallButAboveFloor()
    {
        var (snapshotId, _, usedId, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, usedId, null, null);
            // 160 tokens = 480 chars at CharsPerToken 3: the same character budget
            // as 120 tokens at the former divisor 4, just above the retained floor.
            var options = DefaultOptions(160, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            Assert.True(capsule.EstimatedTokens <= 160,
                $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded small budget (160).");
            Assert.True(capsule.Truncated, "Capsule should be truncated at small budget.");
            Assert.DoesNotContain(capsule.OmittedTiers,
                e => e is { Category: "anchor", Reason: "budget_exhausted" });
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_RespectsContentBudget_FloorAnchorBudgetExhausted()
    {
        var (snapshotId, _, _, _, largeAnchorId, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, largeAnchorId, null, null);
            var options = DefaultOptions(1, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            Assert.Contains(capsule.OmittedTiers,
                e => e is { Category: "anchor", Reason: "budget_exhausted" });
        }
        finally
        {
            store.Close();
        }
    }

    // ── D3 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capsule_EmptyTier_MeansProvedAbsence()
    {
        var (snapshotId, unusedId, _, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, unusedId, null, null);
            var options = DefaultOptions(5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            // direct_callers tier must be empty — nothing calls Anchor.Unused
            Assert.Empty(capsule.DirectCallers);
            // omitted_tiers records the proved absence
            Assert.Contains(capsule.OmittedTiers,
                e => e is { Category: "direct_callers", Reason: "empty" });
            // InclusionReasons must NOT contain omitted_tiers_unresolved
            Assert.False(capsule.InclusionReasons.ContainsKey("omitted_tiers_unresolved"),
                "Proved-absence capsule must not carry the 'unresolved' inclusion reason.");
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_EmptyTier_StandaloneClassNoCallers()
    {
        var (snapshotId, _, _, standaloneId, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, standaloneId, null, null);
            var options = DefaultOptions(5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            Assert.Empty(capsule.DirectCallers);
            Assert.Contains(capsule.OmittedTiers,
                e => e is { Category: "direct_callers", Reason: "empty" });
            Assert.False(capsule.InclusionReasons.ContainsKey("omitted_tiers_unresolved"));
        }
        finally
        {
            store.Close();
        }
    }

    // ── D4 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capsule_EmptyTier_UsesTheProjectsThatCanCallTheAnchor()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Good.cs"] = "namespace Core; class Owner { private void Unused() { } }",
            ["Second.cs"] = "namespace Core; class Second { }"
        }, msbuildProperties: new Dictionary<string, string> { ["AssemblyName"] = "CoreAssembly" });
        CreateProject("Client", new Dictionary<string, string> { ["Client.cs"] = "class Client { }" },
            projectReferences: ["Core"]);
        CreateProject("Tests", new Dictionary<string, string> { ["Tests.cs"] = "class Tests { }" },
            projectReferences: ["Client"]);
        CreateProject("Other", new Dictionary<string, string> { ["Other.cs"] = "class Other { }" });
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Owner.Unused");
        using var store = OpenStore(DbPath);

        Check([], "empty", "empty");
        Check([Loss("Core", "src/Core/Second.cs")], "unresolved", "empty");
        Check([Loss("Client", "src/Client/Client.cs")], "unresolved", "empty");
        Check([Loss("Tests", "src/Tests/Tests.cs")], "unresolved", "empty");
        Check([Loss("Other", "src/Other/Other.cs")], "empty", "empty");
        Check([Loss("Other", "src/Other/Other.cs")], "unresolved", "empty", hasProjectFacts: false);
        Check([Loss("Client", null, BindingIncompletenessReason.ProjectUnreadable)], "unresolved", "empty");
        Check([Loss("Core", "src/Core/Good.cs", BindingIncompletenessReason.ConventionScan)], "empty", "empty");
        Check([Loss("Core", @"src\Core\Good.cs")], "unresolved", "unresolved");
        // A project-wide loss without project facts cannot be mapped to documents, so no scope can prove absence.
        Check([Loss("Core", null)], "unresolved", "unresolved", hasProjectFacts: false);
        Check([Loss("Core", null)], "unresolved", "unresolved");
        Check([Loss("Other", null)], "empty", "empty");

        // Assembly names are case-insensitive. A row whose stored name differs only in case still owns the anchor.
        using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE projects SET assembly_name = 'coreassembly' WHERE snapshot_id = $snapshot AND name = 'Core';";
            command.Parameters.AddWithValue("$snapshot", snapshot);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Check([Loss("Other", "src/Other/Other.cs")], "empty", "empty");
        Check([Loss("Client", "src/Client/Client.cs")], "unresolved", "empty");

        static BindingIncompletenessRecord Loss(string project, string? path,
            string reason = BindingIncompletenessReason.CompilerError) => new(project, path, reason, 1, "0.0.0");

        void Check(List<BindingIncompletenessRecord> records, string upstream, string downstream, bool hasProjectFacts = true)
        {
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
                DefaultOptions(50_000, 2), new CapsuleBindingReader(records), hasProjectFacts ? store : null);
            foreach (var tier in new[] { "direct_callers", "second_degree_context", "relevant_tests", "registered_implementations", "affected_public_surfaces" })
                Assert.Equal(upstream, Assert.Single(capsule.OmittedTiers, entry => entry.Category == tier).Reason);
            foreach (var tier in new[] { "contracts", "direct_callees", "surrounding_source" })
                Assert.Equal(downstream, Assert.Single(capsule.OmittedTiers, entry => entry.Category == tier).Reason);
            Assert.Equal(upstream == "unresolved" || downstream == "unresolved",
                capsule.InclusionReasons.ContainsKey("omitted_tiers_unresolved"));
            if (capsule.InclusionReasons.TryGetValue("omitted_tiers_unresolved", out var explanation))
            {
                // The private anchor needs no friend facts, so the explanation must not name them.
                Assert.Contains("Only tiers marked 'empty' are a proved absence.", explanation);
                Assert.DoesNotContain("friend", explanation);
            }
        }
    }

    internal sealed class CapsuleBindingReader(List<BindingIncompletenessRecord> records) : IBindingIncompletenessStore
    {
        public List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName) => records;
    }

    [Fact]
    public async Task Capsule_UnresolvedTier_WhenAnchorRegionHasLostBindings()
    {
        var (snapshotId, unusedId, _, _, _, anchorFile) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            // Seed a binding_incompleteness row for the anchor's document.
            // The project_unreadable row covers this anchor's document.
            store.SaveBindingIncompleteness(snapshotId,
            [
                new BindingIncompletenessRecord(
                    "TestProject",
                    anchorFile,
                    "project_unreadable",
                    1,
                    "0.0.0")
            ]);

            var lookup = new ContextLookup(snapshotId, unusedId, null, null);
            var options = DefaultOptions(5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            // The empty direct_callers tier must have reason "unresolved" (not "empty")
            Assert.Contains(capsule.OmittedTiers,
                e => e is { Category: "direct_callers", Reason: "unresolved" });
            Assert.DoesNotContain(capsule.OmittedTiers,
                e => e is { Category: "direct_callers", Reason: "empty" });
            // InclusionReasons must contain omitted_tiers_unresolved
            Assert.True(capsule.InclusionReasons.ContainsKey("omitted_tiers_unresolved"));
            Assert.Contains("unresolved", capsule.InclusionReasons["omitted_tiers_unresolved"]);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_UnresolvedTier_NullBindingStoreTreatedAsUnobservable()
    {
        var (snapshotId, unusedId, _, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            // Pass null for bindingIncompletenessStore — absence of the reader
            // must read as unobservable, not proved-absent.
            var lookup = new ContextLookup(snapshotId, unusedId, null, null);
            var options = DefaultOptions(5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, null, store);

            Assert.NotNull(capsule);
            Assert.Contains(capsule.OmittedTiers,
                e => e is { Category: "direct_callers", Reason: "unresolved" });
            Assert.True(capsule.InclusionReasons.ContainsKey("omitted_tiers_unresolved"));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_SecondDegreeAtOneHop_IsDepthBounded()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                           namespace TestProject;
                           public class Chain
                           {
                               public void A() => B();
                               public void B() => C();
                               public void C() { }
                           }
                           """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var aId = ResolveSymbolId(snapshot, "global::TestProject.Chain.A");
        var bId = ResolveSymbolId(snapshot, "global::TestProject.Chain.B");
        var cId = ResolveSymbolId(snapshot, "global::TestProject.Chain.C");
        using var store = OpenStore(DbPath);
        var loss = new BindingIncompletenessRecord("TestProject", "src/TestProject/Chain.cs",
            BindingIncompletenessReason.CompilerError, 1, "0.0.0");

        var oneHop = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, cId, null, null),
            DefaultOptions(50_000, 1), store, store);
        Assert.Equal(bId, Assert.Single(oneHop.DirectCallers).SymbolId);
        Assert.Empty(oneHop.SecondDegreeContext);
        Assert.Equal("depth_bounded",
            Assert.Single(oneHop.OmittedTiers, entry => entry.Category == "second_degree_context").Reason);
        Assert.False(oneHop.Truncated);
        Assert.DoesNotContain("second_degree_context", oneHop.TruncatedCategories);
        Assert.False(oneHop.InclusionReasons.ContainsKey("omitted_tiers_budget_exhausted"));

        var oneHopWithLoss = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, cId, null, null),
            DefaultOptions(50_000, 1), new CapsuleBindingReader([loss]), store);
        Assert.Equal("depth_bounded",
            Assert.Single(oneHopWithLoss.OmittedTiers, entry => entry.Category == "second_degree_context").Reason);
        Assert.DoesNotContain("second_degree_context", oneHopWithLoss.TruncatedCategories);

        var page = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(cId),
            "second_degree_context", 1, false, 0, 25);
        Assert.Equal(0, page.TotalItems);
        Assert.Empty(page.Items);

        var twoHops = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, cId, null, null),
            DefaultOptions(50_000, 2), store, store);
        Assert.Equal(aId, Assert.Single(twoHops.SecondDegreeContext).SymbolId);
        Assert.DoesNotContain(twoHops.OmittedTiers, entry => entry.Category == "second_degree_context");

        var summary = await CliModeRunner.RunAsync("context", [
            $"--symbol={cId}", "--max-hops=1", "--output=summary", $"--output-dir={TestDir}"]);
        Assert.Contains("omitted: second_degree_context (depth_bounded)", summary);
        Assert.DoesNotContain("fetch with --tier=second_degree_context", summary);
        Assert.Contains("truncated: False", summary);

        using var cliDoc = JsonDocument.Parse(await CliModeRunner.RunAsync("context", [
            $"--symbol={cId}", "--max-hops=1", "--output=json", $"--output-dir={TestDir}"]));
        Assert.False(cliDoc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Contains(cliDoc.RootElement.GetProperty("omitted_tiers").EnumerateArray(),
            entry => entry.GetProperty("category").GetString() == "second_degree_context"
                     && entry.GetProperty("reason").GetString() == "depth_bounded");
    }

    [Fact]
    public async Task Capsule_SecondDegreeAtTwoHopsWithoutSecondCaller_IsEmptyOrUnresolved()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                           namespace TestProject;
                           public class Chain
                           {
                               public void B() => C();
                               public void C() { }
                           }
                           """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var bId = ResolveSymbolId(snapshot, "global::TestProject.Chain.B");
        var cId = ResolveSymbolId(snapshot, "global::TestProject.Chain.C");
        using var store = OpenStore(DbPath);
        var loss = new BindingIncompletenessRecord("TestProject", "src/TestProject/Chain.cs",
            BindingIncompletenessReason.CompilerError, 1, "0.0.0");

        var observable = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, cId, null, null),
            DefaultOptions(50_000, 2), store, store);
        Assert.Equal(bId, Assert.Single(observable.DirectCallers).SymbolId);
        Assert.Empty(observable.SecondDegreeContext);
        Assert.Equal("empty",
            Assert.Single(observable.OmittedTiers, entry => entry.Category == "second_degree_context").Reason);

        var withLoss = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, cId, null, null),
            DefaultOptions(50_000, 2), new CapsuleBindingReader([loss]), store);
        Assert.Empty(withLoss.SecondDegreeContext);
        Assert.Equal("unresolved",
            Assert.Single(withLoss.OmittedTiers, entry => entry.Category == "second_degree_context").Reason);
    }

    // ── D5 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capsule_GapAnchor_MarksEveryTierUnresolved()
    {
        var (snapshotId, _, _, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            // Anchor.cs line 28 is a comment
            var lookup = new ContextLookup(snapshotId, null, "src/TestProject/Anchor.cs", 28);
            var options = DefaultOptions(5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            Assert.Equal("gap", capsule.Anchor.Kind);
            Assert.Contains("no symbol at", capsule.Anchor.FullyQualifiedName);
            Assert.Empty(capsule.Anchor.Provenance);

            // Every tier must be marked "unresolved"
            foreach (var tierName in ContextAssembler.TierNames)
                Assert.Contains(capsule.OmittedTiers,
                    e => e.Category == tierName && e.Reason == "unresolved");

            Assert.True(capsule.InclusionReasons.ContainsKey("omitted_tiers_unresolved"));
            Assert.Contains("unresolved", capsule.InclusionReasons["omitted_tiers_unresolved"]);

            // Must have a location_gap uncertainty
            Assert.Contains(capsule.Uncertainties, group => group.Kind == "location_gap");
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_GapAnchor_KeepsItsUncertaintyUnderAnyBudget()
    {
        var (snapshotId, _, _, _, _, _) = await IndexFixtureAsync();

        using var store = OpenStore(DbPath);
        try
        {
            // Anchor.cs line 28 is a comment
            var lookup = new ContextLookup(snapshotId, null, "src/TestProject/Anchor.cs", 28);
            var options = DefaultOptions(1, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule);
            var group = Assert.Single(capsule.Uncertainties);
            Assert.Equal("location_gap", group.Kind);
            Assert.Equal(1, group.Count);
            var uncertainty = Assert.Single(group.Items);
            Assert.Equal("location_gap", uncertainty.RelationshipKind);
            Assert.DoesNotContain(capsule.OmittedTiers, e => e.Category == "uncertainties");
            using var doc = JsonDocument.Parse(ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Compact));
            Assert.False(doc.RootElement.TryGetProperty("uncertainties_omitted", out _), "uncertainties_omitted is still present.");
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TierPriority_FollowsD64()
    {
        var (snapshotId, _, usedId, _, _, _) = await IndexFixtureAsync();
        var anchorTypeId = ResolveSymbolId(snapshotId, "global::TestProject.Anchor");

        using var store = OpenStore(DbPath);
        try
        {
            var inspect = ContextAssembler.ResolveAndAssemble(
                store, store, new ContextLookup(snapshotId, usedId, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, 1, 1), store, store);
            Assert.Equal(
                ["contracts", "direct_callees", "direct_callers", "registered_implementations", "relevant_tests", "second_degree_context", "surrounding_source"],
                inspect.OmittedTiers.Take(7).Select(e => e.Category));

            var modify = ContextAssembler.ResolveAndAssemble(
                store, store, new ContextLookup(snapshotId, usedId, null, null),
                new ContextAssemblyOptions(ContextIntent.Modify, 1, 1), store, store);
            Assert.Equal(
                ["contracts", "direct_callers", "registered_implementations", "relevant_tests", "direct_callees", "second_degree_context", "surrounding_source"],
                modify.OmittedTiers.Take(7).Select(e => e.Category));

            var diagnose = ContextAssembler.ResolveAndAssemble(
                store, store, new ContextLookup(snapshotId, usedId, null, null),
                new ContextAssemblyOptions(ContextIntent.Diagnose, 1, 1), store, store);
            Assert.Equal(
                ["direct_callers", "registered_implementations", "contracts", "direct_callees", "relevant_tests", "second_degree_context", "surrounding_source"],
                diagnose.OmittedTiers.Take(7).Select(e => e.Category));

            var typeInspect = ContextAssembler.ResolveAndAssemble(
                store, store, new ContextLookup(snapshotId, anchorTypeId, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, 1, 1), store, store);
            Assert.Equal(
                ["contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source", "second_degree_context", "relevant_tests"],
                typeInspect.OmittedTiers.Take(7).Select(e => e.Category));
        }
        finally
        {
            store.Close();
        }
    }

    // ── D6 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capsule_OmittedTier_FetchCommandReturnsTheOmittedContent()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Pager.cs"] = """
                           namespace TestProject;

                           public class Target { public void Hit() { } }
                           public class CallerA { public void A() => new Target().Hit(); }
                           public class CallerB { public void B() => new Target().Hit(); }
                           public class CallerC { public void C() => new Target().Hit(); }
                           """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var targetId = ResolveSymbolId(snapshotId, "global::TestProject.Target.Hit");
        var expectedIds = PagedCallers
            .Select(name => ResolveSymbolId(snapshotId, $"global::TestProject.{name}"))
            .ToList();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, targetId, null, null);
            var budgetedCapsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, DefaultOptions(1, 1), store, store);

            Assert.Contains(budgetedCapsule.OmittedTiers,
                e => e is { Category: "direct_callers", Reason: "budget_exhausted" });

            Assert.Contains(budgetedCapsule.InclusionReasons,
                kv => kv.Key == "omitted_tiers_budget_exhausted");

            var template = budgetedCapsule.InclusionReasons["omitted_tiers_budget_exhausted"];
            Assert.Contains("omitted tier", template, StringComparison.Ordinal);
            Assert.Contains("this anchor", template, StringComparison.Ordinal);
            Assert.Contains("next_cursor", template, StringComparison.Ordinal);
            Assert.DoesNotContain("--tier=", template, StringComparison.Ordinal);
            Assert.DoesNotContain("--symbol=", template, StringComparison.Ordinal);
            Assert.DoesNotContain("--cursor=", template, StringComparison.Ordinal);
            Assert.DoesNotContain("--content-budget", template, StringComparison.Ordinal);
            Assert.DoesNotContain("--mode=", template, StringComparison.Ordinal);

            var hasNonFetchable = budgetedCapsule.OmittedTiers.Any(e =>
                e.Reason == "budget_exhausted" &&
                !ContextAssembler.TierNames.Contains(e.Category, StringComparer.Ordinal));
            if (hasNonFetchable)
                Assert.Contains("larger content budget", template, StringComparison.Ordinal);
            else
                Assert.DoesNotContain("larger content budget", template, StringComparison.Ordinal);

            var page = ContextAssembler.BuildTierPage(
                store, store, store, snapshotId, SymbolId.Parse(targetId),
                "direct_callers", 1, false,
                0, 100);

            Assert.Equal("direct_callers", page.TierName);
            Assert.Equal(expectedIds.Count, page.TotalItems);
            Assert.Equal(expectedIds, page.Items.Select(i => i.SymbolId));
            Assert.Equal(
                expectedIds.Take(budgetedCapsule.DirectCallers.Count),
                budgetedCapsule.DirectCallers.Select(i => i.SymbolId));

            var summary = await CliModeRunner.RunAsync("context", [
                $"--symbol={targetId}", "--content-budget=1", "--output=summary", $"--output-dir={TestDir}"]);
            Assert.Contains("omitted: direct_callers (budget_exhausted) : fetch with --tier=direct_callers", summary);
        }
        finally
        {
            store.Close();
        }
    }

    // ── R152 B ──────────────────────────────────────────────────────────

    // R152: the CLI tier page is a CLI response, so it prints every key; a key with
    // no value is null. A last page has no next_cursor and must still print it.
    [Fact]
    public async Task Cli_TierPage_LastPage_PrintsNextCursorAsNull()
    {
        var (_, _, usedId, _, _, _) = await IndexFixtureAsync();

        var json = await CliModeRunner.RunAsync("context", [
            $"--symbol={usedId}", "--tier=direct_callers", "--tier-limit=100",
            "--output=json", $"--output-dir={TestDir}"]);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.True(doc.RootElement.TryGetProperty("page", out var pageEnvelope));
            Assert.Equal(JsonValueKind.Null, pageEnvelope.GetProperty("next_cursor").ValueKind);
        }

        var jsonl = await CliModeRunner.RunAsync("context", [
            $"--symbol={usedId}", "--tier=direct_callers", "--tier-limit=100",
            "--output=jsonl", $"--output-dir={TestDir}"]);
        var metaLine = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].TrimEnd('\r');
        using var metaDoc = JsonDocument.Parse(metaLine);
        var meta = metaDoc.RootElement.GetProperty("meta");
        Assert.True(meta.TryGetProperty("page", out var metaPage));
        Assert.Equal(JsonValueKind.Null, metaPage.GetProperty("next_cursor").ValueKind);
    }

    // The shape tests only pin the JSON keys, so this is the one place the CLI cursor is
    // followed to the end: each continuation must resume where the previous page stopped.
    [Fact]
    public async Task Cli_TierPage_Cursor_WalksEveryItemOnce()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Pager.cs"] = """
                           namespace TestProject;

                           public class Target { public void Hit() { } }
                           public class CallerA { public void A() => new Target().Hit(); }
                           public class CallerB { public void B() => new Target().Hit(); }
                           public class CallerC { public void C() => new Target().Hit(); }
                           """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var targetId = ResolveSymbolId(snapshotId, "global::TestProject.Target.Hit");

        var offsets = new List<int>();
        var itemsSeen = new List<string>();
        string? cursor = null;
        do
        {
            var args = new List<string>
            {
                $"--symbol={targetId}", "--tier=direct_callers", "--tier-limit=1",
                "--output=json", $"--output-dir={TestDir}"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");

            using var doc = JsonDocument.Parse(await CliModeRunner.RunAsync("context", args.ToArray()));
            var root = doc.RootElement;
            Assert.Equal(3, root.GetProperty("page").GetProperty("total").GetInt32());
            var pageEnvelope = root.GetProperty("page");
            offsets.Add(pageEnvelope.GetProperty("total").GetInt32() - pageEnvelope.GetProperty("returned").GetInt32() - pageEnvelope.GetProperty("remaining").GetInt32());
            var items = root.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            itemsSeen.Add(items[0].GetProperty("symbol_id").GetString()!);
            cursor = root.GetProperty("page").GetProperty("next_cursor").GetString();
        } while (cursor != null && offsets.Count < 10);

        Assert.Equal([0, 1, 2], offsets);
        Assert.Equal(
            PagedCallers.Select(name => ResolveSymbolId(snapshotId, $"global::TestProject.{name}")),
            itemsSeen);
        Assert.Null(cursor);
    }

    // ── A1 ──────────────────────────────────────────────────────────────

    private const string TestTargetSource = """
                                            namespace TestProject;

                                            public class TestTarget
                                            {
                                                public int Run(int x) => x;
                                            }
                                            """;

    private static string ManyTestMethodsSource()
    {
        var source = new StringBuilder();
        source.AppendLine("using Xunit;");
        source.AppendLine();
        source.AppendLine("public class TestTargetTests");
        source.AppendLine("{");
        for (var i = 0; i < 12; i++)
        {
            source.AppendLine("    [Fact]");
            source.AppendLine(CultureInfo.InvariantCulture, $"    public void Run_{i}() => new TestProject.TestTarget().Run({i});");
        }

        source.AppendLine("}");
        return source.ToString();
    }

    private static string ManyTestClassesSource(int count)
    {
        var source = new StringBuilder();
        source.AppendLine("using Xunit;");
        source.AppendLine();
        source.AppendLine("namespace TestProject.Tests;");
        for (var i = 0; i < count; i++)
        {
            source.AppendLine(CultureInfo.InvariantCulture, $"public class T{i:D2}Tests");
            source.AppendLine("{");
            source.AppendLine("    [Fact]");
            source.AppendLine(CultureInfo.InvariantCulture, $"    public void Run_{i}() => new TestProject.TestTarget().Run({i});");
            source.AppendLine("}");
        }
        return source.ToString();
    }

    private static string ManyReflectionMethodsSource(int count)
    {
        var source = new StringBuilder();
        source.AppendLine("namespace TestProject;");
        source.AppendLine();
        source.AppendLine("public static class ReflectionHost");
        source.AppendLine("{");
        source.AppendLine("    public static void All(string name)");
        source.AppendLine("    {");
        for (var i = 0; i < count; i++)
            source.AppendLine(CultureInfo.InvariantCulture, $"        M{i:D2}(name);");
        source.AppendLine("    }");
        for (var i = 0; i < count; i++)
        {
            source.AppendLine(CultureInfo.InvariantCulture, $"    public static void M{i:D2}(string name) => System.Type.GetType(name);");
        }
        source.AppendLine("}");
        return source.ToString();
    }

    private async Task<(string SnapshotId, string AnchorId)> IndexTestedAnchorAsync()
    {
        CreateProject("TestProject", new Dictionary<string, string> { ["TestTarget.cs"] = TestTargetSource });
        CreateProject("TestProject.Tests",
            new Dictionary<string, string> { ["TestTargetTests.cs"] = ManyTestMethodsSource() },
            projectReferences: ["TestProject"],
            packageReferences: ["xunit@2.9.3"]);
        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.TestTarget.Run");
        return (snapshotId, anchorId);
    }

    [Fact]
    public async Task Capsule_TestedByManyTests_GroupsByClassAndArtifactEstimateMatchesFile()
    {
        var (snapshotId, anchorId) = await IndexTestedAnchorAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, anchorId, null, null);
            var options = new ContextAssemblyOptions(ContextIntent.Inspect, 5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            var suggestion = Assert.Single(capsule.SuggestedVerification);
            Assert.Contains("FullyQualifiedName~TestTargetTests", suggestion.Command);

            var serialized = ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Indented);
            Assert.Equal(serialized.Length / 3, capsule.EstimatedArtifactTokens);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_TestedByManyTests_VerificationIsBudgetGoverned()
    {
        var (snapshotId, anchorId) = await IndexTestedAnchorAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, anchorId, null, null);
            var options = new ContextAssemblyOptions(ContextIntent.Inspect, 1, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.Empty(capsule.SuggestedVerification);
            Assert.Contains(capsule.OmittedTiers,
                entry => entry is { Category: "suggested_verification", Reason: "budget_exhausted" });
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_Verification_NamesTheIndexedProject()
    {
        var (snapshotId, anchorId) = await IndexTestedAnchorAsync();
        File.WriteAllText(Path.Combine(TestDir, "src", "TestProject.Tests", "Aaa.csproj"), "");

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, anchorId, null, null);
            var options = new ContextAssemblyOptions(ContextIntent.Inspect, 5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            var suggestion = Assert.Single(capsule.SuggestedVerification);
            Assert.Contains("\"src/TestProject.Tests/TestProject.Tests.csproj\"", suggestion.Command);
        }
        finally
        {
            store.Close();
        }

        using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE projects SET project_path = NULL WHERE snapshot_id = $snapshot;";
            command.Parameters.AddWithValue("$snapshot", snapshotId);
            Assert.Equal(2, command.ExecuteNonQuery());
        }

        using var pre046Store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, anchorId, null, null);
            var options = new ContextAssemblyOptions(ContextIntent.Inspect, 5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(pre046Store, pre046Store, lookup, options, pre046Store, pre046Store);

            var suggestion = Assert.Single(capsule.SuggestedVerification);
            Assert.Contains("\"Test.slnx\"", suggestion.Command);
        }
        finally
        {
            pre046Store.Close();
        }
    }

    [Fact]
    public async Task Capsule_Verification_FullSuite_NamesTheIndexedSolution()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["TestTarget.cs"] = TestTargetSource,
            ["LocalCaller.cs"] = """
                                 namespace TestProject;

                                 public class LocalCaller
                                 {
                                     public int Go() => new TestTarget().Run(2);
                                 }
                                 """
        });
        CreateProject("TestProject.Tests",
            new Dictionary<string, string> { ["TestTargetTests.cs"] = ManyTestMethodsSource() },
            projectReferences: ["TestProject"],
            packageReferences: ["xunit@2.9.3"]);
        CreateProject("TestProject.Client",
            new Dictionary<string, string>
            {
                ["Client.cs"] = """
                                namespace TestProject.Client;

                                public class Client
                                {
                                    public int Call() => new TestProject.TestTarget().Run(1);
                                }
                                """
            },
            projectReferences: ["TestProject"]);
        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.TestTarget.Run");
        File.WriteAllText(Path.Combine(TestDir, "Aaa.slnx"), "");

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, anchorId, null, null);
            var options = new ContextAssemblyOptions(ContextIntent.Inspect, 5000, 1);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            var fullSuite = Assert.Single(capsule.SuggestedVerification, s => s.TestId == "full-suite");
            Assert.Equal("dotnet test \"Test.slnx\"", fullSuite.Command);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_TestedByNinetyNineSingleTestClasses_EmitsOneProjectSuggestion()
    {
        CreateProject("TestProject", new Dictionary<string, string> { ["TestTarget.cs"] = TestTargetSource });
        CreateProject("TestProject.Tests",
            new Dictionary<string, string> { ["TestTargetTests.cs"] = ManyTestClassesSource(99) },
            projectReferences: ["TestProject"],
            packageReferences: ["xunit@2.9.3"]);
        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.TestTarget.Run");

        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, anchorId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 30_000, 1), store, store);

        var suggestion = Assert.Single(capsule.SuggestedVerification);
        Assert.Equal("project/src/TestProject.Tests/TestProject.Tests.csproj", suggestion.TestId);
        Assert.Contains("src/TestProject.Tests/TestProject.Tests.csproj", suggestion.TestName);
        Assert.Contains("99 tests", suggestion.Description);
        Assert.Equal("dotnet test \"src/TestProject.Tests/TestProject.Tests.csproj\"", suggestion.Command);
    }

    [Fact]
    public async Task Capsule_SixtyFiveReflectionWarnings_AreBoundedInsideTheReserveWithOmittedCount()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["ReflectionHost.cs"] = ManyReflectionMethodsSource(65)
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.ReflectionHost.All");

        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, anchorId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 10_000, 1), new CapsuleBindingReader([]), store);

        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(nameof(EdgeKind.ReflectionTargetUnknown), group.Kind);
        Assert.Equal(65, group.Count);
        var warnings = group.Items;
        Assert.True(warnings.Count >= 1 && warnings.Count < 65,
            $"Expected a bounded prefix of the 65 warnings, got {warnings.Count} shown.");
        var expectedIds = Enumerable.Range(0, 65)
            .Select(i => ResolveSymbolId(snapshotId, $"global::TestProject.ReflectionHost.M{i:D2}"))
            .ToList();
        Assert.Equal(expectedIds.Take(warnings.Count),
            warnings.Select(entry => entry.SymbolIds[0]));
        using var doc = JsonDocument.Parse(ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Compact));
        Assert.False(doc.RootElement.TryGetProperty("uncertainties_omitted", out _), "uncertainties_omitted is still present.");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "uncertainties", Reason: "budget_exhausted" });
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "uncertainties");
        Assert.Contains("larger content budget",
            capsule.InclusionReasons["omitted_tiers_budget_exhausted"], StringComparison.Ordinal);
        Assert.True(capsule.EstimatedTokens <= 10_000,
            $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded the budget.");
    }

    [Fact]
    public void Measure_CountsUncertaintyGroupsAndEmptyContainers()
    {
        const string groupJson = """{"kind":"k","count":1,"items":[{"symbol_ids":["T:A"],"relationship_kind":"k","description":"d"}]}""";
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), string.Empty))
        {
            Topology = null
        };
        capsule.Uncertainties.Add(new UncertaintyGroup("k", 1, [new UncertaintyEntry(["T:A"], "k", "d")]));

        var expectedChars = 24 + 2 + groupJson.Length;
        Assert.Equal(expectedChars / 3, CapsuleBudgetEnforcer.Measure(capsule));
    }

    private static UncertaintyEntry WarningEntry(string description, string id = "A") =>
        new([id], "k", description);

    private static IEnumerable<UncertaintyEntry> AllUncertainties(ContextCapsule capsule) =>
        capsule.Uncertainties.SelectMany(static group => group.Items);

    private static VerificationSuggestion VerificationEntry() => new("T", "T", string.Empty, "c", "r");

    private static ContextCapsule ReserveCapsule(UncertaintyEntry[] warnings, VerificationSuggestion[] verification)
    {
        var capsule = new ContextCapsule(
            new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), string.Empty));
        foreach (var group in warnings.GroupBy(static entry => entry.RelationshipKind, StringComparer.Ordinal))
            capsule.Uncertainties.Add(new UncertaintyGroup(group.Key, group.Count(), group.ToList()));
        capsule.SuggestedVerification.AddRange(verification);
        return capsule;
    }

    [Fact]
    public void BoundReserveLists_OddReserve_ExactFitWarningsKeepWholeEntries()
    {
        const string firstJson = """{"symbol_ids":["A"],"relationship_kind":"k","description":"12"}""";
        const string secondJson = """{"symbol_ids":["A"],"relationship_kind":"k","description":""}""";
        const string verificationJson = """{"test_id":"T","test_name":"T","description":"","command":"c","reason":"r"}""";
        Assert.Equal(63, firstJson.Length);
        Assert.Equal(61, secondJson.Length);
        Assert.Equal(75, verificationJson.Length);

        var capsule = ReserveCapsule(
            [WarningEntry("12"), WarningEntry(string.Empty)],
            [VerificationEntry(), VerificationEntry()]);
        CapsuleBudgetEnforcer.BoundReserveLists(capsule, 83);

        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(2, group.Count);
        Assert.Equal(2, group.Items.Count);
        Assert.Single(capsule.SuggestedVerification);
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "uncertainties");
        Assert.Single(capsule.OmittedTiers,
            entry => entry is { Category: "suggested_verification", Reason: "budget_exhausted" });
    }

    [Fact]
    public void BoundReserveLists_UnusedSpaceGoesToWarningsBeforeVerification()
    {
        const string verificationJson = """{"test_id":"T","test_name":"T","description":"0123456789","command":"c","reason":"r"}""";
        Assert.Equal(85, verificationJson.Length);

        var capsule = ReserveCapsule(
            [WarningEntry(string.Empty), WarningEntry(string.Empty), WarningEntry(string.Empty)],
            [new VerificationSuggestion("T", "T", "0123456789", "c", "r")]);
        CapsuleBudgetEnforcer.BoundReserveLists(capsule, 50);

        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(3, group.Count);
        Assert.Single(group.Items);
        Assert.Empty(capsule.SuggestedVerification);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "uncertainties", Reason: "budget_exhausted" });
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "suggested_verification", Reason: "budget_exhausted" });
    }

    [Fact]
    public void BoundReserveLists_UnusedSpaceReachesVerificationAfterWarnings()
    {
        const string verificationJson = """{"test_id":"T","test_name":"T","description":"","reason":"r"}""";
        Assert.Equal(61, verificationJson.Length);

        var capsule = ReserveCapsule([],
            [
                new VerificationSuggestion("T", "T", string.Empty, null, "r"),
                new VerificationSuggestion("T", "T", string.Empty, null, "r"),
                new VerificationSuggestion("T", "T", string.Empty, null, "r")
            ]);
        CapsuleBudgetEnforcer.BoundReserveLists(capsule, 50);

        Assert.Empty(capsule.Uncertainties);
        Assert.Equal(2, capsule.SuggestedVerification.Count);
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "uncertainties");
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "suggested_verification");
    }

    [Fact]
    public void BoundReserveLists_OversizedFirstEntriesKeepNothing()
    {
        var capsule = ReserveCapsule(
            [WarningEntry(string.Empty), WarningEntry(string.Empty)],
            [VerificationEntry()]);
        CapsuleBudgetEnforcer.BoundReserveLists(capsule, 10);

        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(2, group.Count);
        Assert.Empty(group.Items);
        Assert.Empty(capsule.SuggestedVerification);
        Assert.True(capsule.Truncated);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "uncertainties", Reason: "budget_exhausted" });
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "suggested_verification", Reason: "budget_exhausted" });
    }

    [Fact]
    public void BoundReserveLists_EscapedCharactersCountAtSerializedLength()
    {
        const string escapedJson = """{"symbol_ids":["A"],"relationship_kind":"k","description":"a\"b\\c"}""";
        const string plainJson = """{"symbol_ids":[],"relationship_kind":"k","description":""}""";
        Assert.Equal(68, escapedJson.Length);
        Assert.Equal(58, plainJson.Length);

        var capsule = ReserveCapsule(
            [WarningEntry("a\"b\\c"), new UncertaintyEntry([], "k", string.Empty)],
            [VerificationEntry()]);
        CapsuleBudgetEnforcer.BoundReserveLists(capsule, 67);

        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(2, group.Count);
        var kept = Assert.Single(group.Items);
        Assert.Equal("a\"b\\c", kept.Description);
    }

    [Fact]
    public void BoundReserveLists_ZeroReserveRetainsMandatoryLocationGap()
    {
        var sole = ReserveCapsule(
            [new UncertaintyEntry(["A"], "location_gap", "missing")], []);
        CapsuleBudgetEnforcer.BoundReserveLists(sole, 0);
        var soleGroup = Assert.Single(sole.Uncertainties);
        Assert.Equal("location_gap", soleGroup.Kind);
        Assert.Equal(1, soleGroup.Count);
        Assert.Single(soleGroup.Items);
        Assert.Empty(sole.OmittedTiers);
        Assert.False(sole.Truncated);

        var capsule = ReserveCapsule(
            [new UncertaintyEntry(["A"], "location_gap", "missing"), WarningEntry(string.Empty)],
            [VerificationEntry()]);
        CapsuleBudgetEnforcer.BoundReserveLists(capsule, 0);
        Assert.Equal(["location_gap", "k"], capsule.Uncertainties.Select(group => group.Kind));
        Assert.Single(capsule.Uncertainties[0].Items);
        Assert.Equal(1, capsule.Uncertainties[1].Count);
        Assert.Empty(capsule.Uncertainties[1].Items);
        Assert.Empty(capsule.SuggestedVerification);
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "uncertainties");
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "suggested_verification");
    }

    [Fact]
    public void Measure_CountsUncertaintyGroupCountDigits()
    {
        const string group9Json = """{"kind":"k","count":9,"items":[{"symbol_ids":["T:A"],"relationship_kind":"k","description":"dxx"}]}""";
        const string group65Json = """{"kind":"k","count":65,"items":[{"symbol_ids":["T:A"],"relationship_kind":"k","description":"dxx"}]}""";
        Assert.Equal(99, group9Json.Length);
        Assert.Equal(100, group65Json.Length);

        ContextCapsule CapsuleWithCount(int count)
        {
            var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), string.Empty))
            {
                Topology = null
            };
            capsule.Uncertainties.Add(new UncertaintyGroup("k", count, [new UncertaintyEntry(["T:A"], "k", "dxx")]));
            return capsule;
        }

        Assert.Equal((24 + 2 + group9Json.Length) / 3, CapsuleBudgetEnforcer.Measure(CapsuleWithCount(9)));
        Assert.Equal((24 + 2 + group65Json.Length) / 3, CapsuleBudgetEnforcer.Measure(CapsuleWithCount(65)));
    }

    // ── Step 4: witness-path capsule paths and topology (output schema 5) ──

    /// <summary>
    ///     CONTRACT test for the capsule's witness-path topology (Step 4).
    ///     The fixture is 6 layers of 12 static methods; every method calls all
    ///     12 methods of the layer above, and the top layer calls Root. At
    ///     MaxHops = 5 the incoming direction reaches 5 x 12 = 60 synthetic
    ///     symbols, while the old per-path enumerator
    ///     had about 12^5 ≈ 249k terminal paths.
    ///     Assembly must complete, and topology must report the reached-symbol
    ///     and witness-leaf counts, not enumerated path counts.
    /// </summary>
    [Fact]
    public async Task Capsule_LayeredGraph_TopologyCountsWitnessReach()
    {
        CreateProject("Layered", new Dictionary<string, string> { ["Graph.cs"] = LayeredGraphSource() });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::Layered.Graph.Root");

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, anchorId, null, null);
            // Generous budget: the topology counts are taken before the budget
            // trim, so the assertions must not depend on trim behavior.
            var options = new ContextAssemblyOptions(ContextIntent.Inspect, 500_000, 5);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);

            Assert.NotNull(capsule.Topology);
            var topology = capsule.Topology!.Current;
            Assert.Equal(60, topology.IncomingSymbolCount);
            // One parent in each of the first four layers has children.
            // The other 11 nodes in each layer and all 12 nodes at depth five are leaves.
            Assert.Equal(56, topology.IncomingWitnessPathCount);
            Assert.True(topology.IncomingWitnessPathCount <= topology.IncomingSymbolCount);
            Assert.Equal(170, topology.TotalHopCount);

            var leafPaths = capsule.IncomingPaths;
            Assert.Equal(12, leafPaths.Count(path => path.TotalSteps == 5));
            Assert.Equal(170, leafPaths.Sum(path => path.TotalSteps));
            Assert.DoesNotContain(leafPaths.SelectMany(path => path.Hops),
                hop => hop.EdgeKind is nameof(EdgeKind.Declares) or nameof(EdgeKind.Contains) or nameof(EdgeKind.TestedBy));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_ImplementedInterfaceMember_IsAContract()
    {
        CreateProject("Contracts", new Dictionary<string, string>
        {
            ["Contracts.cs"] = """
                               namespace Contracts;
                               public interface I { void Run(); }
                               public interface IPossible { void Run(); }
                               public class Base { public virtual void Run() { } }
                               public class Impl : Base, I { public override void Run() { } }
                               public class Inherited : Impl { }
                               public class Explicit : I { void I.Run() { } }
                               """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::Contracts.{name}");
        var contract = Id("I.Run");
        var possible = Id("IPossible.Run");
        var implementation = Id("Impl.Run");
        store.SaveEdges(snapshot, [new EdgeRecord
        {
            SourceSymbolId = possible, TargetSymbolId = implementation, Kind = nameof(EdgeKind.MayDispatchTo),
            Provenance = Provenance.Possible, ExtractorVersion = VersionConstants.ExtractorVersion
        }]);
        var explicitId = SymbolId.Compose("M:Contracts.Explicit.Contracts#I#Run", SymbolId.Parse(contract).AssemblyIdentity);

        foreach (var id in new[] { implementation, explicitId, Id("Impl"), Id("Explicit") })
        {
            var capsule = Capsule(id);
            var fact = Assert.Single(capsule.Contracts, item => item.SymbolId == contract);
            Assert.Equal(nameof(EdgeKind.MayDispatchTo), fact.EdgeKind);
            Assert.Equal(Provenance.CompilerProved, fact.Provenance);
            Assert.DoesNotContain(capsule.RegisteredImplementations, item => item.SymbolId == contract);
            Assert.DoesNotContain(capsule.Contracts, item => item.SymbolId == possible);
        }

        var overrideCapsule = Capsule(implementation);
        Assert.Contains(overrideCapsule.Contracts, item => item.SymbolId == Id("Base.Run") && item.EdgeKind == "Overrides");
        Assert.Contains(overrideCapsule.RegisteredImplementations, item => item.SymbolId == possible);
        Assert.DoesNotContain(Capsule(Id("Inherited")).Contracts, item => item.SymbolId == contract);

        ContextCapsule Capsule(string id) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, id, null, null), DefaultOptions(50_000, 2), store, store);
    }

    private static string LayeredGraphSource()
    {
        var source = new StringBuilder();
        source.AppendLine("namespace Layered;");
        source.AppendLine();
        source.AppendLine("public static class Graph");
        source.AppendLine("{");
        source.AppendLine("    public static void Root() { }");
        for (var level = 5; level >= 0; level--)
        {
            for (var node = 0; node < 12; node++)
            {
                if (level == 5)
                {
                    source.AppendLine(CultureInfo.InvariantCulture, $"    public static void L{level}_{node}() => Root();");
                    continue;
                }

                source.AppendLine(CultureInfo.InvariantCulture, $"    public static void L{level}_{node}()");
                source.AppendLine("    {");
                for (var callee = 0; callee < 12; callee++)
                    source.AppendLine(CultureInfo.InvariantCulture, $"        L{level + 1}_{callee}();");
                source.AppendLine("    }");
            }
        }

        source.AppendLine("}");
        return source.ToString();
    }

    [Fact]
    public void PathBound_KeepsTheFirstWholePaths()
    {
        static ImpactPath MakePath(string leafId) => new([
            new ImpactHop("U", "T", "Calls", Provenance.CompilerProved),
            new ImpactHop("V", "U", "Calls", Provenance.CompilerProved),
            new ImpactHop("W", "V", "Calls", Provenance.CompilerProved),
            new ImpactHop(leafId, "W", "Calls", Provenance.CompilerProved)
        ]);

        static ContextCapsule MakeCapsule(IEnumerable<ImpactPath> paths)
        {
            var capsule = new ContextCapsule(new CapsuleAnchor("T", "T", nameof(IndexedSymbolKind.Method), string.Empty));
            capsule.IncomingPaths.AddRange(paths);
            return capsule;
        }

        var leaves = Enumerable.Range(1, 5).Select(i => $"L{i}").ToList();
        var capsule = MakeCapsule(leaves.Select(MakePath));
        var postChars = IndependentChars(capsule)
            - (SectionChars(capsule.IncomingPaths) - SectionChars(capsule.IncomingPaths.Take(3).ToList()))
            + HintChars(capsule, ShortenedHintText);
        var budget = (int)(postChars / 3);

        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(3, capsule.IncomingPaths.Count);
        for (var i = 0; i < 3; i++)
        {
            var expected = MakePath(leaves[i]);
            var actual = capsule.IncomingPaths[i];
            Assert.Equal(4, actual.TotalSteps);
            Assert.Equal(4, actual.Hops.Count);
            Assert.Equal(
                expected.Hops.Select(h => (h.SourceSymbolId, h.TargetSymbolId, h.EdgeKind)),
                actual.Hops.Select(h => (h.SourceSymbolId, h.TargetSymbolId, h.EdgeKind)));
        }

        Assert.Equal(3, capsule.IncomingPaths.Select(p => p.Hops[^1].SourceSymbolId).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(capsule.OmittedTiers, e => e is { Category: "incoming_paths", Reason: "summarized" });
        Assert.Equal(ShortenedHintText, capsule.InclusionReasons["omitted_tiers_budget_exhausted"]);
        Assert.True(capsule.EstimatedTokens <= budget,
            $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void SourceBound_KeepsBudgetExhaustedOnAPrefixTier()
    {
        // The tier budgeter kept a prefix of direct_callers and recorded the dropped rest as
        // budget_exhausted. The kept item is longer than the 800-character item cap, so the
        // enforcer bounds its source. The record must still say that callers are missing.
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public void A() {}"));
        var longSource = "public void Caller()\n{\n" + new string('x', 2000) + "\n}";
        ContextAssembler.AddTierToCapsule(capsule, "direct_callers",
            [new CapsuleItem("M:Caller", nameof(IndexedSymbolKind.Method), "Caller", Provenance.CompilerProved, "Calls", longSource)]);
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("direct_callers");
        capsule.OmittedTiers.Add(new TruncationEntry("direct_callers", "budget_exhausted"));

        CapsuleBudgetEnforcer.Enforce(capsule, 600, ContextAssembler.TierNames);

        var kept = Assert.Single(capsule.DirectCallers);
        Assert.True(kept.Source!.Length < longSource.Length);
        var record = Assert.Single(capsule.OmittedTiers, e => e.Category == "direct_callers");
        Assert.Equal("budget_exhausted", record.Reason);
    }

    [Fact]
    public void SourceBound_NeverLengthensAnItemSourcePastTheCap()
    {
        // The item cap is 800 characters and includes the truncation marker. An 810-character
        // source is bounded to exactly 800 characters, not cut to 800 and then lengthened by the
        // marker. The 2000-character item gives the bound enough savings to fit the budget.
        const int cap = 800;
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public void A() {}"));
        var longSource = "public void Long()\n{\n" + new string('x', 2000) + "\n}";
        var nearCapSource = "public void Near()\n{\n" + new string('y', 810 - 23) + "\n}";
        Assert.Equal(810, nearCapSource.Length);
        ContextAssembler.AddTierToCapsule(capsule, "direct_callers",
        [
            new CapsuleItem("M:Long", nameof(IndexedSymbolKind.Method), "Long", Provenance.CompilerProved, "Calls", longSource),
            new CapsuleItem("M:Near", nameof(IndexedSymbolKind.Method), "Near", Provenance.CompilerProved, "Calls", nearCapSource)
        ]);

        var postChars = IndependentChars(capsule) - (810 - cap) - (longSource.Length - cap)
            + HintChars(capsule, FetchHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        var near = Assert.Single(capsule.DirectCallers, item => item.SymbolId == "M:Near");
        Assert.Equal(cap, near.Source!.Length);
        Assert.Equal(cap, capsule.DirectCallers.Single(item => item.SymbolId == "M:Long").Source!.Length);
        Assert.EndsWith("source truncated by token budget …", near.Source, StringComparison.Ordinal);
        Assert.StartsWith(nearCapSource[..700], near.Source, StringComparison.Ordinal);
    }

    private static CapsuleItem BudgeterItem(string id, string? source) =>
        new(id, nameof(IndexedSymbolKind.Method), id, Provenance.CompilerProved, "Calls", source);

    private const string FetchHintText =
        "Fetch an omitted tier for this anchor on its own, unbudgeted, and follow next_cursor for further pages.";
    private const string DroppedHintText =
        "Sections not served by a tier fetch were dropped to fit the budget; request a larger content budget to retain them.";
    private const string ShortenedHintText =
        "Some sections not served by a tier fetch were shortened to fit the budget; request a larger content budget to retain them in full.";

    private static long SectionChars<T>(T value) =>
        JsonSerializer.Serialize(value, Shared.LurpJsonOptions.CompactIgnoreNull).Length;

    private static long IndependentChars(ContextCapsule capsule)
    {
        long chars = capsule.Anchor.Source.Length;
        foreach (var item in ContextAssembler.EnumerateTierItems(capsule))
            chars += string.IsNullOrEmpty(item.Source) ? 160 : item.Source.Length;
        chars += SectionChars(capsule.AffectedPublicSurfaces);
        chars += SectionChars(capsule.IncomingPaths);
        chars += SectionChars(capsule.OutgoingPaths);
        chars += SectionChars(capsule.SemanticCauses);
        chars += SectionChars(capsule.Constraints);
        chars += SectionChars(capsule.InclusionReasons);
        chars += SectionChars(capsule.LikelyChangeSites);
        chars += SectionChars<CapsuleTopology?>(capsule.Topology);
        chars += SectionChars<SnapshotCompleteness?>(capsule.Completeness);
        chars += SectionChars(capsule.SuggestedVerification);
        chars += SectionChars(capsule.Uncertainties);
        return chars;
    }

    private static long HintChars(ContextCapsule capsule, string hintText)
    {
        var after = new Dictionary<string, string>(capsule.InclusionReasons, StringComparer.Ordinal)
        {
            ["omitted_tiers_budget_exhausted"] = hintText
        };
        return SectionChars(after) - SectionChars(capsule.InclusionReasons);
    }

    private static long FinalDictChars(ContextCapsule capsule, Dictionary<string, string> finalReasons) =>
        SectionChars(finalReasons) - SectionChars(capsule.InclusionReasons);

    [Fact]
    public void ContentMeasure_Charges160CharsForEachSourceLessItem()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), string.Empty))
        {
            Topology = null,
            Completeness = null
        };
        capsule.DirectCallers.Add(BudgeterItem("M:Null", null));
        capsule.DirectCallers.Add(BudgeterItem("M:Empty", string.Empty));
        capsule.DirectCallers.Add(BudgeterItem("M:NullAgain", null));

        Assert.Equal(168, CapsuleBudgetEnforcer.Measure(capsule));
    }

    [Fact]
    public void ContentMeasure_AnchorBoundary_Allows3BPlus2Chars()
    {
        static ContextCapsule CapsuleWithAnchorChars(int chars) =>
            new(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), new string('a', chars)))
            {
                Topology = null,
                Completeness = null
            };

        Assert.Equal(100, CapsuleBudgetEnforcer.Measure(CapsuleWithAnchorChars(275)));
        Assert.Equal(100, CapsuleBudgetEnforcer.Measure(CapsuleWithAnchorChars(276)));
        Assert.Equal(101, CapsuleBudgetEnforcer.Measure(CapsuleWithAnchorChars(277)));
    }

    [Fact]
    public void TierBudgeter_SumsItemCharsBeforeDividingByThree()
    {
        static int AppliedTotal(params CapsuleItem[] items)
        {
            var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), string.Empty));
            return ContextBudgeter.Apply(capsule, ItemContext(items), [new FixedTierBuilder("direct_callers", items)], 1000, 0,
                new BindingObservation(false, false, false, false));
        }

        Assert.Equal(53, AppliedTotal(BudgeterItem("M:Null", null)));
        Assert.Equal(160, AppliedTotal(BudgeterItem("M:Null", null), BudgeterItem("M:Empty", string.Empty), BudgeterItem("M:NullAgain", null)));
        Assert.Equal(1, AppliedTotal(BudgeterItem("M:First", "ab"), BudgeterItem("M:Second", "cd")));
    }

    [Fact]
    public void TierBudgeter_BudgetBAdmits3BPlus2ItemChars()
    {
        static (ContextCapsule Capsule, int Total) ApplyItems(int budget, int anchorChars, params CapsuleItem[] items)
        {
            var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), string.Empty));
            var total = ContextBudgeter.Apply(capsule, ItemContext(items), [new FixedTierBuilder("direct_callers", items)], budget, anchorChars,
                new BindingObservation(false, false, false, false));
            return (capsule, total);
        }

        var fits = ApplyItems(53, 0, BudgeterItem("M:First", new string('a', 80)), BudgeterItem("M:Second", new string('b', 81)));
        Assert.Equal(2, fits.Capsule.DirectCallers.Count);
        Assert.Equal(53, fits.Total);

        var over = ApplyItems(53, 0, BudgeterItem("M:First", new string('a', 80)), BudgeterItem("M:Second", new string('b', 82)));
        Assert.Single(over.Capsule.DirectCallers);
        Assert.Equal(26, over.Total);

        var anchoredFits = ApplyItems(53, 100, BudgeterItem("M:Only", new string('a', 61)));
        Assert.Single(anchoredFits.Capsule.DirectCallers);
        Assert.Equal(53, anchoredFits.Total);

        var anchoredOver = ApplyItems(53, 100, BudgeterItem("M:Only", new string('a', 62)));
        Assert.Empty(anchoredOver.Capsule.DirectCallers);
        Assert.Equal(33, anchoredOver.Total);
    }

    [Fact]
    public void SourceBound_TierItemCut_KeepsSurrogatePairWholeInside800Chars()
    {
        var source = new string('x', 759) + "\U0001F600" + new string('y', 2000);
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public void A() {}"))
        {
            Topology = null,
            Completeness = null
        };
        ContextAssembler.AddTierToCapsule(capsule, "direct_callers",
            [BudgeterItem("M:Long", source)]);

        CapsuleBudgetEnforcer.Enforce(capsule, 400, ContextAssembler.TierNames);

        var kept = Assert.Single(capsule.DirectCallers);
        Assert.Equal(799, kept.Source!.Length);
        Assert.EndsWith("source truncated by token budget …", kept.Source, StringComparison.Ordinal);
        _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(kept.Source);
    }

    [Fact]
    public void AnchorBound_MarkerCase_KeepsSurrogatePairWhole()
    {
        var source = "aaa" + "\U0001F600" + new string('x', 1000);
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), source))
        {
            Topology = null,
            Completeness = null
        };
        capsule.InclusionReasons["omitted_tiers_budget_exhausted"] = ShortenedHintText;
        var otherChars = IndependentChars(capsule) - capsule.Anchor.Source.Length;
        capsule.InclusionReasons.Remove("omitted_tiers_budget_exhausted");
        const int budget = 100;
        var allowed = (int)(3L * budget + 2 - otherChars);

        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(allowed, capsule.Anchor.Source.Length);
        Assert.StartsWith("aaa\U0001F600", capsule.Anchor.Source, StringComparison.Ordinal);
        Assert.EndsWith("\n// … source truncated by token budget …", capsule.Anchor.Source, StringComparison.Ordinal);
        _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(capsule.Anchor.Source);
    }

    [Fact]
    public void AnchorBound_JustShortOfMarker_KeepsSurrogatePairWhole()
    {
        var source = new string('a', 35) + "\U0001F600" + "b" + new string('x', 1000);
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), source))
        {
            Topology = null,
            Completeness = null
        };
        capsule.InclusionReasons["omitted_tiers_budget_exhausted"] = ShortenedHintText;
        var otherChars = IndependentChars(capsule) - capsule.Anchor.Source.Length;
        capsule.InclusionReasons.Remove("omitted_tiers_budget_exhausted");
        var budget = (int)((otherChars + 37 - 2) / 3);
        var allowed = (int)(3L * budget + 2 - otherChars);

        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        var expected = allowed >= 38
            ? new string('a', 35) + "\U0001F600" + "b"
            : allowed >= 37
                ? new string('a', 35) + "\U0001F600"
                : new string('a', 35);
        Assert.Equal(expected, capsule.Anchor.Source);
        _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(capsule.Anchor.Source);
    }

    [Fact]
    public void CapsuleCutPrefix_At39Chars_KeepsSurrogatePairWhole()
    {
        var text = new string('a', 38) + "\U0001F600" + "tail";
        Assert.Equal(new string('a', 38), PageByteCap.Prefix(text, 39));
        Assert.Equal(new string('a', 38) + "\U0001F600", PageByteCap.Prefix(text, 40));
    }

    [Fact]
    public void ArtifactEstimate_MatchesWholeSerialization_InBothFormats()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "ab"))
        {
            Topology = null,
            Completeness = null
        };
        capsule.DirectCallers.Add(BudgeterItem("M:B", "cd"));

        CapsuleBudgetEnforcer.StampArtifactEstimate(capsule, CapsuleDeliveryFormat.Indented);
        Assert.Equal(ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Indented).Length / 3,
            capsule.EstimatedArtifactTokens);

        CapsuleBudgetEnforcer.StampArtifactEstimate(capsule, CapsuleDeliveryFormat.Compact);
        Assert.Equal(ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Compact).Length / 3,
            capsule.EstimatedArtifactTokens);
    }

    [Fact]
    public void TrimOrder_FollowsD64()
    {
        static CapsuleItem MakeItem(string id) => new(id, nameof(IndexedSymbolKind.Method), id, Provenance.CompilerProved, "Calls", "public void M() {}");

        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), "public class A {}"))
        {
            Completeness = new SnapshotCompleteness().WithBindingIncompleteness(
                [new BindingIncompletenessRecord("Proj", "a.cs", "compiler_error", 1, "1.12.0")],
                includeDetail: true),
            Topology = new CapsuleTopology(new CapsuleTopologyReference("see incoming", "see outgoing", 1, 1, 1, 1, 2))
        };
        foreach (var tierName in ContextAssembler.TierNames)
            ContextAssembler.AddTierToCapsule(capsule, tierName, [MakeItem($"M:{tierName}")]);

        capsule.InclusionReasons["contracts"] = "r1";
        capsule.InclusionReasons["direct_callers"] = "r2";
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(MakeItem("M:Surface"), "contracts"));
        capsule.LikelyChangeSites.Add(new LikelyChangeSite("a.cs", 0, "anchor", "T:A"));
        capsule.Constraints.Add(new CapsuleConstraint("c", "annotation"));
        capsule.SemanticCauses.Add(new SemanticCauseJson("s1", "s2", "signature_changed", "T:A", null));
        capsule.IncomingPaths.Add(new ImpactPath([new ImpactHop("B", "T:A", "Calls", Provenance.CompilerProved)]));
        capsule.OutgoingPaths.Add(new ImpactPath([new ImpactHop("T:A", "C", "Calls", Provenance.CompilerProved)]));
        capsule.SuggestedVerification.Add(new VerificationSuggestion("T:Test", "Test", "run", "dotnet test"));
        capsule.Uncertainties.Add(new UncertaintyGroup("location_gap", 1, [new UncertaintyEntry(["T:A"], "location_gap", "keep me")]));

        CapsuleBudgetEnforcer.Enforce(capsule, 0, ContextAssembler.TierNames);

        Assert.Equal(
            [
                "inclusion_reasons",
                "affected_public_surfaces",
                "likely_change_sites",
                "completeness",
                "constraints",
                "topology",
                "semantic_causes",
                "outgoing_paths",
                "incoming_paths",
                "suggested_verification",
                "surrounding_source",
                "second_degree_context",
                "relevant_tests",
                "registered_implementations",
                "direct_callers",
                "direct_callees",
                "contracts",
                "anchor"
            ],
            capsule.OmittedTiers.Select(e => e.Category));
        Assert.Single(capsule.Uncertainties);
    }

    [Fact]
    public void Enforce_IncomingPathBoundAloneFits_LeavesOutgoingPathsAndCausesUntouched()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        for (var i = 0; i < 5; i++)
        {
            capsule.IncomingPaths.Add(new ImpactPath([new ImpactHop($"M:TestProject.IncomingCallerNumber{i}.CallAnchor", "T:A", "Calls", Provenance.CompilerProved)]));
            capsule.OutgoingPaths.Add(new ImpactPath([new ImpactHop("T:A", $"M:TestProject.OutgoingCalleeNumber{i}.Run", "Calls", Provenance.CompilerProved)]));
        }

        for (var i = 0; i < 15; i++)
            capsule.SemanticCauses.Add(new SemanticCauseJson("from-snapshot", "to-snapshot", "signature_changed", "T:A", null));

        capsule.Constraints.Add(new CapsuleConstraint("anchor constraint", "annotation", "constraint", "T:A"));
        capsule.Constraints.Add(new CapsuleConstraint("path only constraint", "annotation", "constraint", "M:TestProject.IncomingCallerNumber4.CallAnchor"));
        var annotations = new CapsuleAnnotationScope([], false,
            [new AnnotationRecord("M:TestProject.IncomingCallerNumber4.CallAnchor", "constraint", "path only constraint")]);

        var postChars = IndependentChars(capsule)
            - (SectionChars(capsule.IncomingPaths) - SectionChars(capsule.IncomingPaths.Take(3).ToList()))
            - (SectionChars(capsule.Constraints)
                - SectionChars(capsule.Constraints.Where(static c => c.SymbolId == "T:A").ToList()))
            + HintChars(capsule, ShortenedHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames, annotations);

        Assert.Equal(3, capsule.IncomingPaths.Count);
        Assert.Equal(5, capsule.OutgoingPaths.Count);
        Assert.Equal(15, capsule.SemanticCauses.Count);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "incoming_paths", Reason: "summarized" });
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "outgoing_paths");
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "semantic_causes");
        Assert.Contains(capsule.Constraints, constraint => constraint.SymbolId == "T:A");
        Assert.DoesNotContain(capsule.Constraints, constraint => constraint.SymbolId == "M:TestProject.IncomingCallerNumber4.CallAnchor");
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_OneTailSourceCapFits_LeavesEarlierItemsAndHigherPriorityTiersUntouched()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        capsule.Contracts.Add(BudgeterItem("M:Contract", new string('c', 2000)));
        capsule.DirectCallers.Add(BudgeterItem("M:Head", new string('a', 1500)));
        capsule.DirectCallers.Add(BudgeterItem("M:Tail", new string('b', 2000)));

        var postChars = IndependentChars(capsule) - (2000 - 800) + HintChars(capsule, FetchHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(2000, capsule.Contracts[0].Source!.Length);
        Assert.Equal(1500, capsule.DirectCallers[0].Source!.Length);
        Assert.Equal(800, capsule.DirectCallers[1].Source!.Length);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "direct_callers", Reason: "summarized" });
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "contracts");
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_VerificationTrimsFromTheEnd_WhenOneTailEntrySuffices()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        capsule.InclusionReasons["contracts"] = "reason";
        for (var i = 0; i < 3; i++)
            capsule.SuggestedVerification.Add(new VerificationSuggestion($"T:V{i}", $"T:V{i}", new string('v', 200), "c"));
        capsule.Uncertainties.Add(new UncertaintyGroup("k", 3,
            [.. Enumerable.Range(0, 3).Select(i => WarningEntry(new string('w', 200), $"W{i}"))]));

        var postChars = IndependentChars(capsule)
            - (SectionChars(capsule.SuggestedVerification) - SectionChars(capsule.SuggestedVerification.Take(2).ToList()))
            + HintChars(capsule, DroppedHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(["T:V0", "T:V1"], capsule.SuggestedVerification.Select(entry => entry.TestId));
        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(3, group.Count);
        Assert.Equal(3, group.Items.Count);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "suggested_verification", Reason: "budget_exhausted" });
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_DiscretionaryWarningsTrimFromTheEnd_MandatoryLocationGapStays()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        capsule.InclusionReasons["contracts"] = "reason";
        capsule.Uncertainties.Add(new UncertaintyGroup("location_gap", 1,
            [new UncertaintyEntry(["T:A"], "location_gap", "missing anchor")]));
        var w1 = WarningEntry(new string('w', 200), "W1");
        capsule.Uncertainties.Add(new UncertaintyGroup("k", 2, [w1, WarningEntry(new string('w', 200), "W2")]));

        var keptGroups = new List<UncertaintyGroup>
        {
            new("location_gap", 1, [new UncertaintyEntry(["T:A"], "location_gap", "missing anchor")]),
            new("k", 2, [w1])
        };
        var postChars = IndependentChars(capsule)
            - (SectionChars(capsule.Uncertainties) - SectionChars(keptGroups))
            + HintChars(capsule, DroppedHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(["location_gap", "k"], capsule.Uncertainties.Select(group => group.Kind));
        Assert.Single(capsule.Uncertainties[0].Items);
        Assert.Equal(2, capsule.Uncertainties[1].Count);
        Assert.Equal(["W1"], capsule.Uncertainties[1].Items.SelectMany(entry => entry.SymbolIds));
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "uncertainties", Reason: "budget_exhausted" });
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_SurroundingSourceDropsAtReversePriority_NotFirstForTypeAnchor()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        string[] tierPriority =
        [
            "contracts", "direct_callees", "direct_callers", "registered_implementations",
            "surrounding_source", "second_degree_context", "relevant_tests"
        ];
        foreach (var tierName in tierPriority)
            ContextAssembler.AddTierToCapsule(capsule, tierName,
                [BudgeterItem($"M:{tierName}", new string('x', 300))]);
        capsule.InclusionReasons["contracts"] = "reason";

        var finalHint = FetchHintText + " " + DroppedHintText;
        var postChars = IndependentChars(capsule) - 300
            + FinalDictChars(capsule, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["omitted_tiers_budget_exhausted"] = finalHint
            });
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, tierPriority);

        Assert.Empty(capsule.RelevantTests);
        Assert.Single(capsule.SecondDegreeContext);
        Assert.Single(capsule.SurroundingSource);
        Assert.Single(capsule.Contracts);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "relevant_tests", Reason: "budget_exhausted" });
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "surrounding_source");
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_TierItemsDropOneTailAtATime_KeepingThePrefix()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        for (var i = 0; i < 4; i++)
            capsule.DirectCallers.Add(BudgeterItem($"M:C{i}", new string('x', 300)));
        capsule.InclusionReasons["contracts"] = "reason";

        var finalHint = FetchHintText + " " + DroppedHintText;
        var postChars = IndependentChars(capsule) - 300
            + FinalDictChars(capsule, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["omitted_tiers_budget_exhausted"] = finalHint
            });
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(["M:C0", "M:C1", "M:C2"], capsule.DirectCallers.Select(item => item.SymbolId));
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_SourceCapAfterPrefixCut_KeepsBudgetExhaustedRecord()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        capsule.DirectCallers.Add(BudgeterItem("M:Long", new string('x', 2000)));
        capsule.OmittedTiers.Add(new TruncationEntry("direct_callers", "budget_exhausted"));
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("direct_callers");

        var postChars = IndependentChars(capsule) - (2000 - 800)
            + HintChars(capsule, FetchHintText + " " + DroppedHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(800, capsule.DirectCallers[0].Source!.Length);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "direct_callers", Reason: "budget_exhausted" });
        Assert.True(capsule.EstimatedTokens <= budget, $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_AtTheFloor_ReportsTheActualEstimateAndKeepsOnlyMandatoryContent()
    {
        static CapsuleItem MakeItem(string id) => new(id, nameof(IndexedSymbolKind.Method), id, Provenance.CompilerProved, "Calls", "public void M() {}");

        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), new string('a', 500)))
        {
            Completeness = new SnapshotCompleteness().WithBindingIncompleteness(
                [new BindingIncompletenessRecord("Proj", "a.cs", "compiler_error", 1, "1.12.0")],
                includeDetail: true),
            Topology = new CapsuleTopology(new CapsuleTopologyReference("see incoming", "see outgoing", 1, 1, 1, 1, 2))
        };
        foreach (var tierName in ContextAssembler.TierNames)
            ContextAssembler.AddTierToCapsule(capsule, tierName, [MakeItem($"M:{tierName}")]);

        capsule.InclusionReasons["contracts"] = "r1";
        capsule.InclusionReasons["omitted_tiers_unresolved"] = "unresolved explanation";
        capsule.OmittedTiers.Add(new TruncationEntry("affected_public_surfaces", "unresolved"));
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(MakeItem("M:Surface"), "contracts"));
        capsule.LikelyChangeSites.Add(new LikelyChangeSite("a.cs", 0, "anchor", "T:A"));
        capsule.Constraints.Add(new CapsuleConstraint("c", "annotation"));
        capsule.SemanticCauses.Add(new SemanticCauseJson("s1", "s2", "signature_changed", "T:A", null));
        capsule.IncomingPaths.Add(new ImpactPath([new ImpactHop("B", "T:A", "Calls", Provenance.CompilerProved)]));
        capsule.OutgoingPaths.Add(new ImpactPath([new ImpactHop("T:A", "C", "Calls", Provenance.CompilerProved)]));
        capsule.SuggestedVerification.Add(new VerificationSuggestion("T:Test", "Test", new string('v', 200), "dotnet test"));
        capsule.Uncertainties.Add(new UncertaintyGroup("location_gap", 1,
            [new UncertaintyEntry(["T:A"], "location_gap", "missing anchor")]));
        capsule.Uncertainties.Add(new UncertaintyGroup("k", 1, [WarningEntry(new string('w', 200), "W9")]));

        CapsuleBudgetEnforcer.Enforce(capsule, 10, ContextAssembler.TierNames);

        Assert.Equal("T:A", capsule.Anchor.SymbolId);
        Assert.Equal(string.Empty, capsule.Anchor.Source);
        Assert.Empty(ContextAssembler.EnumerateTierItems(capsule));
        Assert.Empty(capsule.IncomingPaths);
        Assert.Empty(capsule.OutgoingPaths);
        Assert.Empty(capsule.SuggestedVerification);
        Assert.Empty(capsule.AffectedPublicSurfaces);
        Assert.Null(capsule.Topology);
        Assert.Null(capsule.Completeness);
        Assert.Equal(["location_gap", "k"], capsule.Uncertainties.Select(group => group.Kind));
        var warning = Assert.Single(capsule.Uncertainties[0].Items);
        Assert.Equal("location_gap", warning.RelationshipKind);
        Assert.Equal(1, capsule.Uncertainties[1].Count);
        Assert.Empty(capsule.Uncertainties[1].Items);
        Assert.Equal(capsule.OmittedTiers.Count,
            capsule.OmittedTiers.Select(entry => entry.Category).Distinct(StringComparer.Ordinal).Count());
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "anchor", Reason: "budget_exhausted" });
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "affected_public_surfaces", Reason: "budget_exhausted" });
        Assert.DoesNotContain("omitted_tiers_unresolved", capsule.InclusionReasons.Keys);
        Assert.Equal(FetchHintText + " " + DroppedHintText,
            capsule.InclusionReasons["omitted_tiers_budget_exhausted"]);
        Assert.Equal(IndependentChars(capsule) / 3, capsule.EstimatedTokens);
        Assert.True(capsule.EstimatedTokens > 10,
            $"EstimatedTokens ({capsule.EstimatedTokens}) must honestly report the floor above the budget.");
    }

    [Fact]
    public void Enforce_ExactFitAt3BPlus2_KeepsEverything_AndOneCharOverMakesTheFirstCut()
    {
        static ContextCapsule MakeCapsule() =>
            new(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), new string('a', 100)))
            {
                Topology = null,
                Completeness = null
            };

        var fits = MakeCapsule();
        fits.RelevantTests.Add(BudgeterItem("M:Only", new string('b', 160)));
        Assert.Equal(286, IndependentChars(fits));
        CapsuleBudgetEnforcer.Enforce(fits, 95, ContextAssembler.TierNames);
        Assert.Single(fits.RelevantTests);
        Assert.Empty(fits.OmittedTiers);
        Assert.Equal(95, fits.EstimatedTokens);

        var over = MakeCapsule();
        over.RelevantTests.Add(BudgeterItem("M:Only", new string('b', 162)));
        Assert.Equal(288, IndependentChars(over));
        CapsuleBudgetEnforcer.Enforce(over, 95, ContextAssembler.TierNames);
        Assert.Empty(over.RelevantTests);
        Assert.Single(over.OmittedTiers, entry => entry is { Category: "relevant_tests", Reason: "budget_exhausted" });
        Assert.Equal(new string('a', 100), over.Anchor.Source);
        Assert.Equal(FetchHintText, over.InclusionReasons["omitted_tiers_budget_exhausted"]);
        Assert.Equal(IndependentChars(over) / 3, over.EstimatedTokens);
        Assert.True(over.EstimatedTokens <= 95);
    }

    [Fact]
    public void Enforce_CauseBoundOnly_GivesLargerBudgetGuidanceAndFits()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        for (var i = 0; i < 15; i++)
            capsule.SemanticCauses.Add(new SemanticCauseJson("from-snapshot", "to-snapshot", "signature_changed", "T:A", null));

        var postChars = IndependentChars(capsule)
            - (SectionChars(capsule.SemanticCauses) - SectionChars(capsule.SemanticCauses.Take(10).ToList()))
            + HintChars(capsule, ShortenedHintText);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(10, capsule.SemanticCauses.Count);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "semantic_causes", Reason: "summarized" });
        Assert.Equal(ShortenedHintText, capsule.InclusionReasons["omitted_tiers_budget_exhausted"]);
        Assert.DoesNotContain("Fetch an omitted tier", ShortenedHintText, StringComparison.Ordinal);
        Assert.True(capsule.EstimatedTokens <= budget,
            $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_AnchorBoundOnly_ChargesTheFinalHintBeforeTheAnchorCut()
    {
        const string marker = "\n// … source truncated by token budget …";
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), new string('a', 3000)))
        {
            Topology = null,
            Completeness = null
        };
        capsule.InclusionReasons["omitted_tiers_budget_exhausted"] = ShortenedHintText;
        var otherChars = IndependentChars(capsule) - 3000;
        capsule.InclusionReasons.Remove("omitted_tiers_budget_exhausted");
        const int budget = 200;
        var allowed = (int)(3L * budget + 2 - otherChars);

        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(new string('a', allowed - marker.Length) + marker, capsule.Anchor.Source);
        Assert.Single(capsule.OmittedTiers, entry => entry is { Category: "anchor", Reason: "summarized" });
        Assert.Equal(ShortenedHintText, capsule.InclusionReasons["omitted_tiers_budget_exhausted"]);
        Assert.Equal(IndependentChars(capsule) / 3, capsule.EstimatedTokens);
        Assert.True(capsule.EstimatedTokens <= budget,
            $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_PathBoundWithTierCut_GivesFetchAndLargerBudgetGuidance()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        for (var i = 0; i < 5; i++)
            capsule.IncomingPaths.Add(new ImpactPath([new ImpactHop($"M:Caller{i}.Call", "T:A", "Calls", Provenance.CompilerProved)]));
        capsule.DirectCallers.Add(BudgeterItem("M:Caller", "public void C() {}"));
        capsule.OmittedTiers.Add(new TruncationEntry("direct_callers", "budget_exhausted"));
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("direct_callers");

        var hint = FetchHintText + " " + DroppedHintText + " " + ShortenedHintText;
        var postChars = IndependentChars(capsule)
            - (SectionChars(capsule.IncomingPaths) - SectionChars(capsule.IncomingPaths.Take(3).ToList()))
            + HintChars(capsule, hint);
        var budget = (int)(postChars / 3);
        CapsuleBudgetEnforcer.Enforce(capsule, budget, ContextAssembler.TierNames);

        Assert.Equal(3, capsule.IncomingPaths.Count);
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "incoming_paths");
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "direct_callers");
        Assert.Equal(hint, capsule.InclusionReasons["omitted_tiers_budget_exhausted"]);
        Assert.True(capsule.EstimatedTokens <= budget,
            $"EstimatedTokens ({capsule.EstimatedTokens}) exceeded budget ({budget}).");
    }

    [Fact]
    public void Enforce_CancelledAfterCandidateCollection_StopsSourceOnlyTrim_AndControlTrims()
    {
        static ContextCapsule MakeCapsule() =>
            new(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), new string('a', 3000)))
            {
                Topology = null,
                Completeness = null
            };

        var control = MakeCapsule();
        var controlSource = new string('b', 3000);
        control.DirectCallers.Add(BudgeterItem("M:Caller", controlSource));
        var controlDeclarations = new FakeCapsuleDeclarationStore();
        var controlDetector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore([]), controlDeclarations, "snap", false), controlDeclarations,
            "snap", SymbolId.Parse("T:A|Asm"), false, null, [], CancellationToken.None);
        CapsuleBudgetEnforcer.Enforce(control, 1500, ContextAssembler.TierNames, detector: controlDetector);
        Assert.Equal(800, control.DirectCallers[0].Source!.Length);

        var cancelled = MakeCapsule();
        cancelled.DirectCallers.Add(BudgeterItem("M:Caller", new string('b', 3000)));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledDeclarations = new FakeCapsuleDeclarationStore();
        var detector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore([]), cancelledDeclarations, "snap", false), cancelledDeclarations,
            "snap", SymbolId.Parse("T:A|Asm"), false, null, [], cts.Token);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            CapsuleBudgetEnforcer.Enforce(cancelled, 1500, ContextAssembler.TierNames, detector: detector));
        Assert.Equal(3000, cancelled.Anchor.Source.Length);
        Assert.Equal(3000, cancelled.DirectCallers[0].Source!.Length);
    }

    [Fact]
    public void BoundReserveLists_AndStampArtifactEstimate_CancelledToken_ThrowsBeforeSerializing()
    {
        var capsule = ReserveCapsule([WarningEntry("a"), WarningEntry("b")], [VerificationEntry()]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CapsuleBudgetEnforcer.BoundReserveLists(capsule, 100, cts.Token));
        var group = Assert.Single(capsule.Uncertainties);
        Assert.Equal(2, group.Items.Count);
        Assert.Single(capsule.SuggestedVerification);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CapsuleBudgetEnforcer.StampArtifactEstimate(capsule, CapsuleDeliveryFormat.Compact, cts.Token));

        CapsuleBudgetEnforcer.StampArtifactEstimate(capsule, CapsuleDeliveryFormat.Compact, CancellationToken.None);
        Assert.True(capsule.EstimatedArtifactTokens > 0);
    }

    [Fact]
    public void Enforce_CancellationDuringRefreshAfterFirstCut_StopsBeforeTheSourceTrim()
    {
        var capsule = new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Method), "public class A {}"))
        {
            Topology = null,
            Completeness = null
        };
        for (var i = 0; i < 5; i++)
            capsule.IncomingPaths.Add(new ImpactPath([new ImpactHop($"M:Caller{i}.Call", "T:A", "Calls", Provenance.CompilerProved)]));
        capsule.DirectCallers.Add(BudgeterItem("M:Caller", new string('b', 3000)));

        using var cts = new CancellationTokenSource();
        var edges = DispatchProxy.Create<IEdgeStore, ContextCancellationTests.EdgeReadProbe>();
        var probe = (ContextCancellationTests.EdgeReadProbe)edges;
        probe.Target = new FakeCapsuleEdgeStore([]);
        probe.CancelSource = cts;
        probe.CancelAtRead = 1;
        var declarations = new FakeCapsuleDeclarationStore();
        var detector = new UncertaintyDetector(new TraversalGraph(edges, declarations, "snap", false), declarations,
            "snap", SymbolId.Parse("T:A|Asm"), false, null, [], cts.Token);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CapsuleBudgetEnforcer.Enforce(capsule, 500, ContextAssembler.TierNames,
                detector: detector, cancellationToken: cts.Token));
        Assert.Equal(3, capsule.IncomingPaths.Count);
        Assert.Equal(3000, capsule.DirectCallers[0].Source!.Length);
    }

    [Fact]
    public async Task Capsule_GapAnchor_CancelledToken_Throws()
    {
        var (snapshotId, _, _, _, _, _) = await IndexFixtureAsync();
        using var store = OpenStore(DbPath);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ContextAssembler.ResolveAndAssemble(store, store,
                new ContextLookup(snapshotId, null, "src/TestProject/Anchor.cs", 28),
                DefaultOptions(5000, 1), store, store, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task Capsule_TightBudget_ClearedOutgoingPath_RemovesPathTriggeredWarnings()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Anchor.cs"] = """
                            namespace TestProject;
                            public static class AnchorHost
                            {
                                public static void Anchor() => EntryHost.Entry();
                            }
                            public static class EntryHost
                            {
                                public static void Entry() => MiddleHost.Middle();
                            }
                            public static class TailHost
                            {
                                public static void End() { }
                            }
                            """,
            ["Middle.cs"] = """
                            namespace TestProject;
                            public static class MiddleHost
                            {
                                public static void Middle() => TailHost.End();
                            }
                            """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.AnchorHost.Anchor");
        var middleId = ResolveSymbolId(snapshotId, "global::TestProject.MiddleHost.Middle");
        store.SaveAnnotations(snapshotId,
            [new AnnotationRecord(middleId, "unmodeled_mediatr_pattern", "IStreamRequestHandler")]);

        ContextCapsule Assemble(int budget, IBindingIncompletenessStore? bindingStore) =>
            ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshotId, anchorId, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, budget, 3), bindingStore, store);

        var unbound = Assemble(50_000, null);
        var middleDocument = unbound.OutgoingPaths.SelectMany(path => path.Hops)
            .First(hop => hop.SourceSymbolId == middleId).SourceDocument;
        Assert.False(string.IsNullOrEmpty(middleDocument));
        Assert.DoesNotContain(ContextAssembler.EnumerateTierItems(unbound),
            item => item.SymbolId == middleId);

        var bindingStore = new CapsuleBindingReader(
            [new BindingIncompletenessRecord("TestProject", middleDocument, "compiler_error", 2, "1.16.0")]);
        var generous = Assemble(50_000, bindingStore);
        Assert.Contains(generous.OutgoingPaths.SelectMany(path => path.Hops), hop => hop.TargetSymbolId == middleId);
        Assert.Contains(AllUncertainties(generous), entry => entry.RelationshipKind == "binding_incompleteness");
        var mediatRWarning = Assert.Single(AllUncertainties(generous),
            entry => entry.RelationshipKind == "unmodeled_mediatr_pattern");
        Assert.Equal([middleId], mediatRWarning.SymbolIds);

        var tightBudget = generous.EstimatedTokens - 1800;
        var tight = Assemble(tightBudget, bindingStore);

        Assert.Empty(tight.OutgoingPaths);
        Assert.DoesNotContain(AllUncertainties(tight), entry => entry.RelationshipKind == "binding_incompleteness");
        Assert.DoesNotContain(AllUncertainties(tight), entry => entry.RelationshipKind == "unmodeled_mediatr_pattern");
        Assert.True(tight.EstimatedTokens <= tightBudget,
            $"EstimatedTokens ({tight.EstimatedTokens}) exceeded budget ({tightBudget}).");
    }

    [Fact]
    public async Task Capsule_PathBoundDropsOneDocument_RetainsUpdatedBindingAndMediatRWarnings()
    {
        var padding = new string('a', 2800);
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["A.cs"] = $$"""
                            namespace TestProject;
                            public static class AnchorHost
                            {
                                public static void Anchor() { /* {{padding}} */ }
                            }
                            """,
            ["C.cs"] = """
                       namespace TestProject;
                       public static class CallerC { public static void Call() => AnchorHost.Anchor(); }
                       """,
            ["D.cs"] = """
                       namespace TestProject;
                       public static class CallerD { public static void Call() => AnchorHost.Anchor(); }
                       """,
            ["E.cs"] = """
                       namespace TestProject;
                       public static class CallerE { public static void Call() => AnchorHost.Anchor(); }
                       """,
            ["Mid.cs"] = """
                       namespace TestProject;
                       public static class MidHost { public static void CallMid() => AnchorHost.Anchor(); }
                       """,
            ["B.cs"] = "namespace TestProject;\npublic static class BHost { public static void CallOuter() { var pad = \""
                + new string('b', 4000) + "\"; MidHost.CallMid(); } }\n"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.AnchorHost.Anchor");
        var callerCId = ResolveSymbolId(snapshotId, "global::TestProject.CallerC.Call");
        var callerBId = ResolveSymbolId(snapshotId, "global::TestProject.BHost.CallOuter");
        store.SaveAnnotations(snapshotId,
        [
            new AnnotationRecord(callerCId, "unmodeled_mediatr_pattern", "IStreamRequestHandler"),
            new AnnotationRecord(callerBId, "unmodeled_mediatr_pattern", "IStreamRequestHandler")
        ]);
        var bindingStore = new CapsuleBindingReader(
        [
            new BindingIncompletenessRecord("TestProject", "src/TestProject/A.cs", "compiler_error", 2, "1.16.0"),
            new BindingIncompletenessRecord("TestProject", "src/TestProject/B.cs", "compiler_error", 1, "1.16.0")
        ]);

        ContextCapsule Assemble(int budget) =>
            ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshotId, anchorId, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, budget, 3), bindingStore, store);

        var generous = Assemble(50_000);
        Assert.Equal(4, generous.IncomingPaths.Count);
        var generousBinding = Assert.Single(AllUncertainties(generous),
            entry => entry.RelationshipKind == "binding_incompleteness");
        Assert.StartsWith("3 binding(s)", generousBinding.Description, StringComparison.Ordinal);
        var generousMediatR = Assert.Single(AllUncertainties(generous),
            entry => entry.RelationshipKind == "unmodeled_mediatr_pattern");
        Assert.Equal([callerBId, callerCId], generousMediatR.SymbolIds);
        Assert.All(generous.Uncertainties, static group => Assert.Equal(group.Count, group.Items.Count));

        var tightBudget = 2300;
        var tight = Assemble(tightBudget);

        Assert.True(tight.IncomingPaths.Count == 3,
            $"paths={tight.IncomingPaths.Count} est={tight.EstimatedTokens} generousEst={generous.EstimatedTokens} " +
            $"records={string.Join(",", tight.OmittedTiers.Select(e => e.Category + ":" + e.Reason))} " +
            $"warnings=[{string.Join(" | ", AllUncertainties(tight).Select(e => e.RelationshipKind + ":" + e.Description))}] " +
            $"callers={tight.DirectCallers.Count} second={tight.SecondDegreeContext.Count} " +
            $"anchorLen={tight.Anchor.Source.Length}");
        Assert.DoesNotContain(tight.IncomingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceDocument == "src/TestProject/B.cs");
        var retainedBinding = Assert.Single(AllUncertainties(tight),
            entry => entry.RelationshipKind == "binding_incompleteness");
        Assert.StartsWith("2 binding(s)", retainedBinding.Description, StringComparison.Ordinal);
        var retainedMediatR = Assert.Single(AllUncertainties(tight),
            entry => entry.RelationshipKind == "unmodeled_mediatr_pattern");
        Assert.Equal([callerCId], retainedMediatR.SymbolIds);
        Assert.Equal(2, AllUncertainties(tight).Count());
        Assert.All(tight.Uncertainties, static group => Assert.Equal(group.Count, group.Items.Count));
        Assert.DoesNotContain(tight.OmittedTiers, entry => entry.Category == "uncertainties");
        Assert.True(tight.EstimatedTokens <= tightBudget,
            $"EstimatedTokens ({tight.EstimatedTokens}) exceeded budget ({tightBudget}).");
    }

    private static CapsuleItem MakeSurfaceItem(string id, string? source = "public void M() { }", string? path = null) =>
        new(id, nameof(IndexedSymbolKind.Method), id, Provenance.CompilerProved, "Calls", source,
            path == null ? null : new DeclarationLocation(path, 1, 0, 1, 10, false));

    private static ContextCapsule SurfaceCapsule()
    {
        return new ContextCapsule(new CapsuleAnchor("T:A", "A", nameof(IndexedSymbolKind.Type), "public class A {}"));
    }

    [Theory]
    [InlineData("contracts")]
    [InlineData("direct_callers")]
    [InlineData("registered_implementations")]
    public void PublicSurfaces_FeederCut_MarkBudgetExhaustedWithSurfacesLeft(string feeder)
    {
        var capsule = SurfaceCapsule();
        var item = MakeSurfaceItem("M:Surface");
        ContextAssembler.AddTierToCapsule(capsule, feeder, [item]);
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(item, feeder));
        capsule.OmittedTiers.Add(new TruncationEntry(feeder, "budget_exhausted"));
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add(feeder);

        CapsuleBudgetEnforcer.Enforce(capsule, 50_000, ContextAssembler.TierNames);

        Assert.Equal(["M:Surface"], capsule.AffectedPublicSurfaces.Select(surface => surface.SymbolId));
        Assert.Equal(feeder, capsule.AffectedPublicSurfaces[0].FromTier);
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "affected_public_surfaces", Reason: "budget_exhausted" });
        Assert.Contains("affected_public_surfaces", capsule.TruncatedCategories);
    }

    [Fact]
    public void PublicSurfaces_SourceOnlyFeederCut_KeepsReferenceWithoutBudgetRecord()
    {
        var capsule = SurfaceCapsule();
        var item = MakeSurfaceItem("M:Surface", new string('x', 2_000));
        capsule.Contracts.Add(item);
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(item, "contracts"));

        CapsuleBudgetEnforcer.Enforce(capsule, 500, ContextAssembler.TierNames);

        Assert.Equal(800, capsule.Contracts[0].Source!.Length);
        Assert.Equal(["M:Surface"], capsule.AffectedPublicSurfaces.Select(surface => surface.SymbolId));
        Assert.Equal("contracts", capsule.AffectedPublicSurfaces[0].FromTier);
        Assert.Contains(capsule.OmittedTiers, entry => entry is { Category: "contracts", Reason: "summarized" });
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
        Assert.DoesNotContain("affected_public_surfaces", capsule.TruncatedCategories);
    }

    [Fact]
    public void PublicSurfaces_UnrelatedTierCut_KeepsReferenceWithoutBudgetRecord()
    {
        var capsule = SurfaceCapsule();
        var item = MakeSurfaceItem("M:Surface");
        capsule.Contracts.Add(item);
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(item, "contracts"));
        capsule.OmittedTiers.Add(new TruncationEntry("relevant_tests", "budget_exhausted"));
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("relevant_tests");

        CapsuleBudgetEnforcer.Enforce(capsule, 50_000, ContextAssembler.TierNames);

        Assert.Equal(["M:Surface"], capsule.AffectedPublicSurfaces.Select(surface => surface.SymbolId));
        Assert.Equal("contracts", capsule.AffectedPublicSurfaces[0].FromTier);
        Assert.DoesNotContain(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
    }

    [Fact]
    public void PublicSurfaces_RemovedFeederHolder_RebuildsFromSurvivingDuplicate()
    {
        var capsule = SurfaceCapsule();
        var contractItem = MakeSurfaceItem("M:X", path: "Contracts.cs");
        var callerItem = MakeSurfaceItem("M:X", path: "Callers.cs");
        capsule.Contracts.Add(contractItem);
        capsule.DirectCallers.Add(callerItem);
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(contractItem, "contracts"));
        capsule.Contracts.Clear();
        capsule.OmittedTiers.Add(new TruncationEntry("contracts", "budget_exhausted"));
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("contracts");

        CapsuleBudgetEnforcer.Enforce(capsule, 50_000, ContextAssembler.TierNames);

        var surface = Assert.Single(capsule.AffectedPublicSurfaces);
        Assert.Equal("M:X", surface.SymbolId);
        Assert.Equal("direct_callers", surface.FromTier);
        Assert.Equal("Callers.cs", surface.DocumentPath);
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "affected_public_surfaces", Reason: "budget_exhausted" });
    }

    [Fact]
    public void PublicSurfaces_NoSurvivingHolder_DropsReferenceAndMarksBudgetExhausted()
    {
        var capsule = SurfaceCapsule();
        var item = MakeSurfaceItem("M:X");
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(item, "contracts"));
        capsule.OmittedTiers.Add(new TruncationEntry("contracts", "budget_exhausted"));
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("contracts");

        CapsuleBudgetEnforcer.Enforce(capsule, 50_000, ContextAssembler.TierNames);

        Assert.Empty(capsule.AffectedPublicSurfaces);
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "affected_public_surfaces", Reason: "budget_exhausted" });
    }

    [Fact]
    public void PublicSurfaces_UnresolvedSupersededByFeederCut_RemovesUnresolvedExplanation()
    {
        var capsule = SurfaceCapsule();
        capsule.OmittedTiers.Add(new TruncationEntry("affected_public_surfaces", "unresolved"));
        capsule.OmittedTiers.Add(new TruncationEntry("contracts", "budget_exhausted"));
        capsule.InclusionReasons["omitted_tiers_unresolved"] = "unresolved explanation";
        capsule.Truncated = true;
        capsule.TruncatedCategories.Add("contracts");

        CapsuleBudgetEnforcer.Enforce(capsule, 50_000, ContextAssembler.TierNames);

        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "affected_public_surfaces", Reason: "budget_exhausted" });
        Assert.DoesNotContain("omitted_tiers_unresolved", capsule.InclusionReasons.Keys);
        Assert.Contains("larger content budget", capsule.InclusionReasons["omitted_tiers_budget_exhausted"],
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublicSurfaces_ItselfCleared_LeavesOneBudgetRecord()
    {
        var capsule = SurfaceCapsule();
        var item = MakeSurfaceItem("M:Surface");
        capsule.Contracts.Add(item);
        capsule.AffectedPublicSurfaces.Add(CapsuleSurfaceReference.FromItem(item, "contracts"));

        CapsuleBudgetEnforcer.Enforce(capsule, 0, ContextAssembler.TierNames);

        Assert.Empty(capsule.AffectedPublicSurfaces);
        Assert.Single(capsule.OmittedTiers, entry => entry.Category == "affected_public_surfaces");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "affected_public_surfaces", Reason: "budget_exhausted" });
    }

    /// <summary>
    ///     Pins the one item character cost: a source-less item counts 160 characters
    ///     in tier selection and in the final measure, never zero.
    /// </summary>
    [Fact]
    public void ItemCharCost_UsesSourceLengthOr160ForSourceLessItems()
    {
        var pathOnly = new CapsuleItem(
            "T:System.IDisposable|System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            nameof(IndexedSymbolKind.Type),
            "System.IDisposable",
            "compiler_proved",
            "Implements",
            null);
        Assert.Equal(160, ContextAssembler.ItemChars(pathOnly));

        var emptySource = new CapsuleItem(
            "T:System.IDisposable|System.Runtime",
            nameof(IndexedSymbolKind.Type),
            "System.IDisposable",
            "compiler_proved",
            "Implements",
            string.Empty);
        Assert.Equal(160, ContextAssembler.ItemChars(emptySource));

        const string source = "public int UsedByCaller(int x) => x;";
        var withSource = new CapsuleItem(
            "M:TestProject.ExternalContract.UsedByCaller(System.Int32)|TestProject",
            nameof(IndexedSymbolKind.Method),
            "TestProject.ExternalContract.UsedByCaller",
            "compiler_proved",
            "Calls",
            source);
        Assert.Equal(36, ContextAssembler.ItemChars(withSource));

        Assert.Equal(0, ContextAssembler.EstimateTokens((string?)null));
    }

    /// <summary>
    ///     A path-heavy tier must not leapfrog a source-bearing tier at the selection
    ///     boundary. The selection boundary is exercised through
    ///     <see cref="ContextBudgeter.Apply" /> directly with a source-bearing tier
    ///     first and a source-less tier second. The budget admits 260 characters
    ///     (3x86+2): the anchor and source tier (200 characters) fit, the 160-character
    ///     source-less item does not. This deliberately does not run the full
    ///     <c>ResolveAndAssemble</c> pipeline, where the enforcer's retained floor
    ///     would also clear the source tier at this budget; the boundary assertion
    ///     therefore pins the selection stage.
    /// </summary>
    [Fact]
    public void PathHeavyTier_DoesNotLeapfrogSourceTier_AtSelectionBoundary()
    {
        var anchor = new CapsuleAnchor(
            "T:TestProject.ExternalContract|TestProject",
            "TestProject.ExternalContract",
            nameof(IndexedSymbolKind.Type),
            new string('a', 100));

        var sourceItem = new CapsuleItem(
            "M:TestProject.LeapfrogCaller.CallAnchor()|TestProject",
            nameof(IndexedSymbolKind.Method),
            "TestProject.LeapfrogCaller.CallAnchor",
            "compiler_proved",
            "Calls",
            new string('b', 100));

        var pathItem = new CapsuleItem(
            "T:System.IDisposable|System.Runtime",
            nameof(IndexedSymbolKind.Type),
            "System.IDisposable",
            "compiler_proved",
            "Implements",
            null);

        var capsule = new ContextCapsule(anchor);
        ContextBudgeter.Apply(
            capsule,
            ItemContext(sourceItem, pathItem),
            [
                new FixedTierBuilder("direct_callers", sourceItem),
                new FixedTierBuilder("contracts", pathItem)
            ],
            86,
            anchor.Source.Length,
            new BindingObservation(false, false, false, false));

        // The source-bearing tier (higher priority) is admitted at the boundary...
        Assert.NotEmpty(capsule.DirectCallers);
        Assert.DoesNotContain(capsule.TruncatedCategories, category => category == "direct_callers");
        // ...while the path-heavy tier is NOT: its framing charge exceeds the
        // headroom and the budgeter truncates it. Pre-T6 it was admitted for free
        // (Contracts would contain the path-only item here).
        Assert.Empty(capsule.Contracts);
        Assert.Contains(capsule.TruncatedCategories, category => category == "contracts");
        Assert.Contains(capsule.OmittedTiers,
            entry => entry is { Category: "contracts", Reason: "budget_exhausted" });
    }

    [Fact]
    public async Task Capsule_PipelineBehavior_SurfacesUnmodeledMediatRUncertainty()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Ping.cs"] = """
                              using MediatR;

                              namespace App;
                              public class Ping : IRequest<string> { }
                              public class PingHandler : IRequestHandler<Ping, string>
                              {
                                  public Task<string> Handle(Ping request, CancellationToken ct) => Task.FromResult("pong");
                              }
                              public class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                                  where TRequest : notnull
                              {
                                  public Task<TResponse> Handle(TRequest req, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                                      => next();
                              }
                              """
            },
            ["MediatR@12.4.1"]);
        CreateProject("Other", new Dictionary<string, string> { ["Other.cs"] = "namespace Other; public class Unrelated { }" });

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var ping = ResolveSymbolId(snapshotId, "global::App.Ping");
        var behavior = SymbolId.Compose("T:App.LoggingBehavior`2", SymbolId.Parse(ping).AssemblyIdentity);
        var handler = ResolveSymbolId(snapshotId, "global::App.PingHandler");
        var handlerCapsule = Capsule(handler);
        Assert.Contains(handlerCapsule.DirectCallers, item => item.SymbolId == ping && item.EdgeKind == "Handles");

        foreach (var id in new[]
                 {
                     handler,
                     ResolveSymbolId(snapshotId, "global::App.PingHandler.Handle"),
                     ping, behavior
                 })
            Assert.Equal([behavior], Assert.Single(Warnings(id)).SymbolIds);

        Assert.Empty(Warnings(ResolveSymbolId(snapshotId, "global::Other.Unrelated")));

        ContextCapsule Capsule(string id) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, id, null, null), DefaultOptions(50_000, 1), store, store);

        IEnumerable<UncertaintyEntry> Warnings(string id) =>
            AllUncertainties(Capsule(id)).Where(entry => entry.RelationshipKind == "unmodeled_mediatr_pattern");
    }

    // ── B23 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capsule_Annotations_RequireAnEmittedSymbolAndAConstraintKind()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = """
                         namespace App;
                         public class Outer
                         {
                             public class Inner
                             {
                                 public void Anchor() => Helper.Entry();
                             }
                         }
                         public static class Helper
                         {
                             public static void Entry() => Middle();
                             public static void Middle() => End();
                             public static void End() { }
                         }
                         """
        });
        CreateProject("Other", new Dictionary<string, string> { ["Other.cs"] = "namespace Other; public class Unrelated { }" });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::{name}");
        var anchor = Id("App.Outer.Inner.Anchor");
        var middle = Id("App.Helper.Middle");
        var unrelated = Id("Other.Unrelated");
        (string Id, string Kind)[] expected =
        [
            (anchor, "constraint"), (Id("App.Outer.Inner"), "invariant"),
            (Id("App.Outer"), "ef_query_filter_constraint"), (middle, "app_invariant")
        ];
        store.SaveAnnotations(snapshot, expected.Select(pair => new AnnotationRecord(pair.Id, pair.Kind, pair.Kind))
            .Concat([
                new AnnotationRecord(unrelated, "constraint", "unrelated constraint"),
                new AnnotationRecord(anchor, "constraint_note", "note"),
                new AnnotationRecord(anchor, "nonconstraint", "other"),
                new AnnotationRecord(anchor, "serialization_contract", "serialization"),
                new AnnotationRecord(middle, "unmodeled_mediatr_pattern", "IStreamRequestHandler"),
                new AnnotationRecord(unrelated, "unmodeled_mediatr_pattern", "IStreamRequestHandler")
            ]));

        var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
            DefaultOptions(50_000, 3), store, store);
        Assert.DoesNotContain(capsule.DirectCallees, item => item.SymbolId == middle);
        Assert.Contains(capsule.OutgoingPaths.SelectMany(path => path.Hops), hop => hop.TargetSymbolId == middle);
        Assert.Equal(expected, capsule.Constraints.Select(entry => (entry.SymbolId!, entry.AnnotationKind!)));
        var warning = Assert.Single(AllUncertainties(capsule), entry => entry.RelationshipKind == "unmodeled_mediatr_pattern");
        Assert.Equal([middle], warning.SymbolIds);

        var annotations = new CapsuleAnnotationScope([Id("App.Outer.Inner"), Id("App.Outer")], false,
            store.GetAnnotations(snapshot));
        foreach (var keepItem in new[] { false, true })
        {
            var bounded = new ContextCapsule(capsule.Anchor);
            var entry = Id("App.Helper.Entry");
            var end = Id("App.Helper.End");
            var inner = Id("App.Outer.Inner");
            bounded.OutgoingPaths.Add(new ImpactPath([
                new ImpactHop(anchor, entry, "Calls", Provenance.CompilerProved)
            ]));
            bounded.OutgoingPaths.Add(new ImpactPath([
                new ImpactHop(anchor, end, "Calls", Provenance.CompilerProved)
            ]));
            bounded.OutgoingPaths.Add(new ImpactPath([
                new ImpactHop(anchor, inner, "References", Provenance.CompilerProved)
            ]));
            bounded.OutgoingPaths.Add(new ImpactPath([
                new ImpactHop(anchor, entry, "Calls", Provenance.CompilerProved),
                new ImpactHop(entry, end, "Calls", Provenance.CompilerProved),
                new ImpactHop(end, inner, "References", Provenance.CompilerProved),
                new ImpactHop(inner, middle, "Calls", Provenance.CompilerProved, new string('x', 4_000))
            ]));
            if (keepItem)
                bounded.DirectCallees.Add(new CapsuleItem(middle, "Method", "global::App.Helper.Middle",
                    Provenance.CompilerProved, "Calls"));
            annotations.AddConstraints(bounded);
            Assert.Contains(bounded.Constraints, constraint => constraint.SymbolId == middle);

            // The fourth path alone costs over 1,300 tokens; the first three paths fit whole.
            CapsuleBudgetEnforcer.Enforce(bounded, 1_200, ContextAssembler.TierNames, annotations);

            Assert.Equal(3, bounded.OutgoingPaths.Count);
            Assert.DoesNotContain(bounded.OutgoingPaths.SelectMany(path => path.Hops),
                hop => hop.SourceSymbolId == middle || hop.TargetSymbolId == middle);
            Assert.Equal(keepItem, bounded.DirectCallees.Any(item => item.SymbolId == middle));
            Assert.Equal(expected.Take(keepItem ? 4 : 3),
                bounded.Constraints.Select(constraint => (constraint.SymbolId!, constraint.AnnotationKind!)));

            new UncertaintyDetector(new TraversalGraph(store, store, snapshot, false), store, snapshot, SymbolId.Parse(anchor), false, null)
                .PopulateUncertainties(bounded, annotations.MediatRPatterns(bounded));
            var streamIds = AllUncertainties(bounded).Where(item => item.RelationshipKind == "unmodeled_mediatr_pattern")
                .SelectMany(item => item.SymbolIds);
            Assert.Equal(keepItem ? [middle] : Array.Empty<string>(), streamIds);
        }
    }

    [Fact]
    public async Task Capsule_CarriesAnchorSemanticCausesOnce_AtTheTopLevel()
    {
        CreateProject("CauseProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace CauseProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                }
                """
        });
        await RunFullIndexAsync(DbPath);

        // A signature change gives the anchor a semantic cause against the previous snapshot.
        WriteFile("CauseProj", "Models.cs", """
            namespace CauseProj {
                public class Foo {
                    public void Bar(int x) {}
                    public void Caller() { Bar(1); }
                }
            }
            """);
        var snapshotId = await RunIncrementalIndexAsync();

        using var store = OpenStore(DbPath);
        try
        {
            var barId = store.GetSymbolIdsInSnapshot(snapshotId)
                .First(id => store.GetSymbolInfo(id, snapshotId)?.FullyQualifiedName?.Contains("CauseProj.Foo.Bar") == true);
            var lookup = new ContextLookup(snapshotId, barId, null, null);
            var options = DefaultOptions(5000, 1);

            var withCauses = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store, store);
            using var document = JsonDocument.Parse(ContextCapsuleJson.Serialize(withCauses, CapsuleDeliveryFormat.Indented));
            var root = document.RootElement;

            var pathCount = root.GetProperty("incoming_paths").GetArrayLength() + root.GetProperty("outgoing_paths").GetArrayLength();
            Assert.True(pathCount >= 1, "The fixture needs at least one path, or the check that no path carries causes proves nothing.");

            var causes = root.GetProperty("semantic_causes");
            Assert.True(causes.GetArrayLength() >= 1, "Expected the anchor's semantic causes at the top level.");
            Assert.All(causes.EnumerateArray(), cause => Assert.Equal(barId, cause.GetProperty("symbol_id").GetString()));

            // Each path carries no causes of its own: the list is written once for the capsule.
            foreach (var name in new[] { "incoming_paths", "outgoing_paths" })
                if (root.TryGetProperty(name, out var paths))
                    Assert.All(paths.EnumerateArray(), path => Assert.False(path.TryGetProperty("semantic_causes", out _)));

            var withoutCauses = ContextAssembler.ResolveAndAssemble(store, store, lookup, options, store, store);
            using var emptyDocument = JsonDocument.Parse(ContextCapsuleJson.Serialize(withoutCauses, CapsuleDeliveryFormat.Indented));
            Assert.Empty(emptyDocument.RootElement.GetProperty("semantic_causes").EnumerateArray());
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_ManySemanticCauses_AreBoundedToTen_UnderBudget()
    {
        CreateProject("CauseProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace CauseProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller1() { Bar(); }
                        public void Caller2() { Bar(); }
                        public void Caller3() { Bar(); }
                        public void Caller4() { Bar(); }
                    }
                }
                """
        });
        var fromSnapshotId = await RunFullIndexAsync(DbPath);

        WriteFile("CauseProj", "Models.cs", """
            namespace CauseProj {
                public class Foo {
                    public void Bar(int x) {}
                    public void Caller1() { Bar(1); }
                    public void Caller2() { Bar(1); }
                    public void Caller3() { Bar(1); }
                    public void Caller4() { Bar(1); }
                }
            }
            """);
        var snapshotId = await RunIncrementalIndexAsync();

        string barId;
        using (var lookupStore = OpenStore(DbPath))
            barId = lookupStore.GetSymbolIdsInSnapshot(snapshotId)
                .First(id => lookupStore.GetSymbolInfo(id, snapshotId)?.FullyQualifiedName?.Contains("CauseProj.Foo.Bar") == true);

        // The signature change gives one cause. Eleven more for the same anchor make twelve,
        // so the anchor has more than the ten causes the capsule keeps under budget.
        using (var connection = OpenDbConnection())
        {
            var extraCauses = Enumerable.Range(1, 11).Select(i => new SemanticChange
            {
                ChangeId = $"b60-extra-cause-{i:D2}",
                FromSnapshotId = fromSnapshotId,
                ToSnapshotId = snapshotId,
                ChangeType = "signature_changed",
                SymbolId = barId,
                DetailJson = $"{{\"n\":{i}}}",
                CreatedAtUtc = DateTime.UtcNow
            }).ToList();
            new SemanticDiffStore(connection).SaveSemanticChanges(fromSnapshotId, snapshotId, extraCauses);
        }

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, barId, null, null);

            // Unbudgeted, the capsule keeps every path and every cause; its measure is the budget basis.
            var full = ContextAssembler.ResolveAndAssemble(store, store, lookup, DefaultOptions(1_000_000, 1), store, store, store);
            Assert.True(full.IncomingPaths.Count > 3, "The fixture needs more than three incoming paths.");

            long SectionChars<T>(T value) => JsonSerializer.Serialize(value, Shared.LurpJsonOptions.CompactIgnoreNull).Length;
            var pathSaving = (SectionChars(full.IncomingPaths) - SectionChars(full.IncomingPaths.Take(3).ToList()))
                             + (SectionChars(full.OutgoingPaths) - SectionChars(full.OutgoingPaths.Take(3).ToList()));
            var bounded = ContextAssembler.ResolveAndAssemble(store, store, lookup,
                DefaultOptions(full.EstimatedTokens - (int)(pathSaving / 3) - 20, 1), store, store, store);
            using var document = JsonDocument.Parse(ContextCapsuleJson.Serialize(bounded, CapsuleDeliveryFormat.Indented));
            var root = document.RootElement;

            Assert.Equal(10, root.GetProperty("semantic_causes").GetArrayLength());
            Assert.Contains(root.GetProperty("omitted_tiers").EnumerateArray(),
                entry => entry.GetProperty("category").GetString() == "semantic_causes"
                         && entry.GetProperty("reason").GetString() == "summarized");

            var incoming = root.GetProperty("incoming_paths");
            Assert.InRange(incoming.GetArrayLength(), 1, 3);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_PathHop_ShowsTheSitesOfItsEdge()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = """
                namespace N;
                public class C
                {
                    public void Target() { }
                    public void Twice()
                    {
                        Target();
                        Target();
                    }
                }
                """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);
        var targetId = ResolveSymbolId(snapshotId, "global::N.C.Target");
        var twiceId = ResolveSymbolId(snapshotId, "global::N.C.Twice");

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, targetId, null, null);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, DefaultOptions(100_000, 2), store, store, store);

            using var document = JsonDocument.Parse(ContextCapsuleJson.Serialize(capsule, CapsuleDeliveryFormat.Indented));
            var callHop = document.RootElement.GetProperty("incoming_paths").EnumerateArray()
                .SelectMany(p => p.GetProperty("hops").EnumerateArray())
                .Single(h => h.GetProperty("source_symbol_id").GetString() == twiceId
                             && h.GetProperty("target_symbol_id").GetString() == targetId
                             && h.GetProperty("edge_kind").GetString() == "Calls");

            Assert.Equal(7, callHop.GetProperty("source_line").GetInt32());
            Assert.Equal(2, callHop.GetProperty("site_count").GetInt32());

            var sites = callHop.GetProperty("sites").EnumerateArray()
                .Select(s => (
                    Line: s.GetProperty("line").GetInt32(),
                    Column: s.GetProperty("column").GetInt32(),
                    EndLine: s.GetProperty("end_line").GetInt32(),
                    EndColumn: s.GetProperty("end_column").GetInt32()))
                .ToList();

            Assert.Equal(
                [
                    (7, 8, 7, 16),
                    (8, 8, 8, 16)
                ],
                sites);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Capsule_ExtractorIdentity_IsTheSnapshots()
    {
        var (snapshotId, _, usedId, _, _, _) = await IndexFixtureAsync();

        using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE snapshots SET extractor_version = '1.10.0' WHERE snapshot_id = $snapshot;";
            command.Parameters.AddWithValue("$snapshot", snapshotId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        using var store = OpenStore(DbPath);
        try
        {
            var lookup = new ContextLookup(snapshotId, usedId, null, null);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, lookup, DefaultOptions(), store, store);

            Assert.Equal("1.10.0", capsule.Anchor.ExtractorIdentity);
            Assert.NotNull(capsule.Completeness);
            Assert.Equal("1.10.0", capsule.Completeness!.ExtractorVersion);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task CandidateOrder_SiteAndOrdinal_StableAcrossFullIncrementalCulturesAndTierPages()
    {
        CreateProject("Ord", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                namespace Ord;
                public static class Targets
                {
                    public static void Zed() { }
                    public static void Alpha() { }
                }
                """,
            ["Caller.cs"] = """
                namespace Ord;
                public static class Caller
                {
                    public static void Run()
                    {
                        Targets.Zed();
                        Targets.Alpha();
                    }
                    public static void ZebraCaller() => AnchorMark();
                    public static void appleCaller() => AnchorMark();
                    public static void AnchorMark() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        var runId = ResolveSymbolId(snapshot, "global::Ord.Caller.Run");
        var zedId = ResolveSymbolId(snapshot, "global::Ord.Targets.Zed");
        var alphaId = ResolveSymbolId(snapshot, "global::Ord.Targets.Alpha");
        var zebraId = ResolveSymbolId(snapshot, "global::Ord.Caller.ZebraCaller");
        var appleId = ResolveSymbolId(snapshot, "global::Ord.Caller.appleCaller");
        var markId = ResolveSymbolId(snapshot, "global::Ord.Caller.AnchorMark");

        ContextCapsule Assemble(string anchor, string forSnapshot) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(forSnapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2), store, store);

        Assert.Equal([zedId, alphaId], Assemble(runId, snapshot).DirectCallees.Select(item => item.SymbolId).ToArray());

        var page0 = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(runId), "direct_callees", 2, false, 0, 1);
        var page1 = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(runId), "direct_callees", 2, false, 1, 1);
        Assert.True(page0.HasMore);
        Assert.False(page1.HasMore);
        Assert.Equal([zedId, alphaId],
            page0.Items.Concat(page1.Items).Select(item => item.SymbolId).ToArray());

        var originalCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (var cultureName in new[] { "en-US", "tr-TR" })
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = new CultureInfo(cultureName);
                Assert.Equal([zedId, alphaId], Assemble(runId, snapshot).DirectCallees.Select(item => item.SymbolId).ToArray());
                Assert.Equal([zebraId, appleId], Assemble(markId, snapshot).DirectCallers.Select(item => item.SymbolId).ToArray());
            }
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = originalCulture;
        }

        store.Close();

        WriteFile("Ord", "Caller.cs", """

            namespace Ord;
            public static class Caller
            {
                public static void Run()
                {
                    Targets.Zed();
                    Targets.Alpha();
                }
                public static void ZebraCaller() => AnchorMark();
                public static void appleCaller() => AnchorMark();
                public static void AnchorMark() { }
            }
            """);
        Touch(Path.Combine(TestDir, "src", "Ord", "Caller.cs"));
        var incrementalSnapshot = await RunIncrementalIndexAsync();

        using var incrementalStore = OpenStore(DbPath);
        var incrementalRunId = ResolveSymbolId(incrementalSnapshot, "global::Ord.Caller.Run");
        var incrementalZedId = ResolveSymbolId(incrementalSnapshot, "global::Ord.Targets.Zed");
        var incrementalAlphaId = ResolveSymbolId(incrementalSnapshot, "global::Ord.Targets.Alpha");
        var incrementalCapsule = ContextAssembler.ResolveAndAssemble(incrementalStore, incrementalStore,
            new ContextLookup(incrementalSnapshot, incrementalRunId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2), incrementalStore, incrementalStore);
        Assert.Equal([incrementalZedId, incrementalAlphaId],
            incrementalCapsule.DirectCallees.Select(item => item.SymbolId).ToArray());
    }

    // ── T7 ──────────────────────────────────────────────────────────────

    /// <summary>
    ///     One tier builder that always emits the exact items it was given, so the
    ///     selection boundary can be exercised without an indexed fixture.
    /// </summary>
    private static ContextTierContext ItemContext(params CapsuleItem[] items)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var item in items)
            declarations.Add(item.SymbolId, item.FullyQualifiedName, Enum.Parse<IndexedSymbolKind>(item.Kind), item.Source);
        return new ContextTierContext(new FakeCapsuleEdgeStore([]), declarations, "snap", new SymbolId("T:A", "fake"), 1, false);
    }

    private sealed class FixedTierBuilder(string name, params CapsuleItem[] items) : IContextTierBuilder
    {
        public string Name => name;
        public string InclusionReason => $"Synthetic tier for {name}.";
        public TierBindingScope BindingScope => TierBindingScope.CallerProjects;
        public ContextTierContext Context { get; } = ItemContext(items);

        public IEnumerable<ContextTierCandidate> EnumerateCandidates() =>
            items.Select(static item => new ContextTierCandidate(item.SymbolId, item.EdgeKind, item.Provenance,
                item.InclusionReason, item.Relationship, item.Direct));
    }
}
