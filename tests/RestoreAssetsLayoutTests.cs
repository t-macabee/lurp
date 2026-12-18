using System.Text.Json;
using Lurp.Handlers;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class RestoreAssetsLayoutTests : IntegrationTestBase
{
    private const string ProjectName = "PackageConsumer";
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task ArtifactsLayout_ResolvesPackageReferencesWithoutWritingToTheTarget()
    {
        var assetsPath = RestoreArtifactsFixture();
        Assert.True(File.Exists(assetsPath), assetsPath);
        var build = TestProcess.Run("dotnet", ["build", SolutionPath, "--no-restore", "--nologo"], BuildTimeout);
        Assert.True(build.ExitCode == 0, build.Stdout + build.Stderr);

        var before = TreeSnapshot.Record(TestDir);
        var outputDir = LurpCache.ResolveSolutionCacheDir(SolutionPath);
        Directory.CreateDirectory(outputDir);
        var indexSink = new CapturingOutputSink();
        using (var store = OpenStore(Path.Combine(outputDir, "index.db")))
        {
            var snapshotId = await IndexRunner.RunAsync(store, SolutionPath, [], "full", output: indexSink);
            Assert.Single(store.GetTimings(snapshotId), row => row.StepName == SnapshotTimingSteps.RestoreGate);
        }

        var diagnosticSink = new CapturingOutputSink();
        DiagnosticsHandler.Run(
            [$"--output-dir={outputDir}", "--severity=error", "--output=json", "--quiet"], diagnosticSink);
        using var diagnostics = JsonDocument.Parse(diagnosticSink.Output.ToString());
        var errors = diagnostics.RootElement.GetProperty("diagnostics");
        var warnings = string.Join("\n", indexSink.ErrorLines);

        Assert.True(errors.GetArrayLength() == 0 &&
                    !warnings.Contains("have not been restored", StringComparison.Ordinal),
            $"Expected zero compiler errors and zero unrestored projects.\n{warnings}\n{errors}");
        Assert.DoesNotContain("intermediate_redirect_not_applied", warnings);
        Assert.DoesNotContain("Could not check restore assets", warnings);
        var diff = TreeSnapshot.Diff(before, TreeSnapshot.Record(TestDir));
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Empty(diff.Changed);
    }

    [Fact]
    public async Task MultiTargetedProject_ChecksItsSharedAssetsFileOnce()
    {
        CreateProject(ProjectName, new Dictionary<string, string> { ["Marker.cs"] = "public class Marker { }" },
            targetFramework: "net9.0;net10.0");
        RestoreSolution();

        var sink = new CapturingOutputSink();
        using var loader = new WorkspaceLoader(sink);
        var loaded = await loader.LoadAsync(SolutionPath, TestDir, CancellationToken.None);
        Assert.Equal(2, loaded.Solution.Projects.Count());
        Assert.Empty(WorkspaceLoadGate.GetUnrestoredProjectNames(loaded.Solution, SolutionPath, sink));

        var assetsPath = Path.Combine(TestDir, "src", ProjectName, "obj", "project.assets.json");
        Assert.True(File.Exists(assetsPath), assetsPath);
        TestFiles.DeleteFile(assetsPath);

        Assert.Equal([ProjectName], WorkspaceLoadGate.GetUnrestoredProjectNames(loaded.Solution, SolutionPath, sink));
    }

    [Fact]
    public async Task ChangedArtifactsAssetsFile_InvalidatesIncrementalPrecheck()
    {
        var assetsPath = RestoreArtifactsFixture();
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var workspaceId = WorkspaceId.Create(TestDir, SolutionPath);
        var previous = store.LoadSelectedLatestSnapshot(workspaceId.Value);
        Assert.NotNull(previous);
        var stored = store.LoadBuildInputs(snapshotId);
        Assert.True(new WorkspaceBuildInputs(TestDir, previous, CancellationToken.None).Matches(stored));
        Assert.NotNull(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, TestDir));

        File.AppendAllText(assetsPath, "\n");

        Assert.False(new WorkspaceBuildInputs(TestDir, previous, CancellationToken.None).Matches(stored));
        Assert.Null(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, TestDir));
    }

    private string RestoreArtifactsFixture()
    {
        File.WriteAllText(Path.Combine(TestDir, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <UseArtifactsOutput>true</UseArtifactsOutput>
              </PropertyGroup>
            </Project>
            """);
        CreateProject(ProjectName, new Dictionary<string, string>
        {
            ["Marker.cs"] = "public class Marker { public Newtonsoft.Json.Linq.JObject Value { get; } = new(); }"
        }, packageReferences: ["Newtonsoft.Json@13.0.4"]);
        RestoreSolution();

        var project = Path.Combine(TestDir, "src", ProjectName, ProjectName + ".csproj");
        var assets = TestProcess.Run("dotnet", ["msbuild", project, "-getProperty:ProjectAssetsFile"], BuildTimeout);
        Assert.True(assets.ExitCode == 0, assets.Stdout + assets.Stderr);
        var assetsPath = Path.Combine(TestDir, "artifacts", "obj", ProjectName, "project.assets.json");
        Assert.Equal(assetsPath, assets.Stdout.Trim());
        return assetsPath;
    }
}
