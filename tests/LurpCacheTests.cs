using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
/// Pins the canonical path identity the default cache directory is keyed by. A
/// change to the key moves every user's default index directory and leaves the
/// old cache behind, so these tests fail before that can ship silently.
/// </summary>
public sealed class LurpCacheTests
{
    private const string FixedSolutionPath = @"C:\lurp-pin\Fixed.sln";


    [SkippableFact]
    public void CacheRoot_CreatesMissingHomeDataFolder_InsteadOfFallingBackToTemp()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "HOME/XDG_DATA_HOME resolution is Linux-specific.");

        var root = Path.Combine(Path.GetTempPath(), $"lurp-cache-home-{Guid.NewGuid():N}");
        var home = Path.Combine(root, "home");
        var fallback = Path.Combine(root, "tmp");
        Directory.CreateDirectory(fallback);
        try
        {
            var lurpDll = typeof(Lurp.Program).Assembly.Location;
            var result = TestProcess.Run("dotnet", [lurpDll, "--help"], TimeSpan.FromSeconds(60),
                environment: new Dictionary<string, string> { ["HOME"] = home, ["TMPDIR"] = fallback },
                removeEnvironment: ["XDG_DATA_HOME", "LURP_OUTPUT_DIR", "LURP_SOLUTION_PATH"]);
            Assert.Equal(0, result.ExitCode);
            var expected = Path.Combine(home, ".local", "share", "lurp", "<hash of the solution path>");
            Assert.Contains(expected, result.Stdout, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(home, ".local", "share", "lurp")));
            Assert.DoesNotContain(Path.Combine(fallback, "lurp"), result.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root);
        }
    }

    [SkippableFact]
    public void CacheRoot_FallsBackToTempOnlyWhenHomeAndXdgAreMissing()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "HOME/XDG_DATA_HOME resolution is Linux-specific.");

        var root = Path.Combine(Path.GetTempPath(), $"lurp-cache-fallback-{Guid.NewGuid():N}");
        var fallback = Path.Combine(root, "tmp");
        Directory.CreateDirectory(fallback);
        try
        {
            var lurpDll = typeof(Lurp.Program).Assembly.Location;
            var result = TestProcess.Run("dotnet", [lurpDll, "--help"], TimeSpan.FromSeconds(60),
                environment: new Dictionary<string, string> { ["TMPDIR"] = fallback },
                removeEnvironment: ["HOME", "XDG_DATA_HOME", "LURP_OUTPUT_DIR", "LURP_SOLUTION_PATH"]);
            Assert.Equal(0, result.ExitCode);
            var expected = Path.Combine(fallback, "lurp", "<hash of the solution path>");
            Assert.Contains(expected, result.Stdout, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(fallback, "lurp")));
        }
        finally
        {
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root);
        }
    }

    [SkippableFact]
    public void CanonicalKey_FixedPath_IsLowerCasedFullPath()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fixed path is a Windows path.");

        Assert.Equal(@"c:\lurp-pin\fixed.sln", PathIdentity.CanonicalKey(FixedSolutionPath));
    }

    [SkippableFact]
    public void ResolveSolutionCacheDir_FixedPath_PinsDirectoryName()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fixed path is a Windows path.");

        // A change here moves every user's default index directory; do not update
        // the literal to make a test pass.
        const string expectedHash = "106400a25b2c";

        var cacheDir = LurpCache.ResolveSolutionCacheDir(FixedSolutionPath);

        Assert.Equal(expectedHash, Path.GetFileName(cacheDir));
        Assert.Equal("lurp", Path.GetFileName(Path.GetDirectoryName(cacheDir)));
    }

    [SkippableFact]
    public void NormalizeKey_AndCanonicalKey_ReturnTheSameKey()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fixed path is a Windows path.");

        var fromLock = IndexRunLock.NormalizeKey(FixedSolutionPath);
        var fromIdentity = PathIdentity.CanonicalKey(FixedSolutionPath);

        Assert.Equal(fromIdentity, fromLock);
        Assert.Equal(fromIdentity, IndexRunLock.NormalizeKey(@"c:\LURP-PIN\FIXED.SLN"));
        Assert.Equal(fromIdentity, PathIdentity.CanonicalKey(@"c:\LURP-PIN\FIXED.SLN"));
    }

    // The containment rule is what keeps the redirect files under the cache root out of
    // the build-input hash set, and lets the analyzer-config map spell the same files as
    // "lurp-cache/...". Both call sites now delegate here, so the rule is pinned once.
    [Fact]
    public void TryGetCacheRelativePath_PathUnderRoot_ReturnsTheRelativePath()
    {
        var root = Path.Combine(Path.GetTempPath(), "lurp-containment-tests", "lurp");

        Assert.Equal(
            Path.Combine("obj", "x.g.props"),
            LurpCache.TryGetCacheRelativePath(Path.Combine(root, "obj", "x.g.props"), root));
        Assert.Equal(".", LurpCache.TryGetCacheRelativePath(root, root));
        Assert.True(LurpCache.IsInsideCacheRoot(Path.Combine(root, "x.g.props"), root));
    }

    [Fact]
    public void TryGetCacheRelativePath_OutsideTheRoot_ReturnsNull()
    {
        var parent = Path.Combine(Path.GetTempPath(), "lurp-containment-tests");
        var root = Path.Combine(parent, "lurp");

        // The ancestor itself, and a sibling whose name only shares the root's prefix,
        // are not under the root.
        Assert.Null(LurpCache.TryGetCacheRelativePath(parent, root));
        Assert.Null(LurpCache.TryGetCacheRelativePath(Path.Combine(parent, "lurp-extra", "x.g.props"), root));
        Assert.Null(LurpCache.TryGetCacheRelativePath(Path.Combine(root, "..", "other", "x.g.props"), root));
        Assert.False(LurpCache.IsInsideCacheRoot(Path.Combine(parent, "lurp-extra", "x.g.props"), root));
    }

    [SkippableFact]
    public void TryGetCacheRelativePath_Windows_IgnoresCaseLikeTheFileSystem()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows path comparison is case-insensitive.");

        Assert.NotNull(LurpCache.TryGetCacheRelativePath(
            @"C:\Users\me\AppData\Local\LURP\obj\x.g.props",
            @"c:\users\me\appdata\local\lurp"));
    }
}
