using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Adapters;
using Lurp.Handlers;
using Lurp.Helpers;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class IncrementalPerformanceTests : IntegrationTestBase
{
    [Fact]
    public async Task TestAdapter_IncrementalBodyEdit_ExtractsOnlyReachedBodies_AndMatchesFullTestedBy()
    {
        var prodSource = new StringBuilder();
        prodSource.AppendLine("namespace Prod;");
        prodSource.AppendLine("public class ProdDirect { public int Value() => 1; }");
        prodSource.AppendLine("public class ProdHelper { public int Value() => 2; }");
        prodSource.AppendLine("public class ProdFixture { public int Value() => 3; }");
        prodSource.AppendLine("public class ProdDataSource { public int Value() => 4; }");
        prodSource.AppendLine("public class ProdLambda { public int Value() => 5; }");
        prodSource.AppendLine("public class ProdUnreachableHelper { public int Value() => 6; }");
        for (var i = 1; i <= 50; i++)
            prodSource.AppendLine(CultureInfo.InvariantCulture, $"public class ProdUntouched{i:D2} {{ public int Value() => {i}; }}");

        CreateProject("Prod", new Dictionary<string, string>
        {
            ["Models.cs"] = prodSource.ToString()
        });

        var testFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SharedHelpers.cs"] = """
                namespace Checks;
                public static class SharedHelpers
                {
                    public static int ReachProd() => new Prod.ProdHelper().Value();
                }
                """,
            ["UnreachableHelpers.cs"] = """
                namespace Checks;
                public static class UnreachableHelpers
                {
                    public static int UnreachableHelper() => new Prod.ProdUnreachableHelper().Value();
                }
                """,
            ["SharedFixture.cs"] = """
                namespace Checks;
                public sealed class SharedFixture
                {
                    public SharedFixture() { _ = new Prod.ProdFixture().Value(); }
                }
                """,
            ["SharedDataSource.cs"] = """
                using System.Collections.Generic;
                namespace Checks;
                public static class SharedDataSource
                {
                    public static IEnumerable<object[]> Cases()
                    {
                        yield return new object[] { new Prod.ProdDataSource().Value() };
                    }
                }
                """,
            ["EditedTests.cs"] = """
                using System;
                using Xunit;
                namespace Checks;
                public sealed class EditedTests : IClassFixture<SharedFixture>
                {
                    [Theory]
                    [MemberData(nameof(SharedDataSource.Cases), MemberType = typeof(SharedDataSource))]
                    public void VerifyAll(int _)
                    {
                        Func<int> lambda = () => new Prod.ProdLambda().Value();
                        _ = new Prod.ProdDirect().Value() + SharedHelpers.ReachProd() + lambda();
                    }
                }
                """
        };

        for (var i = 1; i <= 50; i++)
        {
            testFiles[$"UntouchedTest{i:D2}.cs"] = $$"""
                using Xunit;
                namespace Checks;
                public sealed class UntouchedTest{{i:D2}}
                {
                    [Fact]
                    public void Check{{i:D2}}()
                    {
                        _ = new Prod.ProdUntouched{{i:D2}}().Value();
                    }
                }
                """;
        }

        CreateProject("Checks", testFiles, ["xunit@2.9.3"], projectReferences: ["Prod"]);
        RestoreSolution();

        await RunFullIndexAsync(DbPath);

        // Body-only edit in EditedTests.cs
        WriteFile("Checks", "EditedTests.cs", """
            using System;
            using Xunit;
            namespace Checks;
            public sealed class EditedTests : IClassFixture<SharedFixture>
            {
                [Theory]
                [MemberData(nameof(SharedDataSource.Cases), MemberType = typeof(SharedDataSource))]
                public void VerifyAll(int _)
                {
                    Func<int> lambda = () => new Prod.ProdLambda().Value();
                    var sum = new Prod.ProdDirect().Value() + SharedHelpers.ReachProd() + lambda();
                    _ = sum + 1;
                }
            }
            """);

        var extractedBodyPaths = new ConcurrentBag<string>();
        var cacheHitBodyPaths = new ConcurrentBag<string>();
        string incrementalSnapshot;
        TestAdapter.BodyRootObserver.Value = path => extractedBodyPaths.Add(path);
        TestAdapter.BodyRootCacheHitObserver.Value = path => cacheHitBodyPaths.Add(path);
        try
        {
            (incrementalSnapshot, _) = await RunIndexAsync();
        }
        finally
        {
            TestAdapter.BodyRootObserver.Value = null;
            TestAdapter.BodyRootCacheHitObserver.Value = null;
        }

        var fullDbPath = Path.Combine(TestDir, "full-parity.db");
        var fullSnapshot = await RunFullIndexAsync(fullDbPath);

        Assert.Equal(fullSnapshot, incrementalSnapshot);
        var diffs = SnapshotComparison.Compare(DbPath, incrementalSnapshot, fullDbPath, fullSnapshot);
        Assert.True(diffs.Count == 0, string.Join(Environment.NewLine, diffs));

        Assert.Contains(cacheHitBodyPaths, p => p.EndsWith("/EditedTests.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(extractedBodyPaths, p => p.EndsWith("/EditedTests.cs", StringComparison.Ordinal));
        Assert.Contains(extractedBodyPaths, p => p.EndsWith("/SharedHelpers.cs", StringComparison.Ordinal));
        Assert.Contains(extractedBodyPaths, p => p.EndsWith("/SharedFixture.cs", StringComparison.Ordinal));
        Assert.Contains(extractedBodyPaths, p => p.EndsWith("/SharedDataSource.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(extractedBodyPaths, p => p.EndsWith("/UnreachableHelpers.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(cacheHitBodyPaths, p => p.EndsWith("/UnreachableHelpers.cs", StringComparison.Ordinal));
        for (var i = 1; i <= 50; i++)
        {
            var suffix = $"/UntouchedTest{i:D2}.cs";
            Assert.DoesNotContain(extractedBodyPaths, p => p.EndsWith(suffix, StringComparison.Ordinal));
            Assert.DoesNotContain(cacheHitBodyPaths, p => p.EndsWith(suffix, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BodyOnlyEdit_InMiddleProjectOfChain_DoesNotExtractLastProject_AndMatchesFull(int scenario)
    {
        CreateProject("ProjA", new Dictionary<string, string>
        {
            ["BaseService.cs"] = """
                namespace ProjA;
                public class BaseService
                {
                    public int Compute(int x) => x + 1;
                }
                """
        });

        CreateProject("ProjB", new Dictionary<string, string>
        {
            ["UsedByC.cs"] = """
                namespace ProjB;
                public class UsedByC
                {
                    public int GetValue() => 10;
                }
                """,
            ["MiddleService.cs"] = """
                namespace ProjB;
                public class MiddleService
                {
                    public int Run(int x)
                    {
                        return new ProjA.BaseService().Compute(x);
                    }
                }
                """
        }, projectReferences: ["ProjA"]);

        CreateProject("ProjC", new Dictionary<string, string>
        {
            ["LeafService.cs"] = """
                namespace ProjC;
                public class LeafService
                {
                    public int Execute()
                    {
                        int unused = 42;
                        return new ProjB.UsedByC().GetValue() + GeneratedHelper.Value();
                    }
                }
                """
        }, projectReferences: ["ProjB"]);

        foreach (var project in new[] { "ProjA", "ProjC" })
        {
            var directory = Path.Combine(TestDir, "src", project);
            Directory.CreateDirectory(Path.Combine(directory, "obj"));
            File.WriteAllText(Path.Combine(directory, "obj", "Generated.cs"),
                $"namespace {project}; public static class GeneratedHelper {{ public static int Value() => 1; }}");
            var projectPath = Path.Combine(directory, $"{project}.csproj");
            File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
                "<ItemGroup><Compile Include=\"obj/Generated.cs\" /></ItemGroup></Project>", StringComparison.Ordinal));
        }

        var projectDir = Path.Combine(TestDir, "src", "ProjC");

        var previousSnapshot = await RunFullIndexAsync(DbPath);
        if (scenario == 1)
            File.AppendAllText(Path.Combine(projectDir, "obj", "Generated.cs"), "\npublic class ExtraGenerated {}");
        if (scenario == 2)
        {
            using var connection = TestDatabase.Open(DbPath);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE projects SET excluded_documents_fingerprint = NULL WHERE snapshot_id = @id; DELETE FROM snapshot_excluded_symbols WHERE snapshot_id = @id;";
            command.Parameters.AddWithValue("@id", previousSnapshot);
            command.ExecuteNonQuery();
        }

        // Body-only edit in ProjB/MiddleService.cs (not referenced by ProjC).
        WriteFile("ProjB", "MiddleService.cs", """
            namespace ProjB;
            public class MiddleService
            {
                public int Run(int x)
                {
                    var y = new ProjA.BaseService().Compute(x);
                    return y + ProjA.GeneratedHelper.Value();
                }
            }
            """);

        var requested = new ConcurrentBag<string>();
        string incrementalSnapshot;
        string output;
        CompilationHelper.CompilationRequestObserver.Value = requested.Add;
        try
        {
            (incrementalSnapshot, output) = await RunIndexAsync();
        }
        finally
        {
            CompilationHelper.CompilationRequestObserver.Value = null;
        }

        // The new call emits Calls (method) and References (containing type); both
        // targets are known only through ProjA's reused excluded symbols.
        if (scenario == 0)
        {
            Assert.Contains("excluded_document=2, other=0)", output, StringComparison.Ordinal);
            Assert.DoesNotContain("[ProjA]", output, StringComparison.Ordinal);
        }
        else
            Assert.Contains("Full rebuild required", output, StringComparison.Ordinal);
        if (scenario == 0)
            Assert.DoesNotContain("ProjA", requested);

        // ProjC must not be loaded or re-extracted.
        if (scenario == 0)
            Assert.DoesNotContain("[ProjC]", output, StringComparison.Ordinal);
        if (scenario == 0)
            Assert.DoesNotContain("ProjC", requested);
        else
            Assert.Contains("ProjC", requested);

        using (var store = OpenStore(DbPath))
        {
            var excluded = store.LoadExcludedSymbolsByProject(incrementalSnapshot);
            Assert.Contains(excluded["ProjC"], id => id.StartsWith("M:ProjC.GeneratedHelper.Value", StringComparison.Ordinal));
            if (scenario == 1)
                Assert.Contains(excluded["ProjC"], id => id.StartsWith("T:ProjC.ExtraGenerated", StringComparison.Ordinal));
        }

        var fullDbPath = Path.Combine(TestDir, "full-parity.db");
        var fullSnapshot = await RunFullIndexAsync(fullDbPath);

        Assert.Equal(fullSnapshot, incrementalSnapshot);
        var diffs = SnapshotComparison.Compare(DbPath, incrementalSnapshot, fullDbPath, fullSnapshot);
        Assert.True(diffs.Count == 0, string.Join(Environment.NewLine, diffs));
    }

    [Fact]
    public async Task SkipAnalyzers_ProducesDistinctSnapshotId_ReportsInStatusAndDiagnostics_AndDoesNotMixOnIncremental()
    {
        CreateProject("AnalyzerApp", new Dictionary<string, string>
        {
            ["Service.cs"] = """
                namespace AnalyzerApp;
                public class Service
                {
                    private int ComputeConstant() => 42;
                    public int Run() { int unused; return ComputeConstant(); }
                }
                """
        }, msbuildProperties: new Dictionary<string, string>
        {
            ["AnalysisMode"] = "All",
            ["EnableNETAnalyzers"] = "true",
            ["AnalysisLevel"] = "latest"
        });

        var defaultResult = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={TestDir}", "--strategy=full"], sink));
        Assert.Null(defaultResult.Failure);

        string defaultSnapshotId;
        using (var store = OpenStore(DbPath))
        {
            defaultSnapshotId = store.LoadLatestSnapshot()!.SnapshotId;
            var diags = store.GetDiagnostics(defaultSnapshotId);
            Assert.DoesNotContain(diags, d => d.Id == "CA1822");
            Assert.Contains(diags, d => d.Id == "CS0168");
        }

        var diagDefault = CapturingOutputSink.Capture(sink =>
            DiagnosticsHandler.Run([$"--output-dir={TestDir}", "--output=json", "--severity=all"], sink));
        using (var diagDoc = JsonDocument.Parse(diagDefault.Stdout))
        {
            Assert.True(diagDoc.RootElement.GetProperty("analyzers_skipped").GetBoolean());
        }

        var statusDefault = await CapturingOutputSink.CaptureAsync(sink =>
            StatusHandler.Run([$"--output-dir={TestDir}", "--json"], sink));
        using (var statusDoc = JsonDocument.Parse(statusDefault.Stdout))
        {
            Assert.True(statusDoc.RootElement.GetProperty("manifest")
                .GetProperty("completeness")
                .GetProperty("analyzers_skipped").GetBoolean());
        }

        var statusTextDefault = await CapturingOutputSink.CaptureAsync(sink =>
            StatusHandler.Run([$"--output-dir={TestDir}"], sink));
        Assert.Contains("Analyzers: skipped (default; pass --with-analyzers to run)", statusTextDefault.Stdout, StringComparison.Ordinal);

        var withResult = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={TestDir}", "--with-analyzers"], sink));
        Assert.Null(withResult.Failure);

        string withSnapshotId;
        using (var store = OpenStore(DbPath))
        {
            withSnapshotId = store.LoadLatestSnapshot()!.SnapshotId;
            Assert.NotEqual(defaultSnapshotId, withSnapshotId);
            var diags = store.GetDiagnostics(withSnapshotId);
            Assert.Contains(diags, d => d.Id == "CA1822");
            Assert.Contains(diags, d => d.Id == "CS0168");
        }

        var diagWith = CapturingOutputSink.Capture(sink =>
            DiagnosticsHandler.Run([$"--output-dir={TestDir}", "--output=json", "--severity=all"], sink));
        using (var diagDoc = JsonDocument.Parse(diagWith.Stdout))
        {
            Assert.False(diagDoc.RootElement.GetProperty("analyzers_skipped").GetBoolean());
        }

        var statusTextWith = await CapturingOutputSink.CaptureAsync(sink =>
            StatusHandler.Run([$"--output-dir={TestDir}"], sink));
        Assert.Contains("Analyzers: enabled (--with-analyzers)", statusTextWith.Stdout, StringComparison.Ordinal);

        WriteFile("AnalyzerApp", "Service.cs", """
            namespace AnalyzerApp;
            public class Service
            {
                private int ComputeConstant() => 43;
                public int Run() { int unused; return ComputeConstant(); }
            }
            """);

        var reDefaultResult = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={TestDir}"], sink));
        Assert.Null(reDefaultResult.Failure);
        Assert.Contains("Full rebuild required", reDefaultResult.Stdout, StringComparison.Ordinal);

        string editedSnapshotId;
        using (var store = OpenStore(DbPath))
        {
            var latest = store.LoadLatestSnapshot()!;
            editedSnapshotId = latest.SnapshotId;
            Assert.True(latest.AnalyzersSkipped);
            var diags = store.GetDiagnostics(editedSnapshotId);
            Assert.DoesNotContain(diags, d => d.Id == "CA1822");
            Assert.Contains(diags, d => d.Id == "CS0168");
        }

        var compatResult = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={TestDir}", "--skip-analyzers"], sink));
        Assert.Null(compatResult.Failure);
        Assert.Contains("Workspace load skipped", compatResult.Stdout, StringComparison.Ordinal);
        using (var store = OpenStore(DbPath))
        {
            var latest = store.LoadLatestSnapshot()!;
            Assert.Equal(editedSnapshotId, latest.SnapshotId);
            Assert.True(latest.AnalyzersSkipped);
        }
    }

    [Fact]
    public async Task WithAnalyzers_AndSkipAnalyzers_FailsWithConflictError()
    {
        CreateProject("ConflictApp", new Dictionary<string, string>
        {
            ["A.cs"] = "namespace ConflictApp; public class A { }"
        });

        var result = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={TestDir}", "--with-analyzers", "--skip-analyzers"], sink));

        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.ExitCode);
        Assert.Equal("ERROR: --with-analyzers cannot be combined with --skip-analyzers.", result.Failure.Message);
    }

    [Fact]
    public async Task WithAnalyzers_MultiProject_RepeatedAndIncrementalRunsProduceIdenticalDiagnosticsInOrder()
    {
        var analyzerProperties = new Dictionary<string, string>
        {
            ["AnalysisMode"] = "All",
            ["EnableNETAnalyzers"] = "true",
            ["AnalysisLevel"] = "latest"
        };

        CreateProject("Alpha", new Dictionary<string, string>
        {
            ["AlphaService.cs"] = """
                namespace Alpha;
                public class AlphaService
                {
                    private int Compute() => 42;
                    public int Run() { int unused; return Compute(); }
                }
                """
        }, msbuildProperties: analyzerProperties);

        CreateProject("Beta", new Dictionary<string, string>
        {
            ["BetaService.cs"] = """
                using Alpha;
                namespace Beta;
                public class BetaService
                {
                    private int Compute() => new AlphaService().Run();
                    public int Run() { int unused; return Compute(); }
                }
                """
        }, projectReferences: ["Alpha"], msbuildProperties: analyzerProperties);

        CreateProject("Gamma", new Dictionary<string, string>
        {
            ["GammaService.cs"] = """
                using Alpha;
                namespace Gamma;
                public class GammaService
                {
                    private int Compute() => new AlphaService().Run();
                    public int Run() { int unused; return Compute(); }
                }
                """
        }, projectReferences: ["Alpha"], msbuildProperties: analyzerProperties);

        RestoreSolution();

        var dir1 = Path.Combine(TestDir, "run1");
        var dir2 = Path.Combine(TestDir, "run2");
        var dir3 = Path.Combine(TestDir, "run3");

        var result1 = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={dir1}", "--strategy=full", "--with-analyzers"], sink));
        Assert.Null(result1.Failure);
        var result2 = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={dir2}", "--strategy=full", "--with-analyzers"], sink));
        Assert.Null(result2.Failure);

        var db1 = Path.Combine(dir1, "index.db");
        var db2 = Path.Combine(dir2, "index.db");
        var db3 = Path.Combine(dir3, "index.db");

        string id1, id2;
        List<(string?, string?, string, string?, int?, int?, int?, int?, string)> diagnostics1, diagnostics2;
        using (var store = OpenStore(db1))
        {
            id1 = store.LoadLatestSnapshot()!.SnapshotId;
            diagnostics1 = store.GetDiagnostics(id1).Select(ToDiagnosticTuple).ToList();
        }
        using (var store = OpenStore(db2))
        {
            id2 = store.LoadLatestSnapshot()!.SnapshotId;
            diagnostics2 = store.GetDiagnostics(id2).Select(ToDiagnosticTuple).ToList();
        }

        Assert.Equal(id1, id2);
        Assert.Equal(diagnostics1, diagnostics2);
        foreach (var project in new[] { "Alpha", "Beta", "Gamma" })
        {
            Assert.Contains(diagnostics1, d => d.Item1 == project && d.Item3 == "CA1822");
            Assert.Contains(diagnostics1, d => d.Item1 == project && d.Item3 == "CS0168");
        }

        WriteFile("Alpha", "AlphaService.cs", """
            namespace Alpha;
            public class AlphaService
            {
                private int Compute() => 43;
                public int Run(int step) { int unused; return Compute() + step; }
            }
            """);

        var incrementalResult = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={dir1}", "--with-analyzers"], sink));
        Assert.Null(incrementalResult.Failure);
        Assert.Contains("Extracting replacement facts for affected projects", incrementalResult.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Full rebuild required", incrementalResult.Stdout, StringComparison.Ordinal);

        var result3 = await CapturingOutputSink.CaptureAsync(sink =>
            IndexHandler.Run([$"--solution={SolutionPath}", $"--output-dir={dir3}", "--strategy=full", "--with-analyzers"], sink));
        Assert.Null(result3.Failure);

        string incrementalId, fullId;
        using (var store = OpenStore(db1))
            incrementalId = store.LoadLatestSnapshot()!.SnapshotId;
        using (var store = OpenStore(db3))
            fullId = store.LoadLatestSnapshot()!.SnapshotId;

        Assert.Equal(fullId, incrementalId);
        using (var store = OpenStore(db1))
        {
            var diagnostics = store.GetDiagnostics(incrementalId);
            foreach (var project in new[] { "Alpha", "Beta", "Gamma" })
            {
                Assert.Contains(diagnostics, d => d.ProjectName == project && d.Id == "CA1822");
                Assert.Contains(diagnostics, d => d.ProjectName == project && d.Id == "CS0168");
            }
        }

        var differences = SnapshotComparison.Compare(db1, incrementalId, db3, fullId);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    private static (string?, string?, string, string?, int?, int?, int?, int?, string) ToDiagnosticTuple(DiagnosticRecord r) =>
        (r.ProjectName, r.DocumentPath, r.Id, r.Severity, r.StartLine, r.StartColumn, r.EndLine, r.EndColumn, r.Message);
}
