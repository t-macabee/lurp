using Lurp.Handlers;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
/// Contract tests for the CLI index path's per-solution and per-database run
/// locks: a held lock blocks a second run before any database file is created,
/// and a finished run (successful or failed) releases both locks.
/// </summary>
public sealed class IndexRunLockTests : IntegrationTestBase
{
    private const string SourceA = "namespace LockA { public class A { public void Foo() {} } }";

    [Fact]
    public async Task HeldSolutionLock_BlocksRunOnSameSolutionAndDifferentDatabase()
    {
        CreateProject("LockA", new Dictionary<string, string> { ["A.cs"] = SourceA });
        var otherOut = Path.Combine(TestDir, "other-out");
        var otherDb = Path.Combine(otherOut, "index.db");

        var key = IndexRunLock.NormalizeKey(Path.GetFullPath(SolutionPath));
        using (HoldLock(IndexRunLock.GetLockFilePath(key)))
        {
            var ex = await Record.ExceptionAsync(() => IndexHandler.Run(
                [$"--solution={SolutionPath}", $"--output-dir={otherOut}"], new CapturingOutputSink(), CancellationToken.None));

            var cli = Assert.IsType<CliExitException>(ex);
            Assert.StartsWith("ERROR: another Lurp index run is using solution", cli.Message);
            Assert.False(File.Exists(otherDb));
        }

        var after = await Record.ExceptionAsync(() => IndexHandler.Run(
            [$"--solution={SolutionPath}", $"--output-dir={otherOut}"], new CapturingOutputSink(), CancellationToken.None));
        Assert.Null(after);
        Assert.True(File.Exists(otherDb));
    }

    [Fact]
    public async Task HeldDatabaseLock_BlocksRunOnDifferentSolutionAndSameDatabase()
    {
        CreateProject("LockA", new Dictionary<string, string> { ["A.cs"] = SourceA });
        var otherSolution = CreateSecondSolution();
        var outDir = Path.Combine(TestDir, "shared-out");
        var dbPath = Path.Combine(outDir, "index.db");

        try
        {
            using (HoldLock(IndexRunLock.GetDatabaseLockFilePath(dbPath)))
            {
                var ex = await Record.ExceptionAsync(() => IndexHandler.Run(
                    [$"--solution={otherSolution}", $"--output-dir={outDir}"], new CapturingOutputSink(), CancellationToken.None));

                var cli = Assert.IsType<CliExitException>(ex);
                Assert.StartsWith("ERROR: another Lurp index run is using database", cli.Message);
                Assert.False(File.Exists(dbPath));
            }

            var after = await Record.ExceptionAsync(() => IndexHandler.Run(
                [$"--solution={otherSolution}", $"--output-dir={outDir}"], new CapturingOutputSink(), CancellationToken.None));
            Assert.Null(after);
            Assert.True(File.Exists(dbPath));
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(otherSolution);
        }
    }

    [Fact]
    public async Task AfterSuccessfulRun_BothLocksAreReleased()
    {
        CreateProject("LockA", new Dictionary<string, string> { ["A.cs"] = SourceA });
        var outDir = Path.Combine(TestDir, "success-out");
        var dbPath = Path.Combine(outDir, "index.db");

        var ex = await Record.ExceptionAsync(() => IndexHandler.Run(
            [$"--solution={SolutionPath}", $"--output-dir={outDir}"], new CapturingOutputSink(), CancellationToken.None));
        Assert.Null(ex);

        var solutionKey = IndexRunLock.NormalizeKey(Path.GetFullPath(SolutionPath));
        using var solutionLock = HoldLock(IndexRunLock.GetLockFilePath(solutionKey));
        using var databaseLock = HoldLock(IndexRunLock.GetDatabaseLockFilePath(dbPath));
    }

    [Fact]
    public async Task NestedMissingOutputDirectory_IsCreatedBeforeTheStoreOpens()
    {
        CreateProject("LockA", new Dictionary<string, string> { ["A.cs"] = SourceA });
        var outputDir = Path.Combine(TestDir, "a", "b", "c");
        var dbPath = Path.Combine(outputDir, "index.db");
        Assert.False(Directory.Exists(outputDir),
            $"Fixture sanity check failed: {outputDir} must not exist before the index run.");

        var ex = await Record.ExceptionAsync(() => IndexHandler.Run(
            [$"--solution={SolutionPath}", $"--output-dir={outputDir}"], new CapturingOutputSink(), CancellationToken.None));

        Assert.True(ex is null,
            $"IndexHandler.Run into the nested nonexistent output directory {outputDir} failed: {ex}");
        Assert.True(File.Exists(dbPath),
            $"Expected the index database at {dbPath} after a successful index run into {outputDir}.");
    }

    [Fact]
    public void AfterRelease_LockFileStillExists_AndTryAcquireSucceedsAgain()
    {
        var key = "release-stays-" + Guid.NewGuid();
        var lockPath = IndexRunLock.GetLockFilePath(key);
        try { TestFiles.DeleteFile(lockPath); } catch { }

        using (var held = IndexRunLock.TryAcquire(key))
        {
            Assert.NotNull(held);
        }

        Assert.True(File.Exists(lockPath));
        using var again = IndexRunLock.TryAcquire(key);
        Assert.NotNull(again);
    }

    [Fact]
    public void WhileHeld_SecondTryAcquireReturnsNull()
    {
        var key = "held-blocks-" + Guid.NewGuid();

        using var first = IndexRunLock.TryAcquire(key);
        Assert.NotNull(first);

        var second = IndexRunLock.TryAcquire(key);
        Assert.Null(second);
    }

    [Fact]
    public void SolutionLock_UsesPerUserCacheDirectory()
    {
        var key = IndexRunLock.NormalizeKey(Path.Combine(TestDir, "sample.sln"));
        var path = IndexRunLock.GetLockFilePath(key);
        Assert.Equal(Path.Combine(LurpCache.CacheRoot(), "locks"), Path.GetDirectoryName(path));
    }

    [Fact]
    public void DatabaseLock_IsBesideDatabase()
    {
        var dbPath = Path.Combine(TestDir, "Shared", "Index.db");
        var lockSuffix = Path.DirectorySeparatorChar + Path.Combine("Shared", "Index.db.lock");
        Assert.EndsWith(lockSuffix, IndexRunLock.GetDatabaseLockFilePath(dbPath), StringComparison.Ordinal);

        using var databaseLock = IndexRunLock.TryAcquireDatabase(dbPath);
        Assert.NotNull(databaseLock);
        Assert.True(File.Exists(dbPath + ".lock"));
    }

    [Fact]
    public void LockPathFailure_ReportsThePath()
    {
        var key = "invalid-lock-" + Guid.NewGuid();
        var lockPath = IndexRunLock.GetLockFilePath(key);
        Directory.CreateDirectory(lockPath);
        try
        {
            var error = Record.Exception(() => IndexRunLock.TryAcquire(key));
            Assert.NotNull(error);
            Assert.Contains(lockPath, error.Message);
        }
        finally
        {
            TestFiles.DeleteDirectory(lockPath, false);
        }
    }

    private string CreateSecondSolution()
    {
        var projectDir = Path.Combine(TestDir, "src", "LockB");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "LockB.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projectDir, "B.cs"), "namespace LockB { public class B { public void Foo() {} } }");

        var solutionPath = Path.Combine(TestDir, "Other.slnx");
        File.WriteAllText(solutionPath, """
            <Solution>
              <Project Path="src/LockB/LockB.csproj" />
            </Solution>
            """);
        return solutionPath;
    }

    private static FileStream HoldLock(string lockPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }
}
