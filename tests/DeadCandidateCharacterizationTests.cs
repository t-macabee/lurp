using Lurp.Storage;

namespace Lurp.Tests;

/// <summary>
///     Phase 4 characterization scaffold for the dead-candidate detector
///     (<c>lurp-phases-report.md</c> Phase 2 design, Phase 3 implementation at
///     commit <c>4cb8ae4</c>, Phase 4 verification). Pins the suppression-ladder
///     contract of <see cref="DeadCandidateStore.GetDeadCandidatesPage" />: one
///     <c>reason</c>/<c>status</c> per candidate, batched incoming-edge queries,
///     and the <c>include_public</c>/<c>include_generated</c> toggles.
///     Uses <see cref="IntegrationTestBase" /> (real MSBuild indexing) for natural
///     fixtures, plus direct <c>store.SaveEdges</c> injection to isolate individual
///     weak-provenance ladder branches that no single natural C# construct can
///     produce in isolation from the others (see
///     <see cref="PossibleDispatch_InjectedEdge_IsUncertainDead" />).
/// </summary>
public sealed class DeadCandidateCharacterizationTests : IntegrationTestBase
{
    private static readonly string[] XunitPackageReference = ["xunit@2.9.3"];

    // Compiler-synthesized record members: none may appear as a dead candidate.
    private static readonly string[] RecordSynthesizedMembers =
    [
        "PrintMembers", "Equals", "GetHashCode", "ToString", "{Clone}$", "op_Equality", "op_Inequality", "get_EqualityContract"
    ];

    private static EdgeRecord MakeEdge(string source, string target, string kind, string provenance)
    {
        return new EdgeRecord
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = provenance,
            ExtractorVersion = "0.0.0-injected",
            SourceDocumentPath = "src/TestProject/Injected.cs",
            SourceStartLine = 1,
            SourceStartColumn = 1,
            SourceEndLine = 1,
            SourceEndColumn = 1
        };
    }

    [Fact]
    public async Task ProvedDead_MemberWhoseOnlyIncomingEdgesComeFromItself()
    {
        // D13: a self edge is a fact, but it never makes a member live. Recursive calls itself
        // (a self Calls edge); Looped takes itself as a method group (a self MethodGroupRef).
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Util.cs"] = """
                          namespace TestProject;

                          internal static class Util
                          {
                              internal static int Recursive(int n) => n <= 0 ? 0 : Recursive(n - 1);

                              internal static void Looped() { System.Action again = Looped; }
                          }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var recursiveId = ResolveSymbolId(snapshotId, "global::TestProject.Util.Recursive");
        var loopedId = ResolveSymbolId(snapshotId, "global::TestProject.Util.Looped");

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            foreach (var id in new[] { recursiveId, loopedId })
            {
                var entry = Assert.Single(page.Candidates, c => c.SymbolId == id);
                Assert.Equal(DeadCandidateStatus.ProvedDead, entry.Status);
                Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, entry.Reason);
            }
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ProvedDead_InternalHelper_NoLiveIncoming()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Util.cs"] = """
                          namespace TestProject;

                          internal static class Util
                          {
                              internal static void Helper() { }
                          }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var helperId = ResolveSymbolId(snapshotId, "global::TestProject.Util.Helper");

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var entry = Assert.Single(page.Candidates, c => c.SymbolId == helperId);
            Assert.Equal(DeadCandidateStatus.ProvedDead, entry.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, entry.Reason);
            Assert.Empty(entry.Uncertainties);
            Assert.True(page.DeadCount >= 1);
            Assert.True(page.CandidateCount >= 1);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task NameOfReceiver_IsNotProvedDead()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Holder.cs"] = """
                            namespace TestProject;

                            internal sealed class Holder
                            {
                                public int Value { get; }
                            }

                            internal sealed class Consumer
                            {
                                private readonly Holder _holder = new();

                                public string Name() => nameof(_holder.Value);
                            }
                            """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var fieldId = ResolveSymbolId(snapshotId, "global::TestProject.Consumer._holder");

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            // R147: removing the field breaks compilation, so a nameof receiver is live.
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == fieldId);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task CorruptMetadataJson_ThrowsNamingSymbol()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Util.cs"] = """
                          namespace TestProject;

                          internal static class Util
                          {
                              internal static void Helper() { }
                          }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var helperId = ResolveSymbolId(snapshotId, "global::TestProject.Util.Helper");

        using (var connection = TestDatabase.Open(DbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE snapshot_symbols
                SET metadata_json = @json
                WHERE snapshot_id = @snapshotId AND symbol_id = @symbolId;
                """;
            command.Parameters.AddWithValue("@json", "{not valid json");
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            command.Parameters.AddWithValue("@symbolId", helperId);
            command.ExecuteNonQuery();
        }

        using var store = OpenStore(DbPath);
        try
        {
            // Lurp writes metadata_json itself; a row that does not parse is an extractor
            // or storage bug, so the read fails loudly and names the offending symbol.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null));
            Assert.Contains(helperId, ex.Message);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task NullSpanColumns_NoLocationWithLineZero_KeepsDocumentPathAndMatchesDocumentFilter()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Util.cs"] = """
                          namespace TestProject;

                          internal static class Util
                          {
                              internal static void Helper() { }
                          }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var helperId = ResolveSymbolId(snapshotId, "global::TestProject.Util.Helper");
        const string helperFile = "src/TestProject/Util.cs";

        using (var connection = TestDatabase.Open(DbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE declarations
                SET full_start = NULL, full_end = NULL
                WHERE symbol_id = @symbolId
                  AND document_version_id IN (
                      SELECT document_version_id FROM snapshot_documents WHERE snapshot_id = @snapshotId);
                """;
            command.Parameters.AddWithValue("@symbolId", helperId);
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            command.ExecuteNonQuery();
        }

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var entry = Assert.Single(page.Candidates, c => c.SymbolId == helperId);
            // A declaration without span data has no line mapping: it emits no location
            // (never a placeholder with line 0) but keeps its document membership.
            Assert.Empty(entry.Locations);
            Assert.DoesNotContain(entry.Locations, l => l.StartLine == 0 || l.EndLine == 0);
            Assert.Equal(helperFile, entry.DocumentPath);

            var filtered = store.GetDeadCandidatesPage(snapshotId, null, helperFile, null, false, false, false, 200, null);
            Assert.Contains(filtered.Candidates, c => c.SymbolId == helperId);
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>
    ///     Characterization for the entry-point suppression branch. Before this branch existed,
    ///     the compiler-synthesized top-level-statements entry point method landed in the
    ///     terminal no-incoming-edges branch and read as <c>proved_dead</c> — reproduced live
    ///     against a real solution during the eNoteV2 capability battery
    ///     (2026-08-21) and confirmed here by dedicated repro: nothing in-repo ever calls the
    ///     entry point (only the runtime launcher does), so "no incoming live edges" is
    ///     definitional for this symbol, not evidence of dead code. Program.cs holds only the
    ///     top-level statements — Greeter lives in a separate file — so the document filter
    ///     below isolates exactly the synthesized entry-point method as the sole Method-kind
    ///     candidate declared there.
    /// </summary>
    [Fact]
    public async Task ProcessEntryPoint_TopLevelStatements_IsUncertainNotProvedDead()
    {
        CreateProject("EntryPointProbe",
            new Dictionary<string, string>
            {
                ["Program.cs"] = """
                                  var svc = new EntryPointProbe.Greeter();
                                  svc.Greet();
                                  """,
                ["Greeter.cs"] = """
                                 namespace EntryPointProbe;

                                 public class Greeter
                                 {
                                     public void Greet() => System.Console.WriteLine("hi");
                                 }
                                 """
            },
            msbuildProperties: new Dictionary<string, string> { ["OutputType"] = "Exe" });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, "src/EntryPointProbe/Program.cs", null, false, false, false, 200, null);

            Assert.Equal(2, page.Candidates.Count);

            var methodEntry = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:Program.{Main}$(System.String[])");
            var typeEntry = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:Program");

            Assert.Equal(DeadCandidateStatus.UncertainDead, methodEntry.Status);
            Assert.Equal(DeadCandidateReason.EntryPointConvention, methodEntry.Reason);
            Assert.Single(methodEntry.Uncertainties);

            Assert.Equal(DeadCandidateStatus.UncertainDead, typeEntry.Status);
            Assert.Equal(DeadCandidateReason.EntryPointConvention, typeEntry.Reason);
            Assert.Single(typeEntry.Uncertainties);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ProvedLive_ViaCallsReadsWritesConstructs()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Counter.cs"] = """
                             namespace TestProject;

                             public class Counter
                             {
                                 private int _v;
                                 public int Get() => _v;
                                 public void Set(int x) => _v = x;
                             }

                             public class Consumer
                             {
                                 public int Use() => new Counter().Get();
                                 public void Make() { var c = new Counter(); c.Set(1); }
                             }
                             """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        var counterTypeId = ResolveSymbolId(snapshotId, "global::TestProject.Counter");
        var getId = ResolveSymbolId(snapshotId, "global::TestProject.Counter.Get");
        var fieldId = ResolveSymbolId(snapshotId, "global::TestProject.Counter._v");

        // Sanity: the fixture actually produced the LIVE edges this test relies on.
        Assert.NotEmpty(QueryEdges(snapshotId, nameof(EdgeKind.Reads), Provenance.CompilerProved));
        Assert.NotEmpty(QueryEdges(snapshotId, nameof(EdgeKind.Writes), Provenance.CompilerProved));
        Assert.NotEmpty(QueryEdges(snapshotId, nameof(EdgeKind.Constructs), Provenance.CompilerProved));
        Assert.NotEmpty(QueryEdges(snapshotId, nameof(EdgeKind.Calls), Provenance.CompilerProved));

        using var store = OpenStore(DbPath);
        try
        {
            // include_public=true so a false "alive" verdict can't hide behind the
            // Q1 exclusion — if any of these leaked through as dead they would still
            // show up here as public_surface.
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, true, false, false, 200, null);

            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == counterTypeId);
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == getId);
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == fieldId);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ProjectIdentity_RenamedAndMultiTargeted_SameAnswerAsPlainProject()
    {
        // B18: Three projects with internal attribute-free properties, using different names
        CreateProject("PlainLib", new Dictionary<string, string>
        {
            ["PlainLib.cs"] = """
namespace PlainLib;

internal class PlainLibClass
{
    internal int Value { get; set; }
}
"""
        });
        
        CreateProject("RenamedLib", new Dictionary<string, string>
        {
            ["RenamedLib.cs"] = """
namespace RenamedLib;

internal class RenamedLibClass
{
    internal int Value { get; set; }
}
"""
        }, msbuildProperties: new Dictionary<string, string> { ["AssemblyName"] = "Renamed.Lib" });
        
        CreateProject("MultiLib", new Dictionary<string, string>
        {
            ["MultiLib.cs"] = """
namespace MultiLib;

internal class MultiLibClass
{
    internal int Value { get; set; }
}
"""}, targetFramework: "net9.0;net10.0");

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            // Query once with includePublic = false. The project filter is null:
            // the store matches it exactly against the assembly name, so a renamed project's
            // project name would return an empty page and hide the status check (B18).
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Property", false, false, false, 200, null);

            // Assert all three have the same result
            var plainEntry = Assert.Single(page.Candidates, c => c.SymbolId.Contains("PlainLibClass.Value"));
            var renamedEntry = Assert.Single(page.Candidates, c => c.SymbolId.Contains("RenamedLibClass.Value"));
            var multiEntry = Assert.Single(page.Candidates, c => c.SymbolId.Contains("MultiLibClass.Value"));

            // All should be ProvedDead with NoIncomingLiveEdges reason: an internal
            // attribute-free property is not serialized by convention, so the same
            // answer in all three projects.
            Assert.Equal(DeadCandidateStatus.ProvedDead, plainEntry.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, plainEntry.Reason);

            Assert.Equal(DeadCandidateStatus.ProvedDead, renamedEntry.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, renamedEntry.Reason);

            Assert.Equal(DeadCandidateStatus.ProvedDead, multiEntry.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, multiEntry.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ProjectIdentity_RenamedProject_ProjectLevelBindingRecordMarksCandidatesUnresolved()
    {
        // B18: One renamed project with binding incompleteness record
        CreateProject("RenamedLib2", new Dictionary<string, string>
        {
            ["RenamedLib2.cs"] = """
namespace RenamedLib2;

internal class Helper
{
    internal void HelperMethod() { }
}
"""
        }, msbuildProperties: new Dictionary<string, string> { ["AssemblyName"] = "Renamed.Lib2" });

        var snapshotId = await RunFullIndexAsync(DbPath);
        var helperId = ResolveSymbolId(snapshotId, "global::RenamedLib2.Helper.HelperMethod");

        using var store = OpenStore(DbPath);
        try
        {
            // Insert binding incompleteness record for project level
            store.SaveBindingIncompleteness(snapshotId,
            [
                new BindingIncompletenessRecord("RenamedLib2", null, "unsupported_syntax", 1, "0.0.0")
            ]);

            // Project filter is null: the store matches it exactly against the assembly
            // name, and this project is renamed (B18).
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);

            var entry = Assert.Single(page.Candidates, c => c.SymbolId == helperId);
            Assert.Equal(DeadCandidateStatus.Unresolved, entry.Status);
            Assert.Equal(DeadCandidateReason.BindingIncompleteness, entry.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TestProjectDetection_UsesReferences_NotNames()
    {
        // F14: Test project detection uses references, not names
        CreateProject("Foo.UnitTests", new Dictionary<string, string>
        {
            ["Helper.cs"] = """
namespace Foo.UnitTests;

internal static class Helper
{
    internal static void Unused() { }
}
"""
        }, packageReferences: XunitPackageReference);
        
        CreateProject("Bar.Tests", new Dictionary<string, string>
        {
            ["Helper2.cs"] = """
namespace Bar.Tests;

internal static class Helper2
{
    internal static void Unused() { }
}
"""
        });

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            // Default query (includeTests = false): only Bar.Tests should appear as proved_dead
            var defaultPage = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            var fooUnused = defaultPage.Candidates.FirstOrDefault(c => c.SymbolId.Contains("Foo.UnitTests.Helper.Unused"));
            var barUnused = defaultPage.Candidates.FirstOrDefault(c => c.SymbolId.Contains("Bar.Tests.Helper2.Unused"));
            
            Assert.Null(fooUnused); // Should not appear because it's a test project and includeTests = false
            Assert.NotNull(barUnused); // Should appear because it's not a test project
            Assert.Equal(DeadCandidateStatus.ProvedDead, barUnused.Status);

            // Query with includeTests = true: the test project's entry surfaces as test_harness,
            // while a project whose name merely ends in .Tests stays an ordinary proved_dead candidate.
            var testPage = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, true, 200, null);
            var fooUncertain = Assert.Single(testPage.Candidates, c => c.SymbolId.Contains("Foo.UnitTests.Helper.Unused"));
            var barProved = Assert.Single(testPage.Candidates, c => c.SymbolId.Contains("Bar.Tests.Helper2.Unused"));

            Assert.Equal(DeadCandidateStatus.Uncertain, fooUncertain.Status);
            Assert.Equal(DeadCandidateReason.TestHarness, fooUncertain.Reason);
            Assert.Equal(DeadCandidateStatus.ProvedDead, barProved.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, barProved.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TestProjectDetection_MSTest4AndTUnit_AreTestProjects()
    {
        CreateProject("Checks.MsTest", new Dictionary<string, string>
        {
            ["Helper.cs"] = """
                            namespace Checks.MsTest;

                            internal static class Helper
                            {
                                internal static void Unused() { }
                            }
                            """
        }, packageReferences: ["MSTest.TestFramework@4.5.2"]);

        CreateProject("Checks.TUnit", new Dictionary<string, string>
        {
            ["Helper.cs"] = """
                            namespace Checks.TUnit;

                            internal static class Helper
                            {
                                internal static void Unused() { }
                            }
                            """
        }, packageReferences: ["TUnit.Core@1.78.0"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var defaultPage = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            Assert.DoesNotContain(defaultPage.Candidates, c => c.SymbolId.Contains("Checks.MsTest.Helper.Unused"));
            Assert.DoesNotContain(defaultPage.Candidates, c => c.SymbolId.Contains("Checks.TUnit.Helper.Unused"));

            var testPage = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, true, 200, null);
            var msTestUnused = Assert.Single(testPage.Candidates, c => c.SymbolId.Contains("Checks.MsTest.Helper.Unused"));
            var tunitUnused = Assert.Single(testPage.Candidates, c => c.SymbolId.Contains("Checks.TUnit.Helper.Unused"));

            Assert.Equal(DeadCandidateStatus.Uncertain, msTestUnused.Status);
            Assert.Equal(DeadCandidateReason.TestHarness, msTestUnused.Reason);
            Assert.Equal(DeadCandidateStatus.Uncertain, tunitUnused.Status);
            Assert.Equal(DeadCandidateReason.TestHarness, tunitUnused.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TestHarnessText_NamesNoSingleFramework()
    {
        CreateProject("H.NUnit", new Dictionary<string, string>
        {
            ["Helper.cs"] = """
                            namespace H.NUnit;

                            internal static class Helper
                            {
                                internal static void Unused() { }
                            }
                            """
        }, packageReferences: ["NUnit@5.0.0"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var unusedId = ResolveSymbolId(snapshotId, "global::H.NUnit.Helper.Unused");

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, true, 200, null);
            var entry = Assert.Single(page.Candidates, c => c.SymbolId == unusedId);
            Assert.Equal(DeadCandidateStatus.Uncertain, entry.Status);
            Assert.Equal(DeadCandidateReason.TestHarness, entry.Reason);
            Assert.Equal(
                "Test-project symbol: a test framework may discover or call it by reflection, and no strong LIVE edge reaches it. Verify no production code depends on this member before removing.",
                Assert.Single(entry.Uncertainties).Description);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public void DeadCandidateStore_HasNoHardcodedProjectNameRule()
    {
        AssertStoreSourceHasNoHardcodedProjectName();
    }

    [Fact]
    public async Task ProcessEntryPoint_ExplicitMain_TypeIsUncertain()
    {
        // F13: New test for explicit Main method - type should be UncertainDead, not ProvedDead
        CreateProject("EntryPointProbe", new Dictionary<string, string>
        {
            ["Program.cs"] = """
namespace EntryPointProbe;

internal class Program
{
    static void Main() { }
}
"""
        }, msbuildProperties: new Dictionary<string, string> { ["OutputType"] = "Exe" });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var programTypeId = ResolveSymbolId(snapshotId, "global::EntryPointProbe.Program");
            var mainMethodId = ResolveSymbolId(snapshotId, "global::EntryPointProbe.Program.Main");

            // Project filter is null; the document filter isolates Program.cs (F13).
            var page = store.GetDeadCandidatesPage(snapshotId, null, "src/EntryPointProbe/Program.cs", null, false, false, false, 200, null);

            // Should have exactly two entries: the method and the type
            Assert.Equal(2, page.Candidates.Count);

            var programType = Assert.Single(page.Candidates, c => c.SymbolId == programTypeId);
            var mainMethod = Assert.Single(page.Candidates, c => c.SymbolId == mainMethodId);

            // Both should be UncertainDead with EntryPointConvention
            Assert.Equal(DeadCandidateStatus.UncertainDead, programType.Status);
            Assert.Equal(DeadCandidateReason.EntryPointConvention, programType.Reason);
            Assert.Single(programType.Uncertainties);
            Assert.Equal(DeadCandidateStatus.UncertainDead, mainMethod.Status);
            Assert.Equal(DeadCandidateReason.EntryPointConvention, mainMethod.Reason);
            Assert.Single(mainMethod.Uncertainties);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task PropertyAndEventAccessors_InheritLivenessFromTheirSymbol()
    {
        // B24: Test that property and event accessors inherit liveness from their symbol
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Holder.cs"] = """
namespace TestProject;

internal sealed class Holder
{
    internal int Written { get; private set; }      // setter written, getter read inside Run
    internal int OnlyRead { get; private set; }     // getter read, setter never written
    internal int this[int i] => i;                  // indexer getter read
    internal event System.EventHandler? Ev { add { } remove { } }   // custom accessors are declared
    internal int Weak { get; set; }                 // gets an injected name_candidate edge below
    internal void Run()
    {
        Written = 1;
        System.Console.WriteLine(Written);
        System.Console.WriteLine(OnlyRead);
        System.Console.WriteLine(this[1]);
    }
}
internal static class Entry { internal static void Go() => new Holder().Run(); }
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            // Inject edges to test the inheritance rules
            store.SaveEdges(snapshotId,
            [
                new EdgeRecord
                {
                    SourceSymbolId = "route://injected/writes",
                    TargetSymbolId = ResolveSymbolId(snapshotId, "global::TestProject.Holder.Ev"),
                    Kind = nameof(EdgeKind.Writes),
                    Provenance = Provenance.CompilerProved,
                    ExtractorVersion = "0.0.0-injected",
                    SourceDocumentPath = "src/TestProject/Injected.cs",
                    SourceStartLine = 1,
                    SourceStartColumn = 1,
                    SourceEndLine = 1,
                    SourceEndColumn = 1
                },
                new EdgeRecord
                {
                    SourceSymbolId = "name://injected/candidate",
                    TargetSymbolId = ResolveSymbolId(snapshotId, "global::TestProject.Holder.Weak"),
                    Kind = nameof(EdgeKind.ReflectionNameCandidate),
                    Provenance = Provenance.NameCandidate,
                    ExtractorVersion = "0.0.0-injected",
                    SourceDocumentPath = "src/TestProject/Injected.cs",
                    SourceStartLine = 1,
                    SourceStartColumn = 1,
                    SourceEndLine = 1,
                    SourceEndColumn = 1
                }
            ]);

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);

            // Accessors should NOT be in candidates (they inherit liveness)
            var getWritten = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("get_Written"));
            var setWritten = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("set_Written"));
            var getOnlyRead = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("get_OnlyRead"));
            var getItem = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("get_Item"));
            var addEv = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("add_Ev"));
            var removeEv = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("remove_Ev"));

            Assert.Null(getWritten); // Not in candidates (inherits from Written property)
            Assert.Null(setWritten); // Not in candidates (inherits from Written property)
            Assert.Null(getOnlyRead); // Not in candidates (inherits from OnlyRead property)
            Assert.Null(getItem); // Not in candidates (inherits from indexer)
            Assert.Null(addEv); // Not in candidates (inherits from Ev event)
            Assert.Null(removeEv); // Not in candidates (inherits from Ev event)

            // set_OnlyRead should be ProvedDead (setter whose property is never written)
            var setOnlyRead = Assert.Single(page.Candidates, c => c.SymbolId.Contains("set_OnlyRead"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, setOnlyRead.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, setOnlyRead.Reason);

            // get_Weak should be UncertainDead with NameCandidate (weak inherited edge)
            var getWeak = Assert.Single(page.Candidates, c => c.SymbolId.Contains("get_Weak"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, getWeak.Status);
            Assert.Equal(DeadCandidateReason.NameCandidate, getWeak.Reason);
            Assert.Single(getWeak.Uncertainties); // Should have one uncertainty about the weak inherited edge

            // set_Weak should be ProvedDead (the injected edge is not a Writes edge)
            var setWeak = Assert.Single(page.Candidates, c => c.SymbolId.Contains("set_Weak"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, setWeak.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, setWeak.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ExtensionBlockProperty_ImplementationAccessorInheritsLiveness()
    {
        // B24: the read of t.Len gives Reads to the block property; the implementation
        // accessor on the outer static class must inherit that liveness through
        // associated_symbol, so it is not a candidate.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Text.cs"] = """
                          namespace TestProject;

                          internal sealed class Text { }
                          """,
            ["TextExt.cs"] = """
                             namespace TestProject;

                             public static class TextExt
                             {
                                 extension(Text t)
                                 {
                                     public int Len => 3;
                                 }
                             }
                             """,
            ["UseExt.cs"] = """
                            namespace TestProject;

                            internal static class UseExt { internal static int Go(Text t) => t.Len; }
                            """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", true, false, false, 200, null);

            Assert.DoesNotContain(page.Candidates, c => c.SymbolId.Contains(".get_Len(", StringComparison.Ordinal));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TypeLiveness_InheritsFromMembersAndTypeUses()
    {
        // B25: Test that type liveness inherits from members and type uses
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Helper.cs"] = """
namespace TestProject;

internal static class Helper { internal static void Do() { } }              // static class, called method
internal enum Mode { A, B }                                                 // member A is read
internal class BaseOnly { }
internal interface IMark { }
internal sealed class Derived : BaseOnly, IMark { }                         // constructed; base and interface are used through it
internal sealed class SigOnly { }                                           // used only as a parameter type
internal static class Outer2 { internal static class Inner2 { internal static void Do() { } } }   // nested chain
internal sealed class SelfOnly { internal SelfOnly Next() => this; }        // only its own member refers to it
internal sealed class Truly { }                                              // never used
internal static class Host
{
    internal static void Run(SigOnly s) { Helper.Do(); var m = Mode.A; _ = new Derived(); Outer2.Inner2.Do(); System.Console.WriteLine(m); }
}
public static class Api { public static void Go() => Host.Run(null!); }
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);

            // These types should NOT be in candidates (they have live incoming edges)
            var helperType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.Helper"));
            var modeType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.Mode"));
            var baseOnlyType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.BaseOnly"));
            var iMarkType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.IMark"));
            var derivedType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.Derived"));
            var sigOnlyType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.SigOnly"));
            var outer2Type = page.Candidates.FirstOrDefault(c => c.SymbolId.Split('|')[0] == "T:TestProject.Outer2");
            var inner2Type = page.Candidates.FirstOrDefault(c => c.SymbolId.Split('|')[0] == "T:TestProject.Outer2.Inner2");
            var hostType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.Host"));

            Assert.Null(helperType); // Not in candidates (called by Host.Run)
            Assert.Null(modeType); // Not in candidates (mode.A is read)
            Assert.Null(baseOnlyType); // Not in candidates (used through Derived)
            Assert.Null(iMarkType); // Not in candidates (implemented through Derived)
            Assert.Null(derivedType); // Not in candidates (constructed)
            Assert.Null(sigOnlyType); // Not in candidates (used as parameter)
            Assert.Null(outer2Type); // Not in candidates (Outer2.Inner2.Do is called)
            Assert.Null(inner2Type); // Not in candidates (nested type used through Outer2)
            Assert.Null(hostType); // Not in candidates (Api.Go is called)

            // SelfOnly and Truly should be ProvedDead with NoIncomingLiveEdges
            var selfOnlyType = Assert.Single(page.Candidates, c => c.SymbolId.Contains("T:TestProject.SelfOnly"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, selfOnlyType.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, selfOnlyType.Reason);

            var trulyType = Assert.Single(page.Candidates, c => c.SymbolId.Contains("T:TestProject.Truly"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, trulyType.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, trulyType.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task DelegateParameterType_HasStrongReferenceEdge_NotProvedDead()
    {
        // B54: a type used only as a delegate's parameter type gets a strong References
        // edge from the delegate type, so it must not surface as a proved-dead candidate.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Handler.cs"] = """
                             namespace TestProject;

                             internal class Payload { }
                             internal delegate void Handler(Payload p);
                             internal class Use { internal static void M(Handler h) { } }
                             """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);

            var payloadType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.Payload"));
            Assert.Null(payloadType);
            Assert.Single(page.Candidates, c => c.SymbolId.Contains("T:TestProject.Use"));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task LocalFunctionParameterType_HasStrongReferenceEdge_NotProvedDead()
    {
        // B58: a type used only in a local function's signature gets a strong References
        // edge from the enclosing member, so it must not surface as a proved-dead candidate.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["LocalFunction.cs"] = """
                                   namespace TestProject;

                                   internal class LocalPayload { }
                                   internal class Use
                                   {
                                       internal static void M()
                                       {
                                           static int L(LocalPayload p) => 0;
                                           _ = L(null!);
                                       }
                                   }
                                   internal class Orphan { }
                                   """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);

            var payloadType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.LocalPayload"));
            Assert.Null(payloadType);
            Assert.Single(page.Candidates, c => c.SymbolId.Contains("T:TestProject.Orphan"));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TypedLambdaParameterType_HasStrongReferenceEdge_NotProvedDead()
    {
        // B63: a type named only as an explicitly typed lambda parameter gets a strong References
        // edge from the enclosing member, so it must not surface as a proved-dead candidate.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Lambda.cs"] = """
                            namespace TestProject;

                            internal class HandlerDto { }
                            internal class Orphan { }
                            internal class Host { internal static void Take(System.Delegate d) { } }
                            internal class Use
                            {
                                internal static void M()
                                {
                                    Host.Take((HandlerDto h) => 1);
                                }
                            }
                            """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);

            var dtoType = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("T:TestProject.HandlerDto"));
            Assert.Null(dtoType);
            Assert.Single(page.Candidates, c => c.SymbolId.Contains("T:TestProject.Orphan"));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ExtensionBlockReceiverType_HasStrongReferenceEdge_NotProvedDead()
    {
        // B58: a type used only as a C# 14 extension block receiver gets a strong References
        // edge from the block members, so it must not surface as a proved-dead candidate.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["BlockReceiver.cs"] = """
                                   namespace TestProject;

                                   internal class ReceiverOnly { }
                                   internal static class ReceiverOnlyExtensions
                                   {
                                       extension(ReceiverOnly r)
                                       {
                                           internal int Size() => 0;
                                       }
                                   }
                                   internal class Orphan { }
                                   """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);

            var receiverType = page.Candidates.FirstOrDefault(c => c.SymbolId.Split('|')[0] == "T:TestProject.ReceiverOnly");
            Assert.Null(receiverType);
            Assert.Single(page.Candidates, c => c.SymbolId.Contains("T:TestProject.Orphan"));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TypeLiveness_DeadTypeWithSelfCallingMembersStaysDead()
    {
        // B25: a call from inside the type does not lift the type — the dead type
        // whose members only call each other stays ProvedDead.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Island.cs"] = """
                            namespace TestProject;

                            internal static class Island { internal static void A() => B(); internal static void B() { } }
                            """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);

            var islandType = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:TestProject.Island");
            Assert.Equal(DeadCandidateStatus.ProvedDead, islandType.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, islandType.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TypeLiveness_TypeUsedOnlyByItsOwnMembers_IsProvedDead()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["SelfUsed.cs"] = """
                              namespace TestProject;

                              internal class Singleton
                              {
                                  private static readonly Singleton Instance = new Singleton();
                              }

                              internal class Factory
                              {
                                  internal static Factory Create() => new Factory();
                              }
                              """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var singleton = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:TestProject.Singleton");
            Assert.Equal(DeadCandidateStatus.ProvedDead, singleton.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, singleton.Reason);

            var instance = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "F:TestProject.Singleton.Instance");
            Assert.Equal(DeadCandidateStatus.ProvedDead, instance.Status);

            var factory = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:TestProject.Factory");
            Assert.Equal(DeadCandidateStatus.ProvedDead, factory.Status);

            var create = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Factory.Create");
            Assert.Equal(DeadCandidateStatus.ProvedDead, create.Status);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task AccessorLiveness_OwnPropertyChangedName_IsASelfEdge()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Vm.cs"] = """
                        namespace TestProject;

                        internal class Vm : System.ComponentModel.INotifyPropertyChanged
                        {
                            public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
                            private string _n = "";
                            internal string Name
                            {
                                get => _n;
                                set
                                {
                                    _n = value;
                                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs("Name"));
                                }
                            }
                        }

                        public static class Consumer
                        {
                            public static object Use() => new Vm();
                        }
                        """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var allIds = store.GetSymbolIdsInSnapshot(snapshotId);
            var nameSymbolId = allIds.Single(id => id.Split('|')[0] == "P:TestProject.Vm.Name");
            var setterSymbolId = allIds.Single(id => id.Split('|')[0] == "M:TestProject.Vm.set_Name(System.String)");

            // Precondition: the snapshot has an edge set_Name -> P:Vm.Name so the input reaches D145.
            var incomingToName = store.GetIncomingEdges(snapshotId, nameSymbolId);
            Assert.Contains(incomingToName, e => e.SourceSymbolId == setterSymbolId);

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var name = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "P:TestProject.Vm.Name");
            Assert.Equal(DeadCandidateStatus.ProvedDead, name.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, name.Reason);

            var getter = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Vm.get_Name");
            Assert.Equal(DeadCandidateStatus.ProvedDead, getter.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, getter.Reason);

            var setter = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Vm.set_Name(System.String)");
            Assert.Equal(DeadCandidateStatus.ProvedDead, setter.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, setter.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task PublicSurface_UsesEffectiveAccessibility()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Surface.cs"] = """
                             namespace TestProject;

                             internal class Hidden
                             {
                                 public void PublicButHidden() { }
                                 public Hidden() { }
                                 public int Prop { get; set; }
                                 public int Field;
                                 public event System.Action? Changed { add { } remove { } }
                             }

                             public class Outer
                             {
                                 private class Nested
                                 {
                                     public void NestedPublic() { }
                                     public Nested() { }
                                     public int Value { get; }

                                 }
                             }

                             internal class Over
                             {
                                 public override string ToString() => "x";
                             }

                             public static class Consumer
                             {
                                 public static object Use() => new Hidden();
                             }
                             """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: false, false, false, 200, null);

            var publicButHidden = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Hidden.PublicButHidden");
            Assert.Equal(DeadCandidateStatus.ProvedDead, publicButHidden.Status);
            Assert.Equal("Public", publicButHidden.Accessibility);
            Assert.Equal("Internal", publicButHidden.EffectiveAccessibility);

            var nestedPublic = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Outer.Nested.NestedPublic");
            Assert.Equal(DeadCandidateStatus.ProvedDead, nestedPublic.Status);
            Assert.Equal("Public", nestedPublic.Accessibility);
            Assert.Equal("Private", nestedPublic.EffectiveAccessibility);

            var changed = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "E:TestProject.Hidden.Changed");
            Assert.Equal(DeadCandidateStatus.ProvedDead, changed.Status);

            var addChanged = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Hidden.add_Changed(System.Action)");
            Assert.Equal(DeadCandidateStatus.ProvedDead, addChanged.Status);

            var removeChanged = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Hidden.remove_Changed(System.Action)");
            Assert.Equal(DeadCandidateStatus.ProvedDead, removeChanged.Status);

            foreach (var docId in new[]
                     {
                         "P:TestProject.Hidden.Prop",
                         "M:TestProject.Hidden.get_Prop",
                         "M:TestProject.Hidden.set_Prop(System.Int32)",
                         "F:TestProject.Hidden.Field",
                         "P:TestProject.Outer.Nested.Value",
                         "M:TestProject.Outer.Nested.#ctor"
                     })
            {
                var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == docId);
                Assert.Equal(DeadCandidateStatus.ProvedDead, candidate.Status);
            }

            // Hidden.#ctor is live via Constructs from Consumer.Use.
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Hidden.#ctor");

            // Override of external Object.ToString lands in step 4.
            var overToString = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Over.ToString");
            Assert.Equal(DeadCandidateStatus.UncertainDead, overToString.Status);
            Assert.Equal(DeadCandidateReason.ExternalInterfaceImplementation, overToString.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task InternalsVisibleTo_OutsideTheSnapshot_IsPublicSurface()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Exposed.cs"] = """
                             [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Outside.Consumer")]

                             namespace App;

                             public static class Exposed
                             {
                                 internal static void ForFriend() { }
                                 private static void Hidden() { }
                             }
                             """
        });

        CreateProject("Lib", new Dictionary<string, string>
        {
            ["Kept.cs"] = """
                          namespace Lib;

                          internal static class Kept
                          {
                              internal static void Unused() { }
                          }
                          """
        });
        WriteFile("Lib", "Lib.csproj", """
                                       <Project Sdk="Microsoft.NET.Sdk">
                                         <PropertyGroup>
                                           <TargetFramework>net10.0</TargetFramework>
                                           <ImplicitUsings>enable</ImplicitUsings>
                                           <Nullable>enable</Nullable>
                                         </PropertyGroup>
                                         <ItemGroup>
                                           <InternalsVisibleTo Include="Lib.Tests" />
                                         </ItemGroup>
                                       </Project>
                                       """);

        CreateProject("Lib.Tests", new Dictionary<string, string>
        {
            ["TestStub.cs"] = """
                              namespace Lib.Tests;

                              public static class TestStub { }
                              """
        }, projectReferences: ["Lib"]);

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var pageNoPublic = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: false, false, false, 200, null);
            Assert.DoesNotContain(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Exposed.ForFriend");

            var hidden = Assert.Single(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Exposed.Hidden");
            Assert.Equal(DeadCandidateStatus.ProvedDead, hidden.Status);

            var keptUnused = Assert.Single(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:Lib.Kept.Unused");
            Assert.Equal(DeadCandidateStatus.ProvedDead, keptUnused.Status);

            var pageWithPublic = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: true, false, false, 200, null);
            var forFriend = Assert.Single(pageWithPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Exposed.ForFriend");
            Assert.Equal(DeadCandidateStatus.UncertainDead, forFriend.Status);
            Assert.Equal(DeadCandidateReason.PublicSurface, forFriend.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task InternalsVisibleTo_InsideSnapshot_MatchesCaseInsensitively()
    {
        CreateProject("Lib", new Dictionary<string, string>
        {
            ["Kept.cs"] = """
                          [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("lib.tests")]

                          namespace Lib;

                          internal static class Kept
                          {
                              internal static void Unused() { }
                          }
                          """
        });

        CreateProject("Lib.Tests", new Dictionary<string, string>
        {
            ["TestStub.cs"] = """
                              namespace Lib.Tests;

                              public static class TestStub { }
                              """
        }, projectReferences: ["Lib"]);

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var pageNoPublic = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: false, false, false, 200, null);
            var keptUnused = Assert.Single(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:Lib.Kept.Unused");
            Assert.Equal(DeadCandidateStatus.ProvedDead, keptUnused.Status);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ConventionScan_ModeledScanSite_DoesNotHideItsDocument()
    {
        CreateProject("Di", new Dictionary<string, string>
        {
            ["Scan.cs"] = """
                          using Microsoft.Extensions.DependencyInjection;

                          namespace Di;

                          public static class Setup
                          {
                              public static void Add(IServiceCollection s) =>
                                  s.Scan(x => x.FromAssemblyOf<Svc>().AddClasses().AsImplementedInterfaces().WithScopedLifetime());

                              private static void Unused() { }
                          }

                          public interface ISvc { void Run(); }

                          public class Svc : ISvc
                          {
                              public void Run() { }
                              private void SvcUnused() { }
                          }
                          """
        }, packageReferences: ["Scrutor@4.2.2", "Microsoft.Extensions.DependencyInjection.Abstractions@9.0.0"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            // Precondition: modeled scan of own assembly records a convention_scan row on Scan.cs.
            Assert.Contains(store.GetBindingIncompleteness(snapshotId),
                r => r.Reason == BindingIncompletenessReason.ConventionScan && r.DocumentPath == "src/Di/Scan.cs");

            var pageNoPublic = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: false, false, false, 200, null);

            var setupUnused = Assert.Single(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:Di.Setup.Unused");
            Assert.Equal(DeadCandidateStatus.ProvedDead, setupUnused.Status);

            var svcUnused = Assert.Single(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:Di.Svc.SvcUnused");
            Assert.Equal(DeadCandidateStatus.ProvedDead, svcUnused.Status);

            Assert.DoesNotContain(pageNoPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:Di.Setup.Add(Microsoft.Extensions.DependencyInjection.IServiceCollection)");

            var pageWithPublic = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: true, false, false, 200, null);
            var setupAdd = Assert.Single(pageWithPublic.Candidates, c => c.SymbolId.Split('|')[0] == "M:Di.Setup.Add(Microsoft.Extensions.DependencyInjection.IServiceCollection)");
            Assert.Equal(DeadCandidateStatus.UncertainDead, setupAdd.Status);
            Assert.Equal(DeadCandidateReason.PublicSurface, setupAdd.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ConventionScan_UnmodeledScan_ScopesTheScannedAssemblyTypes()
    {
        CreateProject("Lib", new Dictionary<string, string>
        {
            ["Jobs.cs"] = """
                          namespace Lib;

                          public interface IJob { }

                          internal class Job : IJob
                          {
                              internal Job() { }
                          }

                          public class PublicJob { public PublicJob() { } }

                          internal class Program { public static void Main() { } }

                          internal abstract class AbstractJob { }

                          internal static class Helpers
                          {
                              internal static void H() { }
                          }
                          """
        }, msbuildProperties: new Dictionary<string, string> { ["OutputType"] = "Exe" });

        CreateProject("Di", new Dictionary<string, string>
        {
            ["Program.cs"] = """
                             using Microsoft.Extensions.DependencyInjection;
                             using Lib;

                             namespace Di;

                             public static class Program
                             {
                                 public static void Main(string[] args) => Configure(new ServiceCollection());

                                 private static void Configure(IServiceCollection s) =>
                                     s.Scan(x => x.FromAssemblyOf<IJob>().AddClasses(c => c.AssignableTo<IJob>()).AsImplementedInterfaces());
                             }
                             """
        }, packageReferences: ["Scrutor@4.2.2", "Microsoft.Extensions.DependencyInjection@9.0.0"], projectReferences: ["Lib"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var scanOwnerId = ResolveSymbolId(snapshotId, "global::Di.Program.Configure");
            // Precondition: the snapshot has the placeholder edge owner -> convention:assembly_scan:Lib, ...
            Assert.Contains(store.GetEdges(snapshotId),
                e => e.SourceSymbolId == scanOwnerId &&
                     e.TargetSymbolId.StartsWith($"{GraphNodeIds.AssemblyScanConventionPrefix}Lib", StringComparison.Ordinal));

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: false, false, false, 200, null);

            Assert.DoesNotContain(page.Candidates, c => c.SymbolId.Split('|')[0] is "T:Lib.PublicJob" or "M:Lib.PublicJob.#ctor");
            var publicPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, includePublic: true, false, false, 200, null);
            Assert.Equal(DeadCandidateReason.PublicSurface, Assert.Single(publicPage.Candidates, c => c.SymbolId.Split('|')[0] == "T:Lib.PublicJob").Reason);

            Assert.Equal(DeadCandidateReason.EntryPointConvention, Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:Lib.Program.Main").Reason);

            var job = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:Lib.Job");
            Assert.Equal(DeadCandidateStatus.Unresolved, job.Status);
            Assert.Equal(DeadCandidateReason.BindingIncompleteness, job.Reason);
            Assert.Contains(scanOwnerId, Assert.Single(job.Uncertainties).SymbolIds);

            var jobCtor = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:Lib.Job.#ctor");
            Assert.Equal(DeadCandidateStatus.Unresolved, jobCtor.Status);
            Assert.Equal(DeadCandidateReason.BindingIncompleteness, jobCtor.Reason);
            Assert.Contains(scanOwnerId, Assert.Single(jobCtor.Uncertainties).SymbolIds);

            var abstractJob = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:Lib.AbstractJob");
            Assert.Equal(DeadCandidateStatus.ProvedDead, abstractJob.Status);

            var helpers = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:Lib.Helpers");
            Assert.Equal(DeadCandidateStatus.ProvedDead, helpers.Status);

            var helperH = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:Lib.Helpers.H");
            Assert.Equal(DeadCandidateStatus.ProvedDead, helperH.Status);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task CrossProjectInterfaceAndOverrideMembers_AreWithinTheSnapshot()
    {
        CreateProject("Contracts", new Dictionary<string, string>
        {
            ["Contracts.cs"] = """
                               namespace Contracts;
                               public interface IRunner { void Run(); void Stop(); }
                               public abstract class RunnerBase { public abstract void Reset(); }
                               """
        });
        CreateProject("Impl", new Dictionary<string, string>
        {
            ["Runner.cs"] = """
                            using Contracts;
                            namespace Impl;
                            internal interface IDefaultRunner : IRunner
                            {
                                void IRunner.Stop() { }
                            }
                            internal sealed class Runner : RunnerBase, IRunner, System.IDisposable
                            {
                                public void Run() { }
                                void IRunner.Stop() { }
                                public override void Reset() { }
                                public void Dispose() { }
                            }
                            """
        }, projectReferences: ["Contracts"]);

        var snapshotId = await RunFullIndexAsync(DbPath);
        var defaultStop = ResolveSymbolId(snapshotId, "global::Impl.IDefaultRunner.Stop");
        var run = ResolveSymbolId(snapshotId, "global::Impl.Runner.Run");
        var stop = ResolveSymbolId(snapshotId, "global::Impl.Runner.Stop");
        var reset = ResolveSymbolId(snapshotId, "global::Impl.Runner.Reset");
        var dispose = ResolveSymbolId(snapshotId, "global::Impl.Runner.Dispose");

        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshotId, "Impl", null, "Method", false, false, false, 200, null);
        var stopCandidate = Assert.Single(page.Candidates, c => c.SymbolId == defaultStop);
        Assert.Equal(DeadCandidateStatus.ProvedDead, stopCandidate.Status);
        Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, stopCandidate.Reason);
        var disposeCandidate = Assert.Single(page.Candidates, c => c.SymbolId == dispose);
        Assert.Equal(DeadCandidateStatus.UncertainDead, disposeCandidate.Status);
        Assert.Equal(DeadCandidateReason.ExternalInterfaceImplementation, disposeCandidate.Reason);

        Assert.False(HasExternalMemberFlag(defaultStop));
        Assert.False(HasExternalMemberFlag(run));
        Assert.False(HasExternalMemberFlag(stop));
        Assert.False(HasExternalMemberFlag(reset));
        Assert.True(HasExternalMemberFlag(dispose));

        bool HasExternalMemberFlag(string id)
        {
            var info = Assert.IsType<IndexedSymbolInfo>(store.GetSymbolInfo(id, snapshotId));
            var metadata = SymbolMetadata.Parse(info.MetadataJson, id);
            return SymbolMetadata.IsTrue(metadata, SymbolMetadataKeys.ImplementsExternalMember);
        }
    }

    [Fact]
    public async Task CompilerAndRuntimeCalledMembers_AreNotProvedDead()
    {
        // B26: Test that compiler and runtime called members are not proved dead
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Lifecycle.cs"] = """
namespace TestProject;

internal sealed class Lifecycle { static Lifecycle() { } internal static void Touch() { } }
""",
            ["Bag.cs"] = """
namespace TestProject;

internal sealed class Bag : System.Collections.IEnumerable
{
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
}
""",
            ["Rec.cs"] = """
namespace TestProject;

internal sealed record Rec { internal int A { get; init; } }
""",
            ["Use.cs"] = """
namespace TestProject;

internal static class Use { internal static void Go() { Lifecycle.Touch(); _ = new Bag(); _ = new Rec(); } }
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", true, false, false, 200, null);

            // No entry whose symbol id contains Lifecycle.#cctor (static constructor should not be proved dead)
            var cctor = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("Lifecycle.#cctor"));
            Assert.Null(cctor);

            // The Bag explicit implementation entry should have UncertainDead with external_interface_implementation
            var bagGetEnumerator = page.Candidates.FirstOrDefault(c => c.SymbolId.Contains("System#Collections#IEnumerable#GetEnumerator"));
            Assert.NotNull(bagGetEnumerator);
            Assert.Equal(DeadCandidateStatus.UncertainDead, bagGetEnumerator.Status);
            Assert.Equal("external_interface_implementation", bagGetEnumerator.Reason);

            // No entry for any of the Rec members that are compiler-synthesized
            var recMembers = RecordSynthesizedMembers
                .SelectMany(member => page.Candidates.Where(c => c.SymbolId.Contains($"Rec.{member}")));
            Assert.Empty(recMembers);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task PossibleDispatch_InjectedEdge_IsUncertainDead()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Worker.cs"] = """
                            namespace TestProject;

                            internal class Worker
                            {
                                internal void DoWork() { }
                            }
                            """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var doWorkId = ResolveSymbolId(snapshotId, "global::TestProject.Worker.DoWork");

        using var store = OpenStore(DbPath);
        try
        {
            store.SaveEdges(snapshotId,
            [
                MakeEdge("dispatch://synthetic/interface", doWorkId, nameof(EdgeKind.MayDispatchTo), Provenance.Possible)
            ]);

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
            var entry = Assert.Single(page.Candidates, c => c.SymbolId == doWorkId);
            Assert.Equal(DeadCandidateStatus.UncertainDead, entry.Status);
            Assert.Equal(DeadCandidateReason.PossibleDispatch, entry.Reason);
            Assert.Equal(
                UncertaintyDescriptions.DispatchCandidate(doWorkId, Provenance.Possible),
                Assert.Single(entry.Uncertainties).Description);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ExplicitImplementation_DerivedDeclaredFirst_IsAlive()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Entities.cs"] = """
                              namespace TestProject;

                              internal interface IEntity
                              {
                                  int Id { get; }
                              }

                              internal class A_Derived : A_Base, IEntity
                              {
                              }

                              internal class A_Base : IEntity
                              {
                                  int IEntity.Id => 1;
                              }

                              public static class Caller
                              {
                                  public static int Read()
                                  {
                                      IEntity e = new A_Derived();
                                      return e.Id;
                                  }
                              }
                              """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var allIds = store.GetSymbolIdsInSnapshot(snapshotId);
            var propId = allIds.Single(id => id.Split('|')[0] == "P:TestProject.A_Base.TestProject#IEntity#Id");
            var getterId = allIds.Single(id => id.Split('|')[0] == "M:TestProject.A_Base.TestProject#IEntity#get_Id");

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == propId);
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == getterId);
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>
    ///     Companion to <see cref="PossibleDispatch_InjectedEdge_IsUncertainDead" />:
    ///     proves, on real compiled code with no injected edges, that an inherited
    ///     (non-direct) implicit interface implementation produces exactly one
    ///     MayDispatchTo edge with "possible" provenance, and that
    ///     GetDeadCandidatesPage classifies its target as public_surface rather
    ///     than possible_dispatch — step 5 (public surface) runs ahead of step 8
    ///     whenever the member's effective accessibility is public (D48; if the
    ///     interface were external, step 4 would run first instead).
    /// </summary>
    [Fact]
    public async Task PossibleDispatch_InheritedOnly_SurfacesAsPublicSurface()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Worker.cs"] = """
                            namespace TestProject;

                            public interface IWorker { void DoWork(); }

                            public class WorkerBase
                            {
                                public void DoWork() { }
                            }

                            public class Worker : WorkerBase, IWorker
                            {
                            }
                            """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var doWorkId = ResolveSymbolId(snapshotId, "global::TestProject.WorkerBase.DoWork");

        var dispatch = Assert.Single(QueryEdges(snapshotId, nameof(EdgeKind.MayDispatchTo), Provenance.Possible));
        Assert.Equal(doWorkId, dispatch.TargetSymbolId);
        Assert.DoesNotContain(QueryEdges(snapshotId, nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved),
            e => e.TargetSymbolId == doWorkId);

        using var store = OpenStore(DbPath);
        try
        {
            var defaultPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(defaultPage.Candidates, c => c.SymbolId == doWorkId);

            var publicPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, true, false, false, 200, null);
            var entry = Assert.Single(publicPage.Candidates, c => c.SymbolId == doWorkId);
            Assert.Equal(DeadCandidateStatus.UncertainDead, entry.Status);
            Assert.Equal(DeadCandidateReason.PublicSurface, entry.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task Convention_NameCandidate_RuntimeUnknown_Uncertain()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace TestProject;

                             internal class Targets
                             {
                                 internal void ConventionTarget() { }
                                 internal void NameCandidateTarget() { }
                                 internal void RuntimeUnknownTarget() { }
                             }
                             """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        var conventionId = ResolveSymbolId(snapshotId, "global::TestProject.Targets.ConventionTarget");
        var nameCandidateId = ResolveSymbolId(snapshotId, "global::TestProject.Targets.NameCandidateTarget");
        var runtimeUnknownId = ResolveSymbolId(snapshotId, "global::TestProject.Targets.RuntimeUnknownTarget");

        using var store = OpenStore(DbPath);
        try
        {
            store.SaveEdges(snapshotId,
            [
                MakeEdge("route://synthetic/convention", conventionId, nameof(EdgeKind.Registers),
                    Provenance.Convention),
                MakeEdge("name://synthetic/candidate", nameCandidateId, nameof(EdgeKind.ReflectionNameCandidate),
                    Provenance.NameCandidate),
                MakeEdge("hosted://synthetic/service", runtimeUnknownId, nameof(EdgeKind.Registers),
                    Provenance.RuntimeUnknown)
            ]);

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var conventionEntry = Assert.Single(page.Candidates, c => c.SymbolId == conventionId);
            Assert.Equal(DeadCandidateStatus.UncertainDead, conventionEntry.Status);
            Assert.Equal(DeadCandidateReason.FrameworkConvention, conventionEntry.Reason);
            Assert.Contains("inferred by naming convention", Assert.Single(conventionEntry.Uncertainties).Description);

            var nameCandidateEntry = Assert.Single(page.Candidates, c => c.SymbolId == nameCandidateId);
            Assert.Equal(DeadCandidateStatus.UncertainDead, nameCandidateEntry.Status);
            Assert.Equal(DeadCandidateReason.NameCandidate, nameCandidateEntry.Reason);
            Assert.Contains("matched by name", Assert.Single(nameCandidateEntry.Uncertainties).Description);

            var runtimeUnknownEntry = Assert.Single(page.Candidates, c => c.SymbolId == runtimeUnknownId);
            Assert.Equal(DeadCandidateStatus.Unresolved, runtimeUnknownEntry.Status);
            Assert.Equal(DeadCandidateReason.RuntimeUnknown, runtimeUnknownEntry.Reason);
            Assert.Contains("DeclaredBoundaries.Known", Assert.Single(runtimeUnknownEntry.Uncertainties).Description);
        }
        finally
        {
            store.Close();
        }
    }

    [Theory]
    [InlineData("internal")]
    [InlineData("public")]
    public async Task BindingIncompleteness_Overlap_Unresolved(string accessibility)
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Util.cs"] = $"namespace TestProject;\n\n{accessibility} static class Util\n{{\n    {accessibility} static void Helper() {{ }}\n}}"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var helperId = ResolveSymbolId(snapshotId, "global::TestProject.Util.Helper");
        const string helperFile = "src/TestProject/Util.cs";

        using var store = OpenStore(DbPath);
        try
        {
            // "unsupported_syntax" is one of BindingIncompletenessReason.UnobservableReasons
            // (BindingIncompletenessCollector.cs:30-41) — overlap must force `unresolved`,
            // never `proved_dead`, per the ladder's Q4/binding-incompleteness tier.
            store.SaveBindingIncompleteness(snapshotId,
            [
                new BindingIncompletenessRecord("TestProject", helperFile, "unsupported_syntax", 1, "0.0.0")
            ]);

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var entry = Assert.Single(page.Candidates, c => c.SymbolId == helperId);
            Assert.Equal(DeadCandidateStatus.Unresolved, entry.Status);
            Assert.Equal(DeadCandidateReason.BindingIncompleteness, entry.Reason);
            Assert.NotEqual(DeadCandidateStatus.ProvedDead, entry.Status);
            var uncertainty = Assert.Single(entry.Uncertainties);
            Assert.Contains("could not be completed because the extractor does not support the relevant syntax",
                uncertainty.Description);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task PublicSurface_ExcludedByDefault_FlaggedOnOptIn()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Api.cs"] = """
                         namespace TestProject;

                         public class Api
                         {
                             public void Endpoint() { }
                         }

                         internal class Caller
                         {
                             internal void Use() { }
                         }
                         """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var endpointId = ResolveSymbolId(snapshotId, "global::TestProject.Api.Endpoint");

        using var store = OpenStore(DbPath);
        try
        {
            var defaultPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(defaultPage.Candidates, c => c.SymbolId == endpointId);

            var publicPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, true, false, false, 200, null);
            var entry = Assert.Single(publicPage.Candidates, c => c.SymbolId == endpointId);
            Assert.Equal(DeadCandidateStatus.UncertainDead, entry.Status);
            Assert.Equal(DeadCandidateReason.PublicSurface, entry.Reason);
            Assert.Contains("Public/protected member", Assert.Single(entry.Uncertainties).Description);
            Assert.True(publicPage.UncertainCount >= 1);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task IncludeGenerated_ToggleBehavior()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Gen.g.cs"] = """
                           // <auto-generated/>
                           namespace TestProject;

                           internal class Generated
                           {
                               internal void M() { }
                           }
                           """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var mId = ResolveSymbolId(snapshotId, "global::TestProject.Generated.M");

        using var store = OpenStore(DbPath);
        try
        {
            var defaultPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(defaultPage.Candidates, c => c.SymbolId == mId);

            var generatedPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, true, false, 200, null);
            var entry = Assert.Single(generatedPage.Candidates, c => c.SymbolId == mId);
            Assert.True(entry.IsGenerated);
            Assert.Equal(DeadCandidateStatus.Uncertain, entry.Status);
            Assert.Equal(DeadCandidateReason.GeneratedExcluded, entry.Reason);
            Assert.Contains("no LIVE incoming edge reaches it", Assert.Single(entry.Uncertainties).Description);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task BatchedQuery_NoPerCandidateGetIncomingEdges()
    {
        // Architectural invariant (Q5, lurp-phases-report.md Phase 3): the
        // dead-candidate store must never call IEdgeStore.GetIncomingEdges per
        // candidate — incoming LIVE edges are fetched via one batched
        // `target_symbol_id IN (SELECT value FROM json_each(@symbolIds))` query
        // per page in DeadCandidateStore.FetchIncomingEdgesBatched. Verified two
        // ways: (1) a static source scan below asserts the per-candidate call
        // site does not exist in DeadCandidateStore.cs; (2) a multi-candidate page
        // still returns correct per-candidate results, so the batching isn't
        // silently dropping rows.
        AssertNoPerCandidateGetIncomingEdgesCallSite();

        var files = new Dictionary<string, string>();
        for (var i = 0; i < 12; i++)
            files[$"Dead{i}.cs"] = $$"""
                                     namespace TestProject;

                                     internal class Dead{{i}}
                                     {
                                         internal void Unused() { }
                                     }
                                     """;
        files["Live.cs"] = """
                           namespace TestProject;

                           internal class LiveTarget
                           {
                               internal void Used() { }
                           }

                           internal class Caller
                           {
                               internal void Call() => new LiveTarget().Used();
                           }
                           """;
        CreateProject("TestProject", files);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var usedId = ResolveSymbolId(snapshotId, "global::TestProject.LiveTarget.Used");

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);

            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == usedId);
            for (var i = 0; i < 12; i++)
            {
                var deadId = ResolveSymbolId(snapshotId, $"global::TestProject.Dead{i}.Unused");
                var entry = Assert.Single(page.Candidates, c => c.SymbolId == deadId);
                Assert.Equal(DeadCandidateStatus.ProvedDead, entry.Status);
            }

            Assert.True(page.DeadCount >= 12);
            Assert.Null(page.NextCursor);
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>
    ///     Pins declaration lookup across documents (DeadCandidateStore.FetchDeclarationInfo):
    ///     a partial class declared in two separate documents must report both locations in
    ///     ordinal relative_path order, line-mapped from the per-document blob cache, and a
    ///     generated document's symbol must stay excluded by default and surface as
    ///     generated_excluded when includeGenerated is set.
    /// </summary>
    [Fact]
    public async Task PartialAcrossTwoDocuments_OrderedLocations_AndGeneratedSymbol()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["ZPart.cs"] = """
                           namespace TestProject;

                           internal partial class Widget
                           {
                               internal void FromZPart() { }
                           }
                           """,
            ["APart.cs"] = """
                           namespace TestProject;

                           internal partial class Widget
                           {
                               internal void FromAPart() { }
                           }
                           """,
            ["Gen.g.cs"] = """
                           // <auto-generated/>
                           namespace TestProject;

                           internal class Generated
                           {
                               internal void M() { }
                           }
                           """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var widgetId = ResolveSymbolId(snapshotId, "global::TestProject.Widget");
        var fromAId = ResolveSymbolId(snapshotId, "global::TestProject.Widget.FromAPart");
        var generatedId = ResolveSymbolId(snapshotId, "global::TestProject.Generated.M");

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            // Page order is symbol_id ASC (ordinal).
            var pageIds = page.Candidates.Select(c => c.SymbolId).ToList();
            Assert.Equal(pageIds.OrderBy(id => id, StringComparer.Ordinal).ToList(), pageIds);

            // The partial type carries one declaration per document, ordered by relative_path
            // (APart.cs < ZPart.cs), each with a mapped start line.
            var widget = Assert.Single(page.Candidates, c => c.SymbolId == widgetId);
            Assert.False(widget.IsGenerated);
            Assert.Equal(2, widget.DeclarationCount);
            Assert.Equal(2, widget.Locations.Count);
            Assert.Equal("src/TestProject/APart.cs", widget.Locations[0].DocumentPath);
            Assert.Equal("src/TestProject/ZPart.cs", widget.Locations[1].DocumentPath);
            Assert.Equal("src/TestProject/APart.cs", widget.DocumentPath);
            Assert.Equal(3, widget.Locations[0].StartLine);
            Assert.Equal(3, widget.Locations[1].StartLine);
            Assert.False(widget.Locations[0].IsGenerated);
            Assert.False(widget.Locations[1].IsGenerated);

            var fromA = Assert.Single(page.Candidates, c => c.SymbolId == fromAId);
            Assert.Single(fromA.Locations);
            Assert.Equal("src/TestProject/APart.cs", fromA.Locations[0].DocumentPath);
            Assert.Equal(5, fromA.Locations[0].StartLine);

            // Generated symbols stay out by default and are flagged on opt-in.
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId == generatedId);
            var generatedPage = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, true, false, 200, null);
            var generated = Assert.Single(generatedPage.Candidates, c => c.SymbolId == generatedId);
            Assert.True(generated.IsGenerated);
            Assert.Equal(DeadCandidateStatus.Uncertain, generated.Status);
            Assert.Equal(DeadCandidateReason.GeneratedExcluded, generated.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task MixedPartialType_IsNotGenerated()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Mixed.cs"] = """
                           namespace App;

                           internal partial class Mixed
                           {
                               internal void HandWritten() { }
                           }
                           """,
            ["Mixed.g.cs"] = """
                             namespace App;

                             internal partial class Mixed
                             {
                                 internal void FromGenerated() { }
                             }
                             """
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, includeGenerated: false, false, 200, null);

            var mixed = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "T:App.Mixed");
            Assert.Equal(DeadCandidateStatus.ProvedDead, mixed.Status);
            Assert.False(mixed.IsGenerated);
            Assert.Equal(2, mixed.Locations.Count);
            Assert.Equal("src/App/Mixed.cs", mixed.Locations[0].DocumentPath);
            Assert.False(mixed.Locations[0].IsGenerated);
            Assert.Equal("src/App/Mixed.g.cs", mixed.Locations[1].DocumentPath);
            Assert.True(mixed.Locations[1].IsGenerated);

            var handWritten = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Mixed.HandWritten");
            Assert.Equal(DeadCandidateStatus.ProvedDead, handWritten.Status);

            Assert.DoesNotContain(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Mixed.FromGenerated");

            var withGenerated = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, includeGenerated: true, false, 200, null);
            var fromGenerated = Assert.Single(withGenerated.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Mixed.FromGenerated");
            Assert.Equal(DeadCandidateStatus.Uncertain, fromGenerated.Status);
            Assert.Equal(DeadCandidateReason.GeneratedExcluded, fromGenerated.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>
    ///     B3 step 2a: a C# 14 extension block declares a block member beside its
    ///     implementation on the outer static class. The block method is never
    ///     declared; the compiler-generated marker type is declared and tagged
    ///     is_extension_block, then kept out of the candidate universe. Neither the
    ///     marker type nor a block method is a dead candidate.
    /// </summary>
    [Fact]
    public async Task ExtensionBlock_MarkerTypeAndBlockMethods_AreNotCandidates()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Text.cs"] = """
                          namespace TestProject;

                          public sealed class Text
                          {
                              public string Value { get; set; } = string.Empty;
                          }

                          public static class TextExtensions
                          {
                              extension(Text text)
                              {
                                  public int WordCount() => text.Value.Length;
                              }
                          }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        // The block's marker type is declared and tagged with the metadata key...
        using (var connection = TestDatabase.Open(DbPath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*)
                FROM snapshot_symbols
                WHERE snapshot_id = @snapshotId
                  AND metadata_json LIKE '%is_extension_block%';
                """;
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            Assert.True((long)command.ExecuteScalar()! >= 1);
        }

        using var store = OpenStore(DbPath);
        try
        {
            // ...but neither the marker type nor a block method is a candidate.
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, true, true, true, 200, null);
            Assert.DoesNotContain(page.Candidates, c => c.SymbolId.Contains("<G>$", StringComparison.Ordinal));
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>
    ///     B62: an unused C# 14 extension-block member is a dead candidate, a used one is
    ///     not. The implementation on the outer class is the declared symbol (B3 step 2a);
    ///     Roslyn marks it implicit, so its metadata must not drop it from the universe.
    /// </summary>
    [Fact]
    public async Task ExtensionBlockMembers_UnusedAreCandidates_UsedAreNot()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Text.cs"] = """
                          namespace TestProject;
                          internal sealed class Text { internal string Value = ""; }
                          internal sealed class Plain { internal int Unread => 1; }
                          internal static class TextExt
                          {
                              extension(Text t)
                              {
                                  internal int UnusedMethod() => 0;
                                  internal int UsedMethod() => 1;
                                  internal int UnusedLength => 0;
                                  internal static int UnusedStatic() => 0;
                              }
                          }
                          internal static class Use { internal static int Go(Text t) => t.UsedMethod(); }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, true, true, true, 200, null);

            var unusedMethod = Assert.Single(page.Candidates, c => c.SymbolId.Contains("TextExt.UnusedMethod(", StringComparison.Ordinal));
            Assert.Equal(DeadCandidateStatus.ProvedDead, unusedMethod.Status);

            var unusedStatic = Assert.Single(page.Candidates, c => c.SymbolId.Contains("TextExt.UnusedStatic", StringComparison.Ordinal));
            Assert.Equal(DeadCandidateStatus.ProvedDead, unusedStatic.Status);

            Assert.DoesNotContain(page.Candidates, c => c.SymbolId.Contains("TextExt.UsedMethod(", StringComparison.Ordinal));

            // The block property and its implementation getter must have the same shape
            // as the control property Plain.Unread (B24: an accessor inherits its property).
            Assert.Equal(ShapeOf(page, "Unread"), ShapeOf(page, "UnusedLength"));

            // A block method's marker name never reaches the candidate list.
            Assert.DoesNotContain(page.Candidates,
                c => c.SymbolId.StartsWith("M:", StringComparison.Ordinal) && c.SymbolId.Contains("<G>$", StringComparison.Ordinal));
        }
        finally
        {
            store.Close();
        }
    }

    /// <summary>
    ///     The candidate kinds (property, method, getter, setter) that name <paramref name="member" />.
    /// </summary>
    private static string[] ShapeOf(DeadCandidatePage page, string member)
    {
        return page.Candidates
            .Where(c => c.SymbolId.Contains(member, StringComparison.Ordinal))
            .Select(c => c.SymbolId.Split(':')[0] + (c.SymbolId.Contains("get_", StringComparison.Ordinal) ? ".get" : ""))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
    }

    [Fact]
    public async Task ObjectCreation_CallsTheConstructor()
    {
        // B28: a constructor called through new (plain, target-typed or in a field
        // initializer) and an attribute constructor must not be proved_dead.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Shapes.cs"] = """
namespace TestProject;

internal sealed class Plain
{
    internal Plain(int x) { }
}

internal sealed class Targeted
{
    internal Targeted(int x) { }
}

internal sealed class InField
{
    internal InField(int x) { }
}

internal sealed class FieldHolder
{
    private readonly InField _f = new InField(3);
}

internal sealed class TagAttribute : System.Attribute
{
    internal TagAttribute(string s) { }
}

internal static class Entry
{
    [Tag("x")]
    internal static void Tagged() { }

    internal static void Go()
    {
        _ = new Plain(1);
        Targeted t = new(2);
        _ = new FieldHolder();
        Tagged();
    }
}
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var allIds = store.GetSymbolIdsInSnapshot(snapshotId);
            var ctorIds = new[]
            {
                allIds.Single(id => id.Split('|')[0] == "M:TestProject.Plain.#ctor(System.Int32)"),
                allIds.Single(id => id.Split('|')[0] == "M:TestProject.Targeted.#ctor(System.Int32)"),
                allIds.Single(id => id.Split('|')[0] == "M:TestProject.InField.#ctor(System.Int32)"),
                allIds.Single(id => id.Split('|')[0] == "M:TestProject.TagAttribute.#ctor(System.String)")
            };

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);

            foreach (var ctorId in ctorIds)
                Assert.DoesNotContain(page.Candidates, c => c.SymbolId == ctorId);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task EventUse_MakesTheEventLive()
    {
        // B29: subscribing, unsubscribing and raising an event must give the event a
        // live edge; the custom accessors inherit that liveness.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Events.cs"] = """
namespace TestProject;

internal sealed class Raiser
{
    internal event System.EventHandler? Changed;

    internal void Raise() => Changed?.Invoke(this, System.EventArgs.Empty);
}

internal sealed class CustomHolder
{
    internal event System.EventHandler? Custom { add { } remove { } }
}

internal static class Entry
{
    internal static void Go(Raiser raiser, CustomHolder holder)
    {
        raiser.Changed += Handler;
        raiser.Changed -= Handler;
        holder.Custom += Handler;
        holder.Custom -= Handler;
    }

    private static void Handler(object? sender, System.EventArgs e) { }
}
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var events = store.GetDeadCandidatesPage(snapshotId, null, null, "Event", false, false, false, 200, null);
            Assert.DoesNotContain(events.Candidates,
                c => c.Status == DeadCandidateStatus.ProvedDead
                     && (c.SymbolId.Contains(".Changed") || c.SymbolId.Contains(".Custom")));

            var methods = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            Assert.DoesNotContain(methods.Candidates,
                c => c.Status == DeadCandidateStatus.ProvedDead
                     && (c.SymbolId.Contains(".add_Custom") || c.SymbolId.Contains(".remove_Custom")));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ConstantInDefaultValueOrAttribute_IsLive()
    {
        // B33: constants read only from a parameter default, an attribute argument,
        // an enum member value and an indexer parameter default, plus a method used
        // only as a field-like event initializer, must not be proved_dead.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Roots.cs"] = """
namespace TestProject;

internal static class Holder
{
    internal const int MethodDefault = 3;
    internal const string AttributeArg = "x";
    internal const int EnumSeed = 5;
    internal const int IndexDefault = 7;
}

internal sealed class TagAttribute : System.Attribute
{
    internal TagAttribute(string s) { }
}

internal enum Mode
{
    A = Holder.EnumSeed
}

internal sealed class Indexed
{
    internal int this[int i, int j = Holder.IndexDefault] => i + j;
}

internal static class EventSource
{
    internal static event System.Action? E = Handler;

    internal static void Handler() { }

    internal static void Raise() => E?.Invoke();
}

internal static class Entry
{
    internal static int Use(int v = Holder.MethodDefault) => v;

    [Tag(Holder.AttributeArg)]
    internal static void Tagged() { }

    internal static void Go()
    {
        _ = Use();
        Tagged();
        _ = Mode.A;
        _ = new Indexed()[1];
        _ = new Indexed()[1, 2];
        EventSource.Raise();
    }
}
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var fields = store.GetDeadCandidatesPage(snapshotId, null, null, "Field", false, false, false, 200, null);
            foreach (var constant in new[] { "MethodDefault", "AttributeArg", "EnumSeed", "IndexDefault" })
            {
                var constantId = ResolveSymbolId(snapshotId, $"global::TestProject.Holder.{constant}");
                Assert.DoesNotContain(fields.Candidates, c => c.SymbolId == constantId);
            }

            var handlerId = ResolveSymbolId(snapshotId, "global::TestProject.EventSource.Handler");
            var methods = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            Assert.DoesNotContain(methods.Candidates, c => c.SymbolId == handlerId);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task SerializationConvention_RequiresOptInAttribute()
    {
        // B31 / D53: the serialization convention applies only when a serializer actually
        // opts the non-public member in (DataMember requires [DataContract] on the type).
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Serialized.cs"] = """
namespace TestProject;

[System.Runtime.Serialization.DataContract]
internal sealed class Serialized
{
    internal int Plain { get; set; }

    [System.Text.Json.Serialization.JsonInclude]
    internal int Included { get; set; }

    [System.Runtime.Serialization.DataMember]
    internal int Member { get; set; }

    [System.Runtime.Serialization.DataMember]
    private int _memberField;

    [System.Text.Json.Serialization.JsonPropertyName("n")]
    internal int NamedOnly { get; set; }
}

internal sealed class NoContract
{
    [System.Runtime.Serialization.DataMember]
    private int _dm;

    [System.Runtime.Serialization.DataMember]
    internal int DmProp { get; set; }
}

internal static class Entry
{
    internal static void Go()
    {
        _ = new Serialized();
        _ = new NoContract();
    }
}
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var properties = store.GetDeadCandidatesPage(snapshotId, null, null, "Property", false, false, false, 200, null);

            var plain = Assert.Single(properties.Candidates, c => c.SymbolId.Contains("Serialized.Plain"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, plain.Status);

            var namedOnly = Assert.Single(properties.Candidates, c => c.SymbolId.Contains("Serialized.NamedOnly"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, namedOnly.Status);

            var included = Assert.Single(properties.Candidates, c => c.SymbolId.Contains("Serialized.Included"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, included.Status);
            Assert.Equal(DeadCandidateReason.SerializationConvention, included.Reason);

            var member = Assert.Single(properties.Candidates, c => c.SymbolId.Contains("Serialized.Member"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, member.Status);
            Assert.Equal(DeadCandidateReason.SerializationConvention, member.Reason);

            var dmProp = Assert.Single(properties.Candidates, c => c.SymbolId.Contains("NoContract.DmProp"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, dmProp.Status);

            var methods = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            var getDmProp = Assert.Single(methods.Candidates, c => c.SymbolId.Contains("NoContract.get_DmProp"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, getDmProp.Status);
            var setDmProp = Assert.Single(methods.Candidates, c => c.SymbolId.Contains("NoContract.set_DmProp"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, setDmProp.Status);

            var fields = store.GetDeadCandidatesPage(snapshotId, null, null, "Field", false, false, false, 200, null);
            var memberField = Assert.Single(fields.Candidates, c => c.SymbolId.Contains("Serialized._memberField"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, memberField.Status);
            Assert.Equal(DeadCandidateReason.SerializationConvention, memberField.Reason);

            var dmField = Assert.Single(fields.Candidates, c => c.SymbolId.Contains("NoContract._dm"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, dmField.Status);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task ConventionVerdict_IsSharedByAccessorsAndType()
    {
        // B34: a class that is never created still takes the serialization verdict
        // from its members, and its accessors and type share that verdict.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Serialized.cs"] = """
namespace TestProject;

[System.Runtime.Serialization.DataContract]
internal sealed class Serialized
{
    internal int Plain { get; set; }

    [System.Text.Json.Serialization.JsonInclude]
    internal int Included { get; set; }

    [System.Runtime.Serialization.DataMember]
    internal int Member { get; set; }

    [System.Runtime.Serialization.DataMember]
    private int _memberField;

    [System.Text.Json.Serialization.JsonPropertyName("n")]
    internal int NamedOnly { get; set; }
}
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var properties = store.GetDeadCandidatesPage(snapshotId, null, null, "Property", false, false, false, 200, null);
            var included = Assert.Single(properties.Candidates, c => c.SymbolId.Contains("Serialized.Included"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, included.Status);
            Assert.Equal(DeadCandidateReason.SerializationConvention, included.Reason);

            var methods = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            var getIncluded = Assert.Single(methods.Candidates, c => c.SymbolId.Contains("get_Included"));
            Assert.Equal(included.Status, getIncluded.Status);
            Assert.Equal(included.Reason, getIncluded.Reason);

            var setIncluded = Assert.Single(methods.Candidates, c => c.SymbolId.Contains("set_Included"));
            Assert.Equal(included.Status, setIncluded.Status);
            Assert.Equal(included.Reason, setIncluded.Reason);

            var types = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);
            var type = Assert.Single(types.Candidates, c => c.SymbolId.Contains("T:TestProject.Serialized"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, type.Status);
            Assert.Equal(DeadCandidateReason.SerializationConvention, type.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task EfConvention_CoversFieldsPropertiesAndConstructorsOnly()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Entities.cs"] = """
                              using Microsoft.EntityFrameworkCore;

                              namespace TestProject;

                              internal class Order
                              {
                                  private Order() { }
                                  private int _secret;
                                  private int Hidden { get; set; }
                                  private void Hook() { }
                                  internal int Id { get; set; }
                                  public int ProtectedValue { get; protected set; }
                              }

                              internal class AppDbContext : DbContext
                              {
                                  public DbSet<Order> Orders { get; set; } = null!;
                              }
                              """
        }, packageReferences: ["Microsoft.EntityFrameworkCore@10.0.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var orderId = ResolveSymbolId(snapshotId, "global::TestProject.Order");
            // Precondition: a MapsTo edge targets Order.
            Assert.Contains(store.GetIncomingEdges(snapshotId, orderId), e => e.Kind == nameof(EdgeKind.MapsTo));

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);

            var ctor = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Order.#ctor");
            Assert.DoesNotContain(store.GetIncomingEdges(snapshotId, ctor.SymbolId),
                e => e.Kind == nameof(EdgeKind.Calls) && e.Provenance == Provenance.Convention);
            Assert.Equal(DeadCandidateStatus.UncertainDead, ctor.Status);
            Assert.Equal(DeadCandidateReason.EfConvention, ctor.Reason);

            var secret = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "F:TestProject.Order._secret");
            Assert.Equal(DeadCandidateStatus.UncertainDead, secret.Status);
            Assert.Equal(DeadCandidateReason.EfConvention, secret.Reason);

            var hidden = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "P:TestProject.Order.Hidden");
            Assert.Equal(DeadCandidateStatus.UncertainDead, hidden.Status);
            Assert.Equal(DeadCandidateReason.EfConvention, hidden.Reason);

            var hook = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:TestProject.Order.Hook");
            Assert.Equal(DeadCandidateStatus.ProvedDead, hook.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, hook.Reason);

            const string protectedSetter = "M:TestProject.Order.set_ProtectedValue(System.Int32)";
            var setter = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == protectedSetter);
            Assert.Equal("ProtectedAndInternal", setter.EffectiveAccessibility);
            Assert.Equal(DeadCandidateStatus.UncertainDead, setter.Status);
            Assert.Equal(DeadCandidateReason.EfConvention, setter.Reason);
        }
        finally
        {
            store.Close();
        }
    }

    [Theory]
    [InlineData("set_Id(System.Int32)")]
    [InlineData("set_Quantity(System.Int32)")]
    [InlineData("get_ReadOnlyInCode")]
    [InlineData("set_InternalValue(System.Int32)")]
    public async Task EfConvention_CoversNonPublicPropertyAccessors(string member)
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Entities.cs"] = """
                              using Microsoft.EntityFrameworkCore;

                              namespace TestProject;

                              public class Order
                              {
                                  public int Id { get; private set; }
                                  public int Quantity { get; private init; }
                                  public int ReadOnlyInCode { private get; set; }
                                  public int InternalValue { get; internal set; }
                              }

                              internal class AppDbContext : DbContext
                              {
                                  protected override void OnModelCreating(ModelBuilder mb)
                                  {
                                      mb.Entity<Order>();
                                  }
                              }
                              """
        }, packageReferences: ["Microsoft.EntityFrameworkCore@10.0.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var orderId = ResolveSymbolId(snapshotId, "global::TestProject.Order");
            Assert.Contains(store.GetIncomingEdges(snapshotId, orderId), e => e.Kind == nameof(EdgeKind.MapsTo));

            var methods = store.GetDeadCandidatesPage(snapshotId, null, null, "Method", false, false, false, 200, null);
            var accessor = Assert.Single(methods.Candidates, c => c.SymbolId.Split('|')[0] == $"M:TestProject.Order.{member}");
            Assert.Equal((DeadCandidateStatus.UncertainDead, DeadCandidateReason.EfConvention), (accessor.Status, accessor.Reason));
            Assert.Equal(accessor.SymbolId, Assert.Single(Assert.Single(accessor.Uncertainties).SymbolIds));
        }
        finally
        {
            store.Close();
        }
    }

    [Theory]
    [InlineData("M:TestProject.PaymentBase.set_Version(System.Int32)", DeadCandidateStatus.UncertainDead, DeadCandidateReason.EfConvention)]
    [InlineData("F:TestProject.PaymentBase._secret", DeadCandidateStatus.UncertainDead, DeadCandidateReason.EfConvention)]
    [InlineData("M:TestProject.RootPayment.set_Revision(System.Int32)", DeadCandidateStatus.UncertainDead, DeadCandidateReason.EfConvention)]
    [InlineData("M:TestProject.PaymentBase.#ctor(System.Int32)", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges)]
    [InlineData("M:TestProject.Unmapped.set_Version(System.Int32)", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges)]
    public async Task EfConvention_ChecksMembersOnUnmappedBaseClasses(
        string member, string expectedStatus, string expectedReason)
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Entities.cs"] = """
                              using Microsoft.EntityFrameworkCore;

                              namespace TestProject;

                              public abstract class RootPayment
                              {
                                  public int Revision { get; private set; }
                              }

                              public abstract class PaymentBase : RootPayment
                              {
                                  protected PaymentBase() { }
                                  private PaymentBase(int unused) { }
                                  private int _secret;
                                  public int Version { get; private set; }
                              }

                              public sealed class Payment : PaymentBase
                              {
                                  public int Id { get; set; }
                              }

                              public class Unmapped
                              {
                                  public int Version { get; private set; }
                              }

                              internal class AppDbContext : DbContext
                              {
                                  protected override void OnModelCreating(ModelBuilder mb)
                                  {
                                      mb.Entity<Payment>();
                                  }
                              }
                              """
        }, packageReferences: ["Microsoft.EntityFrameworkCore@10.0.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var paymentId = ResolveSymbolId(snapshotId, "global::TestProject.Payment");
            Assert.Contains(store.GetIncomingEdges(snapshotId, paymentId), e => e.Kind == nameof(EdgeKind.MapsTo));
            foreach (var type in new[] { "PaymentBase", "RootPayment", "Unmapped" })
            {
                var typeId = ResolveSymbolId(snapshotId, $"global::TestProject.{type}");
                Assert.DoesNotContain(store.GetIncomingEdges(snapshotId, typeId), e => e.Kind == nameof(EdgeKind.MapsTo));
            }

            var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
            var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == member);
            Assert.Equal((expectedStatus, expectedReason), (candidate.Status, candidate.Reason));
        }
        finally
        {
            store.Close();
        }
    }

    [Fact]
    public async Task TypeUsedOnlyInBodyOrSignature_IsLive()
    {
        // B30: a type named only inside a body (is, catch, a method type argument)
        // or inside a signature (an array element, a generic argument) must not be
        // proved_dead.
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Uses.cs"] = """
namespace TestProject;

internal sealed class OnlyIsChecked { }

internal sealed class OnlyCaught : System.Exception { }

internal sealed class OnlyGenericArg { }

internal sealed class OnlyArrayElement { }

internal sealed class OnlyListArg { }

internal static class Entry
{
    internal static bool IsCheck(object o) => o is OnlyIsChecked;

    internal static int Catch()
    {
        try
        {
            return 0;
        }
        catch (OnlyCaught)
        {
            return 1;
        }
    }

    internal static int Generic() => System.Array.Empty<OnlyGenericArg>().Length;

    internal static OnlyArrayElement[]? ArrayReturn() => null;

    internal static System.Collections.Generic.List<OnlyListArg>? ListReturn() => null;

    internal static void Go()
    {
        _ = IsCheck(new object());
        _ = Catch();
        _ = Generic();
        _ = ArrayReturn();
        _ = ListReturn();
    }
}
"""
        });

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        try
        {
            var types = store.GetDeadCandidatesPage(snapshotId, null, null, "Type", false, false, false, 200, null);
            foreach (var type in new[] { "OnlyIsChecked", "OnlyCaught", "OnlyGenericArg", "OnlyArrayElement", "OnlyListArg" })
            {
                var typeId = ResolveSymbolId(snapshotId, $"global::TestProject.{type}");
                Assert.DoesNotContain(types.Candidates, c => c.SymbolId == typeId);
            }
        }
        finally
        {
            store.Close();
        }
    }

    private static void AssertNoPerCandidateGetIncomingEdgesCallSite(
        [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));
        var storeFile = Path.Combine(repoRoot, "src", "Storage", "DeadCandidateStore.cs");
        Assert.True(File.Exists(storeFile), $"Could not locate {storeFile} for the batching invariant scan.");
        var source = File.ReadAllText(storeFile);
        Assert.DoesNotContain("GetIncomingEdges(", source);
    }

    private static void AssertStoreSourceHasNoHardcodedProjectName(
        [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));
        var storeFile = Path.Combine(repoRoot, "src", "Storage", "DeadCandidateStore.cs");
        Assert.True(File.Exists(storeFile), $"Could not locate {storeFile} for the project-name-rule scan.");
        var source = File.ReadAllText(storeFile);
        Assert.DoesNotContain("eNote", source);
    }
}
