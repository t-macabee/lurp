using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class Step3ParityTests : IntegrationTestBase
{
    private const string Library = "Lib";
    private const string App = "App";
    private const string Side = "Side";

    private string CleanDbPath => Path.Combine(TestDir, "clean.db");
    private string Workspace => WorkspaceId.Create(TestDir, Path.GetFullPath(SolutionPath)).Value;

    [Fact]
    public async Task MemberSpanTests_MemberAttribution()
    {
        const string source = "public class C { public const int MaxCount = 20; public C() { _ = 1; } }";
        CreateProject(App, new Dictionary<string, string>
        {
            ["C.cs"] = source,
            ["Stable.cs"] = "public class Stable { public int Value => 42; }"
        });
        var before = await RunFullIndexAsync(DbPath);
        WriteFile(App, "C.cs", source.Replace("20", "25", StringComparison.Ordinal)
            .Replace("C() { _ = 1", "C( ) { _ = 2", StringComparison.Ordinal));
        var (after, _, events) = await RunIncrementalAsync();
        Assert.True(events > 0);
        var clean = await RunFullIndexAsync(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, after, CleanDbPath, clean);
        AssertDeadCandidatesEqual(DbPath, after, CleanDbPath, clean);
        using var store = OpenStore(DbPath);
        Assert.Equal(SnapshotBuildStrategies.Incremental, store.LoadSnapshotMetadata(after)!.BuildStrategy);
        var (changes, skipped) = new SemanticDiffer(store, store, store).ComputeDiff(before, after);
        Assert.Equal(0, skipped);
        foreach (var (doc, oldBody, newBody) in new[]
                 {
                     ("M:C.#ctor", "{ _ = 1; }", "{ _ = 2; }"),
                     ("F:C.MaxCount", "= 20", "= 25"),
                     ("T:C", source[15..], "{ public const int MaxCount = 25; public C( ) { _ = 2; } }")
                 })
        {
            var id = Assert.Single(store.GetSymbolIdsInSnapshot(before), s => SymbolId.DocCommentIdOf(s) == doc);
            Assert.Contains(id, store.GetSymbolIdsInSnapshot(after));
            Assert.Equal(oldBody, store.GetSymbolSource(id, before, ViewKind.Body));
            Assert.Equal(newBody, store.GetSymbolSource(id, after, ViewKind.Body));
            Assert.Single(changes, c => c.SymbolId == id && c.ChangeType == ChangeType.BodyOnlyChanged);
        }
        Assert.Equal(5, changes.Count);
        var moved = Assert.Single(changes, c => c.ChangeType == ChangeType.EdgeLocationChanged);
        Assert.Equal("T:C", SymbolId.DocCommentIdOf(moved.SymbolId));
        Assert.Contains("\"end_column\":70", moved.DetailJson);
        Assert.Contains("\"end_column\":71", moved.DetailJson);
        var scalar = Assert.Single(changes, c => c.ChangeType == ChangeType.MetadataChanged);
        Assert.Equal("F:C.MaxCount", SymbolId.DocCommentIdOf(scalar.SymbolId));
        Assert.Equal(changes.Select(c => c.ChangeId).Order(), store.GetSemanticChanges(before, after).Select(c => c.ChangeId).Order());
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegistrationFactTests_RetireOneGrade(bool removeUnknown)
    {
        CreateProject(App, new Dictionary<string, string>
        {
            ["Service.cs"] = "namespace App; public class Service { }",
            ["Known.cs"] = "using Microsoft.Extensions.DependencyInjection; namespace App; public static class Known { public static void Add(IServiceCollection s) => s.AddSingleton<Service>(); }",
            ["Unknown.cs"] = "using Microsoft.Extensions.DependencyInjection; namespace App; public static class Unknown { public static void Add(IServiceCollection s) => s.AddSingleton<Service>(_ => { return new Service(); }); }"
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);
        var before = await RunFullIndexAsync(DbPath);
        using (var initial = OpenStore(DbPath))
            Check(initial, before, true, true);

        DeleteFile(App, removeUnknown ? "Unknown.cs" : "Known.cs");
        var (after, _, events) = await RunIncrementalAsync();
        Assert.True(events > 0);
        Assert.NotEqual(before, after);
        var clean = await RunFullIndexAsync(CleanDbPath);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, after, CleanDbPath, clean);
        AssertDeadCandidatesEqual(DbPath, after, CleanDbPath, clean);
        using var store = OpenStore(DbPath);
        Assert.Equal(SnapshotBuildStrategies.Incremental, store.LoadSnapshotMetadata(after)!.BuildStrategy);
        Check(store, after, removeUnknown, !removeUnknown);
        var full = new SemanticDiffer(store, store, store).ComputeDiff(before, after).Changes;
        Assert.Equal(full.Select(c => c.ChangeId).Order(), store.GetSemanticChanges(before, after).Select(c => c.ChangeId).Order());

        static void Check(SqliteIndexStore db, string id, bool known, bool unknown)
        {
            var rows = db.GetEdgesByKind(id, "Registers");
            var self = Assert.Single(rows, e => e.SourceSymbolId == e.TargetSymbolId);
            Assert.StartsWith("T:App.Service|", self.SourceSymbolId, StringComparison.Ordinal);
            Assert.Equal(known ? "framework_derived" : "runtime_unknown", self.Provenance);
            Assert.Equal(known, rows.Any(e => e.SourceSymbolId != self.SourceSymbolId && e.TargetSymbolId == self.SourceSymbolId));
            var evidence = db.ReadScopedEvidence(id, self.SourceSymbolId, [], false);
            Assert.Equal(unknown, evidence.Edges.Any(e => e.Kind == "Registers" && e.Provenance == "runtime_unknown"));
            var sites = db.GetEdgesAtSites(id, [self], includeGenerated: false).Single().Value;
            Assert.Equal(known, sites.Any(e => e.SourceDocumentPath == "src/App/Known.cs"));
            Assert.Equal(unknown, sites.Any(e => e.SourceDocumentPath == "src/App/Unknown.cs"));
        }
    }

    private void CreateFixture()
    {
        CreateProject(Library, new Dictionary<string, string>
        {
            ["Api.cs"] = """
                namespace Lib;

                public class Api
                {
                    public int Old(int x) => x + 1;
                    public void ToRemove() { }
                    public string Name => "api";
                }
                """,
            ["Diag.cs"] = "namespace Lib; public class LibDiag { public void M() { int unused = 1; } }",
            ["Annotated.cs"] = """
                namespace Lib;

                public class CallbackBase
                {
                    public void OnSerialized() { }
                }

                public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                {
                }
                """
        });
        var csproj = Path.Combine(TestDir, "src", Library, $"{Library}.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace(
            "</Project>",
            """
              <ItemGroup>
                <Compile Include="obj/GenC.cs" />
              </ItemGroup>
            </Project>
            """, StringComparison.Ordinal));
        var objDir = Path.Combine(TestDir, "src", Library, "obj");
        Directory.CreateDirectory(objDir);
        File.WriteAllText(Path.Combine(objDir, "GenC.cs"), """
            namespace Lib;

            public static class GenC
            {
                public static int Hidden() => 3;
            }
            """);

        CreateProject(App, new Dictionary<string, string>
        {
            ["Caller.cs"] = """
                namespace App;

                public class Caller
                {
                    public int Run()
                    {
                        System.Console.WriteLine("probe");
                        System.Func<int, int> twice = x => x * 2;
                        var api = new Lib.Api();
                        return api.Old(twice(2)) + Lib.GenC.Hidden();
                    }
                }
                """,
            ["AppDiag.cs"] = "namespace App; public class AppDiag { public void M() { int unused = 1; } }"
        }, projectReferences: [Library]);

        CreateProject(Side, new Dictionary<string, string>
        {
            ["Side.cs"] = """
                namespace Side;

                public class SideModel
                {
                    public int Value() => 1;
                }
                """,
            ["SideDiag.cs"] = "namespace Side; public class SideDiag { public void M() { int unused = 1; } }",
            ["Extra.cs"] = "namespace Side; public class Extra { public int X() => 1; }"
        });

        RestoreSolution();
    }

    private async Task<(string SnapshotId, CapturingOutputSink Sink, int EventCount)> RunIncrementalAsync(bool force = false)
    {
        using var store = OpenStore(DbPath);
        using var observer = WriteObserver.Attach(store);
        observer.VerifySameConnection(store);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, [], "incremental", false, sink, false, force, CancellationToken.None);
        observer.VerifySameConnection(store);
        var snapshotId = store.GetSelectedLatestSnapshotId(Workspace)
                         ?? throw new InvalidOperationException("No snapshot after incremental index.");
        return (snapshotId, sink, observer.Events.Count);
    }

    private static void CopyDatabase(string source, string destination)
    {
        TestDatabase.Delete(destination);
        using (var connection = TestDatabase.Open(source))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        File.Copy(source, destination, true);
    }

    private static List<string> DeadCandidateFacts(DeadCandidatePage page) =>
    [
        .. page.Candidates
            .Select(c => string.Join("|", c.SymbolId, c.Status, c.Reason))
            .OrderBy(f => f, StringComparer.Ordinal)
    ];

    private static void AssertDeadCandidatesEqual(string dbB, string snapshotB, string dbC, string snapshotC)
    {
        using var storeB = OpenStore(dbB);
        using var storeC = OpenStore(dbC);
        var pageB = storeB.GetDeadCandidatesPage(snapshotB, null, null, null, true, false, false, 500, null);
        var pageC = storeC.GetDeadCandidatesPage(snapshotC, null, null, null, true, false, false, 500, null);
        Assert.Equal(pageC.CandidateCount, pageB.CandidateCount);
        Assert.Equal(pageC.DeadCount, pageB.DeadCount);
        Assert.Equal(pageC.UncertainCount, pageB.UncertainCount);
        Assert.Equal(pageC.UnresolvedCount, pageB.UnresolvedCount);
        Assert.Equal(DeadCandidateFacts(pageC), DeadCandidateFacts(pageB));
    }

    private static string DiagnosticFact(DiagnosticRecord d) =>
        string.Join("|", d.ProjectName, d.DocumentPath ?? "", d.Severity, d.Id, d.Message,
            d.StartLine?.ToString(CultureInfo.InvariantCulture) ?? "", d.StartColumn?.ToString(CultureInfo.InvariantCulture) ?? "",
            d.EndLine?.ToString(CultureInfo.InvariantCulture) ?? "", d.EndColumn?.ToString(CultureInfo.InvariantCulture) ?? "");

    private static Dictionary<string, List<string>> DiagnosticsByProject(string dbPath, string snapshotId)
    {
        using var store = OpenStore(dbPath);
        return store.GetDiagnostics(snapshotId)
            .GroupBy(d => d.ProjectName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(DiagnosticFact).ToList(), StringComparer.Ordinal);
    }

    private static string AnnotationFact(AnnotationRecord a) =>
        string.Join("|", a.SymbolId, a.Kind, a.Value, a.DocumentPath ?? "");

    private static List<string> PagedAnnotationFacts(string dbPath, string snapshotId)
    {
        using var store = OpenStore(dbPath);
        var full = store.GetAnnotations(snapshotId).Select(AnnotationFact).ToList();
        var paged = new List<string>();
        AnnotationCursor? cursor = null;
        var pages = 0;
        do
        {
            var page = store.GetAnnotationsPage(snapshotId, null, null, null, 2, cursor);
            Assert.NotEmpty(page.Items);
            paged.AddRange(page.Items.Select(AnnotationFact));
            cursor = page.NextCursor is null ? null : AnnotationCursor.TryDecode(page.NextCursor);
            pages++;
            Assert.True(pages < 1000, "annotation paging did not terminate");
        } while (cursor != null);
        Assert.Equal(full, paged);
        return paged;
    }

    private static List<string> SourceSearchFacts(string dbPath, string snapshotId, string query)
    {
        using var store = OpenStore(dbPath);
        return [.. store.SearchSource(query, snapshotId, 20)
            .Select(r => string.Join("|", r.DocumentPath, r.Snippet))];
    }

    private static List<string> SymbolSearchFacts(string dbPath, string snapshotId, string query)
    {
        using var store = OpenStore(dbPath);
        return [.. store.SearchSymbolsPage(query, snapshotId, 20, false, null, null).Items
            .Select(r => string.Join("|", r.SymbolId, r.FullyQualifiedName, r.Kind, r.DocCommentId))];
    }

    private static List<string> SemanticFacts(string dbPath, string fromSnapshotId, string toSnapshotId)
    {
        using var store = OpenStore(dbPath);
        return [.. store.GetSemanticChanges(fromSnapshotId, toSnapshotId)
            .Select(c => string.Join("|", c.ChangeType, c.SymbolId, c.DetailJson ?? ""))
            .OrderBy(f => f, StringComparer.Ordinal)];
    }

    private static void AssertSnapshotParity(string dbB, string snapshotB, string dbC, string snapshotC, string label)
    {
        SnapshotAssertions.CompareSnapshotsAreEquivalent(dbB, snapshotB, dbC, snapshotC);
        AssertDeadCandidatesEqual(dbB, snapshotB, dbC, snapshotC);
        var diagB = DiagnosticsByProject(dbB, snapshotB);
        var diagC = DiagnosticsByProject(dbC, snapshotC);
        Assert.Equal(diagC.Keys.Order(StringComparer.Ordinal), diagB.Keys.Order(StringComparer.Ordinal));
        foreach (var project in diagC.Keys)
            Assert.Equal(diagC[project], diagB[project]);
        Assert.Equal(PagedAnnotationFacts(dbC, snapshotC).OrderBy(x => x, StringComparer.Ordinal),
            PagedAnnotationFacts(dbB, snapshotB).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(SourceSearchFacts(dbC, snapshotC, "SideModel").OrderBy(x => x, StringComparer.Ordinal),
            SourceSearchFacts(dbB, snapshotB, "SideModel").OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(SourceSearchFacts(dbC, snapshotC, "Old").OrderBy(x => x, StringComparer.Ordinal),
            SourceSearchFacts(dbB, snapshotB, "Old").OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(SymbolSearchFacts(dbC, snapshotC, "Api").OrderBy(x => x, StringComparer.Ordinal),
            SymbolSearchFacts(dbB, snapshotB, "Api").OrderBy(x => x, StringComparer.Ordinal));
    }

    private async Task VerifyEditAsync(string label, string previousSnapshot, Action mutate, bool force = false, bool expectNoChange = false, string? forcedSnapshotId = null)
    {
        var matchedDb = Path.Combine(TestDir, $"matched-{label}.db");
        CopyDatabase(DbPath, matchedDb);
        mutate();
        var (snapshotB, sink, eventCount) = await RunIncrementalAsync(force);
        Assert.True(eventCount > 0, label);
        if (label == "wide")
        {
            var drops = Step3ScaleFixture.ParseDropSummary(sink.Output.ToString());
            Assert.True(drops["external"] > 0 && drops["excluded_document"] > 0,
                "the widened edit must still drop external and excluded-document endpoints");
        }
        if (force)
        {
            Assert.Equal(forcedSnapshotId, snapshotB);
            Assert.NotEqual(previousSnapshot, snapshotB);
            Assert.Contains("--force given, rebuilding", sink.Stdout, StringComparison.Ordinal);
        }
        else if (expectNoChange)
        {
            Assert.Equal(previousSnapshot, snapshotB);
            Assert.Contains("No changes detected", sink.Stdout, StringComparison.Ordinal);
        }
        else
        {
            Assert.NotEqual(previousSnapshot, snapshotB);
        }

        var cleanDb = Path.Combine(TestDir, $"clean-{label}.db");
        TestDatabase.Delete(cleanDb);
        var snapshotC = await RunFullIndexAsync(cleanDb);
        var snapshotD = await RunFullIndexNoDeleteAsync(matchedDb);
        AssertSnapshotParity(DbPath, snapshotB, cleanDb, snapshotC, label);
        AssertSnapshotParity(DbPath, snapshotB, matchedDb, snapshotD, label);
        if (!expectNoChange)
            Assert.Equal(SemanticFacts(matchedDb, previousSnapshot, snapshotD),
                SemanticFacts(DbPath, previousSnapshot, snapshotB));
    }

    [Fact]
    public async Task SameSourceSameFacts()
    {
        CreateFixture();
        var (snapshotA, sinkA) = await RunFullWithOutputAsync(DbPath);
        var dropsA = Step3ScaleFixture.ParseDropSummary(sinkA.Output.ToString());
        Assert.True(dropsA["external"] > 0, "fixture must drop external endpoints");
        Assert.True(dropsA["excluded_document"] > 0, "fixture must drop excluded-document endpoints");
        using (var storeA = OpenStore(DbPath))
        {
            Assert.Contains(storeA.GetBindingIncompleteness(snapshotA), row => row.Reason == BindingIncompletenessReason.ExcludedDocument);
            Assert.Contains(storeA.GetBindingIncompleteness(snapshotA), row => row.Reason == BindingIncompletenessReason.FilteredExternal);
        }

        await VerifyEditAsync("narrow", snapshotA, () =>
        {
            WriteFile(Side, "Side.cs", """
                namespace Side;

                public class SideModel
                {
                    public int Value() => 2;
                }
                """);
            Touch(Path.Combine(TestDir, "src", Side, "Side.cs"));
        });

        var afterNarrow = (await ReadLatestSnapshotAsync());
        await VerifyEditAsync("add", afterNarrow, () =>
        {
            WriteFile(Side, "Added.cs", "namespace Side; public class Added { public int Y() => 2; }");
            Touch(Path.Combine(TestDir, "src", Side, "Added.cs"));
        });

        var afterAdd = await ReadLatestSnapshotAsync();
        await VerifyEditAsync("delete", afterAdd, () =>
        {
            DeleteFile(Side, "Extra.cs");
        });

        var afterDelete = await ReadLatestSnapshotAsync();
        await VerifyEditAsync("wide", afterDelete, () =>
        {
            WriteFile(Library, "Api.cs", """
                namespace Lib;

                public class Api
                {
                    public int Old(int x) => x + 1;
                    public int New(int x) => x * 2;
                    public string Name => "api";
                }
                """);
            Touch(Path.Combine(TestDir, "src", Library, "Api.cs"));
        });

        var afterWide = await ReadLatestSnapshotAsync();
        using (var store = OpenStore(DbPath))
        {
            Assert.True(CountTimingStep(store, afterWide, SnapshotTimingSteps.ClosureWidened) > 0,
                "the public declaration edit must widen the scope");
        }

        await VerifyEditAsync("noop", afterWide, () => { }, expectNoChange: true);

        var afterNoop = await ReadLatestSnapshotAsync();
        Assert.Equal(afterWide, afterNoop);
        await VerifyEditAsync("forced", afterNoop, () =>
        {
            WriteFile(Library, "Api.cs", """
                namespace Lib;

                public class Api
                {
                    public int Old(int x) => x + 1;
                    public void ToRemove() { }
                    public string Name => "api";
                }
                """);
            Touch(Path.Combine(TestDir, "src", Library, "Api.cs"));
        }, force: true, forcedSnapshotId: afterDelete);

        using var finalStore = OpenStore(DbPath);
        var latest = finalStore.LoadLatestSnapshot();
        Assert.NotNull(latest);
        Assert.True(finalStore.IsSnapshotReadable(latest!.SnapshotId, out var status));
        Assert.Equal(SnapshotStatusValues.Complete, status);
    }

    private async Task<(string SnapshotId, CapturingOutputSink Sink)> RunFullWithOutputAsync(string dbPath)
    {
        TestDatabase.Delete(dbPath);
        using var store = OpenStore(dbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, CancellationToken.None);
        return (store.GetSelectedLatestSnapshotId(Workspace)!, sink);
    }

    private async Task<string> ReadLatestSnapshotAsync()
    {
        using var store = OpenStore(DbPath);
        return store.GetSelectedLatestSnapshotId(Workspace)
               ?? throw new InvalidOperationException("No selected snapshot.");
    }

    private static long CountTimingStep(SqliteIndexStore store, string snapshotId, string step)
    {
        using var connection = WriteObserver.GetStoreConnection(store);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM snapshot_timings WHERE snapshot_id = @s AND step_name = @step;";
        command.Parameters.AddWithValue("@s", snapshotId);
        command.Parameters.AddWithValue("@step", step);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    [Fact]
    public async Task ScopeAndMembership()
    {
        CreateFixture();
        var (snapshotA, sinkA) = await RunFullWithOutputAsync(DbPath);
        var dropsA = Step3ScaleFixture.ParseDropSummary(sinkA.Output.ToString());
        Assert.True(dropsA["external"] > 0 && dropsA["excluded_document"] > 0);
        using (var seed = OpenStore(DbPath))
        {
            seed.SaveBindingIncompleteness(snapshotA,
            [
                new BindingIncompletenessRecord("App", null, "extractor_failure", 1, VersionConstants.ExtractorVersion),
                new BindingIncompletenessRecord("App", "src/App/Caller.cs", BindingIncompletenessReason.FilteredExternal, 2, VersionConstants.ExtractorVersion)
            ]);
        }

        var diagBefore = DiagnosticsByProject(DbPath, snapshotA);
        WriteFile(Side, "Extra.cs", """
            namespace Side;

            public class Extra
            {
                public int X() => 2;
            }
            """);
        Touch(Path.Combine(TestDir, "src", Side, "Extra.cs"));
        var (snapshotB, _, _) = await RunIncrementalAsync();
        Assert.NotEqual(snapshotA, snapshotB);

        using (var store = OpenStore(DbPath))
        {
            var binding = store.GetBindingIncompleteness(snapshotB, "App");
            Assert.Contains(binding, r => r.DocumentPath == null && r.Reason == "extractor_failure" && r.Count == 1);
            Assert.Contains(binding, r => r.DocumentPath == "src/App/Caller.cs" && r.Reason == BindingIncompletenessReason.FilteredExternal && r.Count == 2);
            Assert.Equal(diagBefore["Lib"], DiagnosticsByProject(DbPath, snapshotB)["Lib"]);
            Assert.Equal(diagBefore["App"], DiagnosticsByProject(DbPath, snapshotB)["App"]);
        }

        WriteFile(Side, "Extra.cs", """
            namespace Side;

            public class Extra
            {
                public int X() => 2;
                public int Added() => 3;
            }
            """);
        Touch(Path.Combine(TestDir, "src", Side, "Extra.cs"));
        var (snapshotC, _, _) = await RunIncrementalAsync();
        Assert.NotEqual(snapshotB, snapshotC);
        using (var store = OpenStore(DbPath))
        {
            var addedId = store.GetSymbolIdsInSnapshot(snapshotC)
                .Single(id => store.GetSymbolInfo(id, snapshotC)?.FullyQualifiedName?.EndsWith("Extra.Added", StringComparison.Ordinal) == true);
            Assert.Contains(store.SearchSymbolsPage("Added", snapshotC, 10, false, null, null).Items, s => s.SymbolId == addedId);
            Assert.Contains(store.GetSemanticChanges(snapshotB, snapshotC), c => c.SymbolId == addedId && c.ChangeType == ChangeType.SymbolAdded);
        }

        var (noopSnapshot, noopSink, _) = await RunIncrementalAsync();
        Assert.Equal(snapshotC, noopSnapshot);
        Assert.Contains("No changes detected", noopSink.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("multi-target-partial")]
    [InlineData("renamed-file")]
    [InlineData("deleted-file")]
    [InlineData("shared-project-name")]
    [InlineData("generated-facts")]
    [InlineData("graph-node-retirement")]
    public async Task ScopeAndMembershipCases(string scenario)
    {
        string snapshotA;
        switch (scenario)
        {
            case "multi-target-partial":
                CreateProject("TestProject", new Dictionary<string, string>
                {
                    ["Calc.Part1.cs"] = "namespace TestProject; public partial class Calc { public int FromPartOne() => 1; }",
                    ["Calc.Part2.cs"] = "namespace TestProject; public partial class Calc { public int FromPartTwo() => 2; public int Conditional() => 3; }",
                    ["Annotated.cs"] = """
                        namespace TestProject;

                        public class CallbackBase
                        {
                            public void OnSerialized() { }
                        }

                        public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                        {
                        }
                        """
                }, targetFramework: "net9.0;net10.0");
                RestoreSolution();
                (snapshotA, _) = await RunFullWithOutputAsync(DbPath);
                await VerifyEditAsync(scenario, snapshotA, () =>
                {
                    WriteFile("TestProject", "Calc.Part2.cs", """
                        namespace TestProject;

                        public partial class Calc
                        {
                            public int FromPartTwo() => 2;
                        #if NET10_0
                            public int Conditional() => 3;
                        #endif
                        }
                        """);
                    Touch(Path.Combine(TestDir, "src", "TestProject", "Calc.Part2.cs"));
                });
                break;
            case "renamed-file":
                CreateProject("TestProject", new Dictionary<string, string>
                {
                    ["Calculator.cs"] = "namespace TestProject; public class Calculator { public int Add(int a, int b) => a + b; }",
                    ["Service.cs"] = "namespace TestProject; public class Service { public int Compute(int a, int b) => new Calculator().Add(a, b); }",
                    ["Unrelated.cs"] = "namespace TestProject; public class Unrelated { public void Ping() { } }",
                    ["Annotated.cs"] = """
                        namespace TestProject;

                        public class CallbackBase
                        {
                            public void OnSerialized() { }
                        }

                        public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                        {
                        }
                        """
                });
                (snapshotA, _) = await RunFullWithOutputAsync(DbPath);
                await VerifyEditAsync(scenario, snapshotA, () =>
                {
                    var directory = Path.Combine(TestDir, "src", "TestProject");
                    File.Move(Path.Combine(directory, "Service.cs"), Path.Combine(directory, "ServiceRenamed.cs"));
                    Touch(Path.Combine(directory, "ServiceRenamed.cs"));
                });
                break;
            case "deleted-file":
                CreateProject("TestProject", new Dictionary<string, string>
                {
                    ["Calculator.cs"] = "namespace TestProject; public class Calculator { public int Add(int a, int b) => a + b; }",
                    ["Service.cs"] = "namespace TestProject; public class Service { public int Compute(int a, int b) => new Calculator().Add(a, b); }",
                    ["Unrelated.cs"] = "namespace TestProject; public class Unrelated { public void Ping() { } }",
                    ["Annotated.cs"] = """
                        namespace TestProject;

                        public class CallbackBase
                        {
                            public void OnSerialized() { }
                        }

                        public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                        {
                        }
                        """
                });
                (snapshotA, _) = await RunFullWithOutputAsync(DbPath);
                await VerifyEditAsync(scenario, snapshotA, () => DeleteFile("TestProject", "Service.cs"));
                break;
            case "shared-project-name":
                WriteSharedNameProject("one", "SharedOne", "OneNs");
                WriteSharedNameProject("two", "SharedTwo", "TwoNs");
                CreateProject("Bystander", new Dictionary<string, string>
                {
                    ["Bystander.cs"] = "namespace Bystander; public static class Entry { public static int Run() => 1; }"
                });
                RestoreSolution();
                (snapshotA, _) = await RunFullWithOutputAsync(DbPath);
                await VerifyEditAsync(scenario, snapshotA, () =>
                {
                    WriteFile("one", "Caller.cs", """
                        namespace OneNs;

                        public static class Caller
                        {
                            public static int Run() => Local.Helper();
                            public static int Again() => Local.Helper() + 1;
                        }

                        public static class Local
                        {
                            public static int Helper() => 1;
                        }
                        """);
                    Touch(Path.Combine(TestDir, "src", "one", "Caller.cs"));
                });
                using (var sharedStore = OpenStore(DbPath))
                {
                    var latestShared = sharedStore.GetSelectedLatestSnapshotId(Workspace)!;
                    var ids = sharedStore.GetSymbolIdsInSnapshot(latestShared);
                    Assert.Contains(ids, id => id.StartsWith("M:OneNs.Caller.Again", StringComparison.Ordinal));
                    Assert.Contains(ids, id => id.StartsWith("M:TwoNs.Caller.Run", StringComparison.Ordinal));
                }
                break;
            case "generated-facts":
                CreateProject("TestProject", new Dictionary<string, string>
                {
                    ["Model.cs"] = "namespace TestProject; public class Model { public int Value() => 1; }",
                    ["Gen.cs"] = """
                        // <auto-generated/>
                        namespace TestProject;
                        public static class GenFacts
                        {
                            public static int Hidden() => new Model().Value();
                        }
                        """,
                    ["Use.cs"] = "namespace TestProject; public static class Use { public static int Run() => GenFacts.Hidden(); }",
                    ["Annotated.cs"] = """
                        namespace TestProject;

                        public class CallbackBase
                        {
                            public void OnSerialized() { }
                        }

                        public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                        {
                        }
                        """
                });
                (snapshotA, _) = await RunFullWithOutputAsync(DbPath);
                using (var generatedStore = OpenStore(DbPath))
                {
                    var connection = WriteObserver.GetStoreConnection(generatedStore);
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT dv.is_generated
                        FROM snapshot_documents sd
                        JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
                        JOIN documents d ON d.document_id = dv.document_id
                        WHERE sd.snapshot_id = @snapshotId AND d.relative_path = 'src/TestProject/Gen.cs';
                        """;
                    command.Parameters.AddWithValue("@snapshotId", snapshotA);
                    Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
                }
                await VerifyEditAsync(scenario, snapshotA, () =>
                {
                    WriteFile("TestProject", "Model.cs", "namespace TestProject; public class Model { public int Value() => 2; }");
                    Touch(Path.Combine(TestDir, "src", "TestProject", "Model.cs"));
                });
                using (var afterGeneratedStore = OpenStore(DbPath))
                {
                    var latestGenerated = afterGeneratedStore.GetSelectedLatestSnapshotId(Workspace)!;
                    Assert.Contains(afterGeneratedStore.GetSymbolIdsInSnapshot(latestGenerated),
                        id => id.StartsWith("M:TestProject.GenFacts.Hidden", StringComparison.Ordinal));
                }
                break;
            case "graph-node-retirement":
                CreateProject("App", new Dictionary<string, string>
                {
                    ["ItemsController.cs"] = """
                        using Microsoft.AspNetCore.Mvc;

                        namespace App;

                        [Route("api/[controller]")]
                        public class ItemsController : ControllerBase
                        {
                            [HttpGet("ping")]
                            public int Ping() => 1;
                        }
                        """,
                    ["Annotated.cs"] = """
                        namespace App;

                        public class CallbackBase
                        {
                            public void OnSerialized() { }
                        }

                        public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                        {
                        }
                        """
                }, frameworkReferences: ["Microsoft.AspNetCore.App"]);
                RestoreSolution();
                (snapshotA, _) = await RunFullWithOutputAsync(DbPath);
                Assert.Contains(SnapshotAssertions.ReadSnapshotGraphNodes(DbPath, snapshotA),
                    node => node.StartsWith("route://", StringComparison.Ordinal));
                await VerifyEditAsync(scenario, snapshotA, () =>
                {
                    WriteFile("App", "ItemsController.cs", """
                        using Microsoft.AspNetCore.Mvc;

                        namespace App;

                        public class ItemsController : ControllerBase
                        {
                            public int Ping() => 1;
                        }
                        """);
                    Touch(Path.Combine(TestDir, "src", "App", "ItemsController.cs"));
                });
                using (var retiredStore = OpenStore(DbPath))
                {
                    var latestRetired = retiredStore.GetSelectedLatestSnapshotId(Workspace)!;
                    Assert.DoesNotContain(SnapshotAssertions.ReadSnapshotGraphNodes(DbPath, latestRetired),
                        node => node.StartsWith("route://", StringComparison.Ordinal));
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    private void WriteSharedNameProject(string folder, string assemblyName, string namespaceName)
    {
        var projectDir = Path.Combine(TestDir, "src", folder);
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "SharedName.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <AssemblyName>{assemblyName}</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projectDir, "Caller.cs"), $$"""
            namespace {{namespaceName}};

            public static class Caller
            {
                public static int Run() => Local.Helper();
            }

            public static class Local
            {
                public static int Helper() => 1;
            }
            """);
        File.WriteAllText(Path.Combine(projectDir, "Annotated.cs"), $$"""
            namespace {{namespaceName}};

            public class CallbackBase
            {
                public void OnSerialized() { }
            }

            public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
            {
            }
            """);
        var slnx = File.Exists(SolutionPath) ? File.ReadAllText(SolutionPath) : "<Solution>\n</Solution>";
        File.WriteAllText(SolutionPath, slnx.Replace("</Solution>",
            $"  <Folder Name=\"/{folder}/\">\n    <Project Path=\"src/{folder}/SharedName.csproj\" />\n  </Folder>\n</Solution>", StringComparison.Ordinal));
    }

}
