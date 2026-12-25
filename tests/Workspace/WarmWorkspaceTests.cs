using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Storage;
using Lurp.Tests.Mcp;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using static Lurp.Tests.Mcp.McpReplyReader;
using RoslynDocumentId = Microsoft.CodeAnalysis.DocumentId;

namespace Lurp.Tests.Workspace;

public sealed class WarmWorkspaceTests : IntegrationTestBase
{
    private static async Task<(string SnapshotId, string Output)> IndexAsync(
        string solutionPath,
        string gitRoot,
        string dbPath,
        WarmWorkspaceCache? cache,
        string strategy = "incremental",
        bool force = false,
        bool skipAnalyzers = false,
        IOutputSink? sink = null,
        CancellationToken cancellationToken = default)
    {
        using var store = OpenStore(dbPath);
        var output = sink ?? new CapturingOutputSink();
        await IndexRunner.RunAsync(store, solutionPath, [], strategy, false, output, false, force, skipAnalyzers,
            warmWorkspace: cache, cancellationToken);
        var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(solutionPath)).Value;
        var snapshotId = store.GetSelectedLatestSnapshotId(workspaceId)
                         ?? throw new InvalidOperationException($"No snapshot found in {dbPath}.");
        var text = output is CapturingOutputSink capturing ? capturing.Output.ToString() : "";
        return (snapshotId, text);
    }

    private static async Task AssertSnapshotParityAsync(string solutionPath, string gitRoot, string dbPath, string warmSnapshotId, string directory)
    {
        var cleanDb = Path.Combine(directory, "clean.db");
        var (coldId, _) = await IndexAsync(solutionPath, gitRoot, cleanDb, null, strategy: "full");
        Assert.Equal(warmSnapshotId, coldId);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(dbPath, warmSnapshotId, cleanDb, coldId);
        TestDatabase.Delete(cleanDb);
    }

    private static void PatchCsproj(string caseDir, string projectName, string extraXml)
    {
        var csproj = Path.Combine(caseDir, "src", projectName, $"{projectName}.csproj");
        var text = File.ReadAllText(csproj);
        File.WriteAllText(csproj, text.Replace("</Project>", extraXml + "\n</Project>"));
    }

    private static async Task<(WarmWorkspaceCache Cache, int[] Loads, int[] Disposes)> IndexColdForFallbackAsync(
        string solutionPath, string gitRoot, string dbPath, bool skipAnalyzers = false)
    {
        int[] loads = [0];
        int[] disposes = [0];
        var cache = new WarmWorkspaceCache(loaderFactory: sink =>
        {
            loads[0]++;
            return new WorkspaceLoader(sink, () => disposes[0]++);
        });
        var (_, output) = await IndexAsync(solutionPath, gitRoot, dbPath, cache, strategy: "full", skipAnalyzers: skipAnalyzers);
        Assert.Contains("Loading solution...", output);
        Assert.True(cache.HasCachedWorkspace);
        return (cache, loads, disposes);
    }

    private static async Task<string> AssertColdFallbackAsync(
        string solutionPath, string gitRoot, string dbPath, WarmWorkspaceCache cache, int[] loads, int[] disposes,
        string strategy = "incremental", bool force = false, bool skipAnalyzers = false)
    {
        var (snapshotId, output) = await IndexAsync(solutionPath, gitRoot, dbPath, cache, strategy, force, skipAnalyzers);
        Assert.Contains("Loading solution...", output);
        Assert.DoesNotContain("Workspace reused from warm cache", output);
        Assert.Equal(2, loads[0]);
        Assert.Equal(1, disposes[0]);
        Assert.True(cache.HasCachedWorkspace);
        return snapshotId;
    }

    [Fact]
    public async Task WarmIncremental_InPlaceCsEdit_MatchesColdRebuildByteForByte()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Calculator.cs"] = "namespace Core; public class Calculator { public int Add(int a, int b) => a + b; }",
            ["IService.cs"] = "namespace Core; public interface IService { int Value(); }"
        });
        CreateProject("App", new Dictionary<string, string>
        {
            ["Runner.cs"] = "namespace App; public class Runner { public int Run() => new Core.Calculator().Add(1, 2); }"
        }, projectReferences: ["Core"]);
        RestoreSolution();

        var coldLoads = 0;
        var disposes = 0;
        using var cache = new WarmWorkspaceCache(loaderFactory: sink =>
        {
            coldLoads++;
            return new WorkspaceLoader(sink, () => disposes++);
        });

        var (_, firstOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "full");
        Assert.Contains("Loading solution...", firstOutput);
        Assert.True(cache.HasCachedWorkspace);
        Assert.Equal(1, coldLoads);

        var calculatorPath = Path.Combine(TestDir, "src", "Core", "Calculator.cs");
        File.WriteAllText(calculatorPath,
            "namespace Core; public class Calculator { public int Add(int a, int b) => a + b; public int Multiply(int a, int b) => a * b; }",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var (warmSnapshotId, secondOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "incremental");
        Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", secondOutput);
        Assert.DoesNotContain("Loading solution...", secondOutput);
        Assert.Equal(1, coldLoads);

        WriteFile("App", "Runner.cs",
            "namespace App; public class Runner { public int Run() => new Core.Calculator().Multiply(2, 3); }");
        var (finalWarmId, thirdOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "incremental");
        Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", thirdOutput);
        Assert.DoesNotContain("Loading solution...", thirdOutput);
        Assert.Equal(1, coldLoads);
        Assert.True(cache.HasCachedWorkspace);

        await AssertSnapshotParityAsync(SolutionPath, TestDir, DbPath, finalWarmId, TestDir);
    }

    [Fact]
    public async Task WarmIncremental_SourceGeneratorEdit_MatchesColdRebuildByteForByte()
    {
        CreateProject("GenProj", new Dictionary<string, string>
        {
            ["Matcher.cs"] = """
                using System.Text.RegularExpressions;
                namespace GenProj;
                public partial class Matcher
                {
                    [GeneratedRegex("alpha")]
                    public static partial Regex Pattern();
                }
                """
        });
        RestoreSolution();

        using var cache = new WarmWorkspaceCache();
        var (_, firstOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "full");
        Assert.Contains("Loading solution...", firstOutput);
        Assert.True(cache.HasCachedWorkspace);
        using (var store = OpenStore(DbPath))
        {
            Assert.Contains(store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys,
                path => path.Contains("RegexGenerator.g.cs", StringComparison.OrdinalIgnoreCase));
        }

        WriteFile("GenProj", "Matcher.cs", """
            using System.Text.RegularExpressions;
            namespace GenProj;
            public partial class Matcher
            {
                [GeneratedRegex("alpha_[0-9]+")]
                public static partial Regex Pattern();
            }
            """);
        var (warmSnapshotId, secondOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "incremental");
        Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", secondOutput);
        Assert.DoesNotContain("Loading solution...", secondOutput);

        await AssertSnapshotParityAsync(SolutionPath, TestDir, DbPath, warmSnapshotId, TestDir);
    }

    [Fact]
    public async Task WarmIncremental_MultiTargetAndLinkedCsEdit_UpdatesEveryDocumentId()
    {
        CreateProject("ProjA", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace ProjA; public class A {}"
        }, msbuildProperties: new Dictionary<string, string> { ["DefineConstants"] = "MODE_A" });
        CreateProject("ProjB", new Dictionary<string, string>
        {
            ["B.cs"] = "namespace ProjB; public class B {}"
        }, msbuildProperties: new Dictionary<string, string> { ["DefineConstants"] = "MODE_B" });
        var sharedDir = Path.Combine(TestDir, "Shared");
        Directory.CreateDirectory(sharedDir);
        var sharedPath = Path.Combine(sharedDir, "SharedHelper.cs");
        File.WriteAllText(sharedPath, """
            namespace Shared;
            public static class SharedHelper
            {
            #if MODE_A
                public static string Mode() => "A";
                public static int OnlyA() => 1;
            #else
                public static string Mode() => "B";
                public static int OnlyB() => 2;
            #endif
            }
            """);
        var linkedItem = "  <ItemGroup><Compile Include=\"..\\..\\Shared\\SharedHelper.cs\" Link=\"SharedHelper.cs\" /></ItemGroup>";
        PatchCsproj(TestDir, "ProjA", linkedItem);
        PatchCsproj(TestDir, "ProjB", linkedItem);
        RestoreSolution();

        using var cache = new WarmWorkspaceCache();
        var (_, firstOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "full");
        Assert.Contains("Loading solution...", firstOutput);
        Assert.True(cache.HasCachedWorkspace);

        File.WriteAllText(sharedPath, """
            namespace Shared;
            public static class SharedHelper
            {
            #if MODE_A
                public static string Mode() => "A";
                public static int RenamedA() => 3;
            #else
                public static string Mode() => "B";
                public static int RenamedB() => 4;
            #endif
            }
            """);
        var (warmSnapshotId, secondOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "incremental");
        Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", secondOutput);
        Assert.DoesNotContain("Loading solution...", secondOutput);

        using (var store = OpenStore(DbPath))
        {
            var fqns = store.GetSymbolIdsInSnapshot(warmSnapshotId)
                .Select(id => store.GetSymbolInfo(id, warmSnapshotId)?.FullyQualifiedName)
                .OfType<string>()
                .ToList();
            Assert.Contains(fqns, fqn => fqn.EndsWith(".RenamedA", StringComparison.Ordinal));
            Assert.Contains(fqns, fqn => fqn.EndsWith(".RenamedB", StringComparison.Ordinal));
        }

        await AssertSnapshotParityAsync(SolutionPath, TestDir, DbPath, warmSnapshotId, TestDir);
    }

    [Fact]
    public async Task WarmIncremental_TrueMultiTargetCsEdit_MatchesColdRebuild()
    {
        CreateProject("MultiTfm", new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                namespace MultiTfm;
                public static class Shared
                {
                #if NET9_0
                    public static string Mode() => "net9";
                #else
                    public static string Mode() => "net10";
                #endif
                }
                """
        }, targetFramework: "net9.0;net10.0");
        RestoreSolution();

        using var cache = new WarmWorkspaceCache();
        var (_, firstOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "full");
        Assert.Contains("Loading solution...", firstOutput);
        Assert.True(cache.HasCachedWorkspace);

        WriteFile("MultiTfm", "Shared.cs", """
            namespace MultiTfm;
            public static class Shared
            {
            #if NET9_0
                public static string Mode() => "net9-edited";
            #else
                public static string Mode() => "net10-edited";
            #endif
            }
            """);
        var (warmSnapshotId, secondOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, cache, strategy: "incremental");
        Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", secondOutput);
        Assert.DoesNotContain("Loading solution...", secondOutput);

        await AssertSnapshotParityAsync(SolutionPath, TestDir, DbPath, warmSnapshotId, TestDir);
    }

    [Theory]
    [InlineData(".slnx")]
    [InlineData("Directory.Build.props")]
    [InlineData("global.json")]
    [InlineData(".globalconfig")]
    public async Task WarmCache_RootBuildInputChange_ForcesColdReloadAndEvicts(string fileName)
    {
        var caseDir = Path.Combine(TestDir, fileName.Replace('.', '_'));
        var sln = Path.Combine(caseDir, "Test.slnx");
        var db = Path.Combine(caseDir, "index.db");
        WriteSolution(caseDir, "Core", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
        });
        TestProcess.RestoreSolution(sln);
        var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
        using (cache)
        {
            var path = fileName == ".slnx" ? sln : Path.Combine(caseDir, fileName);
            var content = fileName switch
            {
                ".slnx" => File.ReadAllText(path).Replace("</Solution>", "  <!-- build input change -->\n</Solution>", StringComparison.Ordinal),
                "Directory.Build.props" => "<Project></Project>",
                "global.json" => "{}",
                ".globalconfig" => "is_global = true\n",
                _ => throw new InvalidOperationException(fileName)
            };
            File.WriteAllText(path, content);
            var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
            await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
            TestDatabase.DeleteSolutionCache(sln);
        }
    }

    [Fact]
    public async Task WarmCache_StructuralAndNonCsChanges_ForceColdReloadAndEvict()
    {
        {
            var caseDir = Path.Combine(TestDir, "csproj-edit");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                PatchCsproj(caseDir, "Core", "  <PropertyGroup><Nullable>disable</Nullable></PropertyGroup>");
                TestProcess.RestoreSolution(sln);
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "added-cs");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                File.WriteAllText(Path.Combine(caseDir, "src", "Core", "Added.cs"),
                    "namespace Core; public class Added { public int N() => 2; }");
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "deleted-cs");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }",
                ["Extra.cs"] = "namespace Core; public class Extra { public int X() => 2; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                TestFiles.DeleteFile(Path.Combine(caseDir, "src", "Core", "Extra.cs"));
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "editorconfig");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                File.WriteAllText(Path.Combine(caseDir, ".editorconfig"), "root = true\n[*.cs]\nindent_size = 4\n");
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "additional-files");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            PatchCsproj(caseDir, "Core", "  <ItemGroup><AdditionalFiles Include=\"Inputs\\Data.txt\" /></ItemGroup>");
            var inputsDir = Path.Combine(caseDir, "src", "Core", "Inputs");
            Directory.CreateDirectory(inputsDir);
            File.WriteAllText(Path.Combine(inputsDir, "Data.txt"), "first");
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                File.WriteAllText(Path.Combine(inputsDir, "Data.txt"), "second");
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "razor-file");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                File.WriteAllText(Path.Combine(caseDir, "src", "Core", "Component.razor"), "<div></div>");
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "full-force");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes, strategy: "full", force: true);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "analyzers-flip");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db, skipAnalyzers: true);
            using (cache)
            {
                var id = await AssertColdFallbackAsync(sln, caseDir, db, cache, loads, disposes, skipAnalyzers: false);
                await AssertSnapshotParityAsync(sln, caseDir, db, id, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }

        {
            var caseDir = Path.Combine(TestDir, "compile-remove");
            var sln = Path.Combine(caseDir, "Test.slnx");
            var db = Path.Combine(caseDir, "index.db");
            WriteSolution(caseDir, "Core", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace Core; public class A { public int M() => 1; }"
            });
            PatchCsproj(caseDir, "Core", "  <ItemGroup><Compile Remove=\"Ignored\\**\\*.cs\" /></ItemGroup>");
            var ignoredDir = Path.Combine(caseDir, "src", "Core", "Ignored");
            Directory.CreateDirectory(ignoredDir);
            File.WriteAllText(Path.Combine(ignoredDir, "Scratch.cs"), "namespace Core; public class Scratch {}");
            TestProcess.RestoreSolution(sln);
            var (cache, loads, disposes) = await IndexColdForFallbackAsync(sln, caseDir, db);
            using (cache)
            {
                File.WriteAllText(Path.Combine(caseDir, "src", "Core", "A.cs"),
                    "namespace Core; public class A { public int M() => 5; }");
                var (warmId, output) = await IndexAsync(sln, caseDir, db, cache, strategy: "incremental");
                Assert.Contains("Workspace reused from warm cache (updated 1 file(s)).", output);
                Assert.DoesNotContain("Loading solution...", output);
                Assert.Equal(1, loads[0]);
                Assert.Equal(0, disposes[0]);
                await AssertSnapshotParityAsync(sln, caseDir, db, warmId, caseDir);
                TestDatabase.DeleteSolutionCache(sln);
            }
        }
    }

    private (WarmWorkspaceEntry Entry, AdhocWorkspace Workspace) CreateSyntheticEntry(Action onDisposed)
    {
        var csPath = Path.Combine(TestDir, "A.cs");
        File.WriteAllText(csPath, "namespace P; public class A {}");
        var solutionPath = Path.Combine(TestDir, "Test.slnx");
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = RoslynDocumentId.CreateNewId(projectId);
        var projectInfo = ProjectInfo.Create(projectId, VersionStamp.Create(), "P", "P", LanguageNames.CSharp,
            documents: [DocumentInfo.Create(documentId, "A.cs", loader: TextLoader.From(
                TextAndVersion.Create(SourceText.From("namespace P; public class A {}"), VersionStamp.Create(), csPath)), filePath: csPath)]);
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), solutionPath, [projectInfo]));
        var solution = workspace.CurrentSolution;
        var workspaceInfo = new WorkspaceInfo(solution, TestDir, new CapturingOutputSink());
        var loader = new WorkspaceLoader((_, _) => Task.FromResult(solution), new CapturingOutputSink(), onDisposed: onDisposed);
        var canonical = PathIdentity.CanonicalKey(solutionPath);
        var entry = WarmWorkspaceEntry.TryCreate(
            loader, canonical, TestDir, skipAnalyzers: true, solution, workspaceInfo,
            new Dictionary<string, string>(PathNormalizer.PathComparer), new Dictionary<string, int>(), [], CancellationToken.None);
        Assert.NotNull(entry);
        return (entry!, workspace);
    }

    [Fact]
    public void IdleEviction_TimerDisposesCachedLoaderOnce_ReArmsOnEarlyFire_AndNextRunLoadsCold()
    {
        var clock = new ManualTimeProvider();
        var disposeCount = 0;
        using var cache = new WarmWorkspaceCache(clock, TimeSpan.FromMinutes(5), sink => new WorkspaceLoader(sink, () => disposeCount++));
        var (entry, workspace) = CreateSyntheticEntry(() => disposeCount++);
        using var _ = workspace;
        var canonical = entry.CanonicalSolutionPath;

        var lease = cache.AcquireLease(canonical, true, false);
        lease.CommitNewEntry(entry);
        lease.Dispose();
        Assert.True(cache.HasCachedWorkspace);
        Assert.Equal(0, disposeCount);

        clock.Advance(TimeSpan.FromMinutes(4.9));
        Assert.True(cache.HasCachedWorkspace);
        Assert.Equal(0, disposeCount);

        clock.FireArmedTimersEarly();
        Assert.True(cache.HasCachedWorkspace);
        Assert.Equal(0, disposeCount);

        clock.Advance(TimeSpan.FromMinutes(0.2));
        Assert.False(cache.HasCachedWorkspace);
        Assert.Equal(1, disposeCount);

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, disposeCount);

        using var next = cache.AcquireLease(canonical, true, false);
        Assert.Null(next.Entry);
    }

    [Fact]
    public void IdleEviction_DoesNotEvictWhileLeaseIsActive_AndResetsOnNoOpTouch()
    {
        var clock = new ManualTimeProvider();
        var disposeCount = 0;
        using var cache = new WarmWorkspaceCache(clock, TimeSpan.FromMinutes(5), sink => new WorkspaceLoader(sink, () => disposeCount++));
        var (entry, workspace) = CreateSyntheticEntry(() => disposeCount++);
        using var _ = workspace;
        var canonical = entry.CanonicalSolutionPath;

        var lease = cache.AcquireLease(canonical, true, false);
        lease.CommitNewEntry(entry);
        lease.Dispose();

        clock.Advance(TimeSpan.FromMinutes(4));
        cache.TouchIfCached(canonical, true);
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(cache.HasCachedWorkspace);
        Assert.Equal(0, disposeCount);

        var activeLease = cache.AcquireLease(canonical, true, false);
        Assert.NotNull(activeLease.Entry);
        Assert.True(cache.HasActiveLease);
        Assert.False(cache.HasCachedWorkspace);
        clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(0, disposeCount);

        activeLease.CommitWarmUpdate(entry.Solution, []);
        activeLease.Dispose();
        Assert.False(cache.HasActiveLease);
        Assert.True(cache.HasCachedWorkspace);
        Assert.Equal(0, disposeCount);

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(cache.HasCachedWorkspace);
        Assert.Equal(1, disposeCount);
    }

    [Fact]
    public async Task WarmRun_FailureOrCancellation_EvictsAndDisposesWorkspace()
    {
        {
            var disposeCount = 0;
            using var cache = new WarmWorkspaceCache(loaderFactory: sink => new WorkspaceLoader(sink, () => disposeCount++));
            var (entry, workspace) = CreateSyntheticEntry(() => disposeCount++);
            using var ws = workspace;
            var seedLease = cache.AcquireLease(entry.CanonicalSolutionPath, true, false);
            seedLease.CommitNewEntry(entry);
            seedLease.Dispose();
            Assert.True(cache.HasCachedWorkspace);

            var borrowed = cache.AcquireLease(entry.CanonicalSolutionPath, true, false);
            Assert.NotNull(borrowed.Entry);
            borrowed.Dispose();
            Assert.False(cache.HasCachedWorkspace);
            Assert.Equal(1, disposeCount);
        }

        {
            CreateProject("CancelProj", new Dictionary<string, string>
            {
                ["A.cs"] = "namespace CancelProj; public class A { public int M() => 1; }"
            });
            RestoreSolution();
            using var warm = new WarmWorkspaceCache(loaderFactory: sink => new WorkspaceLoader(sink));
            var (_, firstOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, warm, strategy: "full");
            Assert.Contains("Loading solution...", firstOutput);
            Assert.True(warm.HasCachedWorkspace);

            WriteFile("CancelProj", "A.cs", "namespace CancelProj; public class A { public int M() => 2; }");
            using var cts = new CancellationTokenSource();
            var sink = new CancelOnMessageSink(cts, "Saving new snapshot manifest");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                IndexAsync(SolutionPath, TestDir, DbPath, warm, strategy: "incremental", cancellationToken: cts.Token, sink: sink));
            Assert.False(warm.HasCachedWorkspace);

            var (_, nextOutput) = await IndexAsync(SolutionPath, TestDir, DbPath, warm, strategy: "incremental");
            Assert.Contains("Loading solution...", nextOutput);
            Assert.DoesNotContain("Workspace reused from warm cache", nextOutput);
        }
    }

    [Fact]
    public async Task McpServeHandler_Shutdown_DisposesWarmWorkspaceCache()
    {
        CreateProject("ServeWarmProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace ServeWarmProj; public class A { public void Foo() {} }"
        });
        RestoreSolution();
        var disposeCount = 0;
        var cache = new WarmWorkspaceCache(loaderFactory: sink => new WorkspaceLoader(sink, () => disposeCount++));
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var clientWriter = new StreamWriter(clientToServer.Writer.AsStream(leaveOpen: true), new UTF8Encoding(false))
        {
            NewLine = "\n",
            AutoFlush = true
        };
        var clientReader = new StreamReader(serverToClient.Reader.AsStream(leaveOpen: true), Encoding.UTF8);
        var runTask = McpServeHandler.Run(
            ["--enable-write-tools", $"--solution={SolutionPath}", $"--output-dir={TestDir}"],
            clientToServer.Reader.AsStream(leaveOpen: true),
            serverToClient.Writer.AsStream(leaveOpen: true),
            () => cache);
        var nextId = 1;
        async Task<JsonElement> RequestAsync(string method, object? parameters)
        {
            var id = nextId++;
            var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
            await clientWriter.WriteLineAsync(line);
            await clientWriter.FlushAsync();
            while (true)
            {
                var responseLine = await clientReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60))
                                   ?? throw new EndOfStreamException();
                using var doc = JsonDocument.Parse(responseLine);
                if (doc.RootElement.TryGetProperty("id", out var responseId) &&
                    responseId.ValueKind == JsonValueKind.Number &&
                    responseId.GetInt32() == id)
                    return doc.RootElement.Clone();
            }
        }

        try
        {
            var init = await RequestAsync("initialize", new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "test", version = "1.0" }
            });
            Assert.False(init.TryGetProperty("error", out _));
            await clientWriter.WriteLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/initialized",
                @params = new { }
            }));
            await clientWriter.FlushAsync();

            var startResponse = await RequestAsync("tools/call", new
            {
                name = "lurp_index",
                arguments = new { strategy = "full" }
            });
            var start = ReadIndex(McpToolText.FromStdioResult(startResponse.GetProperty("result")));
            var operationId = start.OperationId;
            IndexFacts final;
            var deadline = DateTime.UtcNow.AddSeconds(60);
            do
            {
                await Task.Delay(100);
                var pollResponse = await RequestAsync("tools/call", new
                {
                    name = "lurp_index",
                    arguments = new { operation_id = operationId }
                });
                final = ReadIndex(McpToolText.FromStdioResult(pollResponse.GetProperty("result")));
            }
            while (final.Status == "running" && DateTime.UtcNow < deadline);

            Assert.Equal("completed", final.Status);
            Assert.True(cache.HasCachedWorkspace);
            Assert.False(cache.IsDisposed);
            Assert.Equal(0, disposeCount);

            await clientToServer.Writer.CompleteAsync();
            await runTask.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(cache.IsDisposed);
            Assert.False(cache.HasCachedWorkspace);
            Assert.Equal(1, disposeCount);
        }
        finally
        {
            try { await clientToServer.Writer.CompleteAsync(); } catch { }
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            clientWriter.Dispose();
            clientReader.Dispose();
            cache.Dispose();
        }
    }

    [Fact]
    public async Task McpServeHandler_WithoutEnableWriteTools_CreatesNoWarmWorkspace()
    {
        CreateProject("ReadOnlyProj", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace ReadOnlyProj; public class A {}"
        });
        RestoreSolution();
        await RunFullIndexAsync(DbPath);
        var factoryCalled = false;
        await McpServeHandler.Run(
            [$"--solution={SolutionPath}", $"--output-dir={TestDir}"],
            new MemoryStream(),
            new MemoryStream(),
            () =>
            {
                factoryCalled = true;
                return new WarmWorkspaceCache();
            });
        Assert.False(factoryCalled);
    }

    private sealed class CancelOnMessageSink(CancellationTokenSource cts, string marker) : IOutputSink
    {
        private readonly CapturingOutputSink _inner = new();

        public void Write(string message)
        {
            _inner.Write(message);
            if (message.Contains(marker, StringComparison.Ordinal))
                cts.Cancel();
        }

        public void WriteLine(string message = "") => _inner.WriteLine(message);

        public void WriteErrorLine(string message = "") => _inner.WriteErrorLine(message);
    }
}
