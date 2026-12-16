using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class FrameworkFactTests
{
    private static readonly TimeSpan IndexTimeout = TimeSpan.FromMinutes(5);

    [Fact]
    public void FullIndex_MultiTargetFixture_StoresLinkedSymbolsProjectsAndReferences()
    {
        var testDir = Path.Combine(Path.GetTempPath(), $"lurp-tfm-{Guid.NewGuid():N}");
        var treeRoot = Path.Combine(testDir, "GroundTruth");
        var solutionPath = Path.Combine(treeRoot, "CrossProject", "CrossProject.CSharp.slnx");
        string? cacheDir = null;

        try
        {
            GroundTruthFixture.CopyTree(GroundTruthFixture.LocateFixtureRoot(), treeRoot);
            Assert.True(File.Exists(solutionPath), $"CrossProject solution missing: {solutionPath}");

            TestProcess.RestoreSolution(solutionPath);
            cacheDir = LurpCache.ResolveSolutionCacheDir(solutionPath);

            var index = TargetTreeIntegrityTests.RunCli(IndexTimeout, "--mode=index", $"--solution={solutionPath}", "--strategy=full");
            Assert.True(index.ExitCode == 0, $"full index exited {index.ExitCode}:\n{index.Stdout}\n{index.Stderr}");

            var dbPath = Path.Combine(cacheDir, "index.db");
            Assert.True(File.Exists(dbPath), $"index.db not found at {dbPath}");

            using var store = new SqliteIndexStore(dbPath);
            store.Open();
            var snapshotId = store.LoadLatestSnapshot()?.SnapshotId
                             ?? throw new InvalidOperationException($"No snapshot in {dbPath} after full index.");
            var linked = store.GetSymbolIdsInSnapshot(snapshotId).ToHashSet(StringComparer.Ordinal);
            string LinkedId(string docCommentId) =>
                Assert.Single(linked, id => SymbolId.DocCommentIdOf(id) == docCommentId);

            var onlyNet9 = LinkedId("M:CrossProject.Lib.PublicApi.OnlyNet9");
            var onlyNet10 = LinkedId("M:CrossProject.Lib.PublicApi.OnlyNet10");
            var sharedTarget = LinkedId("M:CrossProject.Lib.PublicApi.SharedTarget");
            var runPublic = LinkedId("M:CrossProject.App.Consumer.RunPublic");
            Assert.Contains("CrossProject.Lib", onlyNet9, StringComparison.Ordinal);
            Assert.Contains("CrossProject.Lib", onlyNet10, StringComparison.Ordinal);
            Assert.Contains("CrossProject.Lib", sharedTarget, StringComparison.Ordinal);
            Assert.Contains("CrossProject.App", runPublic, StringComparison.Ordinal);

            Assert.Equal(1, store.GetSymbolInfo(onlyNet9, snapshotId)!.DeclarationCount);
            Assert.Equal(1, store.GetSymbolInfo(onlyNet10, snapshotId)!.DeclarationCount);
            Assert.Equal(1, store.GetSymbolInfo(sharedTarget, snapshotId)!.DeclarationCount);
            Assert.Equal(1, store.GetSymbolInfo(runPublic, snapshotId)!.DeclarationCount);

            var projects = SnapshotAssertions.ReadProjects(dbPath, snapshotId);
            var libs = projects.Where(p => p.Name.StartsWith("CrossProject.Lib", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, libs.Count);
            Assert.All(libs, p => Assert.Equal("net9.0;net10.0", p.TargetFramework));
            var app = Assert.Single(projects, p => p.Name.StartsWith("CrossProject.App", StringComparison.Ordinal));
            Assert.Equal("net10.0", app.TargetFramework);
            var appReferences = SnapshotAssertions.ReadProjectReferences(dbPath, snapshotId)
                .Where(r => r.ProjectName == app.Name)
                .Select(r => r.ReferencedProjectName)
                .ToList();
            Assert.NotEmpty(appReferences);
            Assert.All(appReferences, name => Assert.StartsWith("CrossProject.Lib", name, StringComparison.Ordinal));
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(solutionPath);
            TestDatabase.DeleteDirectory(testDir);
        }
    }
}
