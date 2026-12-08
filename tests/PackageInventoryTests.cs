using System.IO.Compression;
using System.Text.Json;

namespace Lurp.Tests;

/// <summary>
///     The tool package carries SQLite native assets only for the hosts that can run a .NET tool:
///     Windows, macOS and Linux. The test packs the same sources twice, once with the filter off
///     (<c>LurpPruneSqliteNativeAssets=false</c>) and once as shipped, and compares the two packages.
///     The expected removal set and the retained RIDs are hand-listed from the 4.3.0 package
///     inventory (SQLitePCLRaw.lib.e_sqlite3 3.53.3), not taken from the filter.
/// </summary>
[Trait("Category", "Slow")]
public sealed class PackageInventoryTests : IDisposable
{
    private const string ToolRoot = "tools/net10.0/any/";
    private const string SqliteNativePackageId = "SQLitePCLRaw.lib.e_sqlite3";
    private const string CorePropertiesPrefix = "package/services/metadata/core-properties/";
    private static readonly TimeSpan PackTimeout = TimeSpan.FromMinutes(10);

    // Browser, Android, iOS, iOS simulator and Mac Catalyst: no .NET tool host loads these files.
    private static readonly string[] ExpectedRemoved =
    [
        "runtimes/android-arm/native/libe_sqlite3.so",
        "runtimes/android-arm64/native/libe_sqlite3.so",
        "runtimes/android-x64/native/libe_sqlite3.so",
        "runtimes/android-x86/native/libe_sqlite3.so",
        "runtimes/browser-wasm/nativeassets/net9.0/e_sqlite3.a",
        "runtimes/ios-arm/native/e_sqlite3.a",
        "runtimes/ios-arm64/native/e_sqlite3.a",
        "runtimes/iossimulator-arm64/native/e_sqlite3.a",
        "runtimes/iossimulator-x64/native/e_sqlite3.a",
        "runtimes/maccatalyst-arm64/native/libe_sqlite3.dylib",
        "runtimes/maccatalyst-x64/native/libe_sqlite3.dylib",
    ];

    // Windows, macOS and Linux, with every Linux architecture and libc variant.
    private static readonly string[] ExpectedRetainedSqliteRids =
    [
        "linux-arm", "linux-arm64", "linux-armel", "linux-mips64",
        "linux-musl-arm", "linux-musl-arm64", "linux-musl-riscv64", "linux-musl-s390x", "linux-musl-x64",
        "linux-ppc64le", "linux-riscv64", "linux-s390x", "linux-x64", "linux-x86",
        "osx-arm64", "osx-x64",
        "win-arm64", "win-x64", "win-x86",
    ];

    // Managed Windows assets of another package under runtimes/; a directory-wide filter would remove them.
    private static readonly string[] EventLogAssets =
    [
        "runtimes/win/lib/net10.0/System.Diagnostics.EventLog.dll",
        "runtimes/win/lib/net10.0/System.Diagnostics.EventLog.Messages.dll",
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lurp-pack-{Guid.NewGuid():N}");

    public void Dispose() => TestDatabase.DeleteDirectory(_root);

    [Fact]
    public void ToolPackage_RemovesOnlySqliteAssetsForUnsupportedHosts()
    {
        var unfiltered = Pack("unfiltered", prune: false);
        var candidate = Pack("candidate", prune: true);

        // The resolved package manifest names the SQLite runtime-target files.
        var sqliteTargets = ResolvedSqliteRuntimeTargets(candidate.AssetsFile);
        Assert.Equal(sqliteTargets.Keys.Order(StringComparer.Ordinal),
            ResolvedSqliteRuntimeTargets(unfiltered.AssetsFile).Keys.Order(StringComparer.Ordinal));
        Assert.Empty(ExpectedRemoved.Except(sqliteTargets.Keys, StringComparer.Ordinal));
        Assert.Empty(ExpectedRetainedSqliteRids.Except(sqliteTargets.Values, StringComparer.Ordinal));

        var unfilteredEntries = ReadEntries(unfiltered.Package);
        var candidateEntries = ReadEntries(candidate.Package);

        // The removal assertion fails on the unfiltered package and passes on the candidate.
        Assert.NotEmpty(PresentSelectedAssets(unfilteredEntries));
        Assert.Empty(PresentSelectedAssets(candidateEntries));

        // Exact removal set; nothing added.
        var removed = unfilteredEntries.Keys.Except(candidateEntries.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        Assert.Equal(ExpectedRemoved.Select(path => ToolRoot + path).Order(StringComparer.Ordinal), removed);
        Assert.Empty(candidateEntries.Keys.Except(unfilteredEntries.Keys, StringComparer.Ordinal));

        // Every retained SQLite RID keeps all of its files.
        var retainedSqlite = sqliteTargets.Where(target => !ExpectedRemoved.Contains(target.Key, StringComparer.Ordinal)).ToList();
        Assert.Equal(ExpectedRetainedSqliteRids.Order(StringComparer.Ordinal),
            retainedSqlite.Select(target => target.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(retainedSqlite, target => !candidateEntries.ContainsKey(ToolRoot + target.Key));

        // Assets of other packages under runtimes/ stay, byte for byte.
        foreach (var asset in EventLogAssets)
            Assert.True(candidateEntries.ContainsKey(ToolRoot + asset), ToolRoot + asset);
        var otherRuntimeAssets = unfilteredEntries.Keys
            .Where(path => path.StartsWith(ToolRoot + "runtimes/", StringComparison.Ordinal) &&
                           !sqliteTargets.ContainsKey(path[ToolRoot.Length..]))
            .ToList();
        Assert.Equal(EventLogAssets.Select(path => ToolRoot + path).Order(StringComparer.Ordinal),
            otherRuntimeAssets.Order(StringComparer.Ordinal));
        foreach (var path in otherRuntimeAssets)
            Assert.True(unfilteredEntries[path].AsSpan().SequenceEqual(candidateEntries[path]), $"{path} differs.");

        // The dependency manifest names no removed asset, and every asset it names is in the package.
        var unfilteredDeps = DepsRuntimeTargets(unfilteredEntries);
        var candidateDeps = DepsRuntimeTargets(candidateEntries);
        Assert.Empty(ExpectedRemoved.Except(unfilteredDeps, StringComparer.Ordinal));
        Assert.Empty(ExpectedRemoved.Intersect(candidateDeps, StringComparer.Ordinal));
        Assert.DoesNotContain(candidateDeps, path => !candidateEntries.ContainsKey(ToolRoot + path));
    }

    private (string Package, string AssetsFile) Pack(string name, bool prune)
    {
        var dir = Path.Combine(_root, name);
        var artifacts = Path.Combine(dir, "artifacts");
        var output = Path.Combine(dir, "package");
        var project = Path.Combine(TestRepoRoot.Find(), "src", "Lurp.csproj");
        var result = TestProcess.Run("dotnet",
        [
            "pack", project, "--configuration", "Release", "--nologo",
            "--artifacts-path", artifacts, "--output", output,
            $"-p:LurpPruneSqliteNativeAssets={(prune ? "true" : "false")}",
        ], PackTimeout);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        var package = Assert.Single(Directory.GetFiles(output, "*.nupkg"));
        var assets = Path.Combine(artifacts, "obj", "Lurp", "project.assets.json");
        Assert.True(File.Exists(assets), assets);
        return (package, assets);
    }

    /// <summary>Package-relative path → RID of each runtime target of the native SQLite package.</summary>
    private static Dictionary<string, string> ResolvedSqliteRuntimeTargets(string assetsFile)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
        var target = Assert.Single(document.RootElement.GetProperty("targets").EnumerateObject());
        var library = Assert.Single(target.Value.EnumerateObject(),
            entry => entry.Name.StartsWith(SqliteNativePackageId + "/", StringComparison.Ordinal));
        return library.Value.GetProperty("runtimeTargets").EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value.GetProperty("rid").GetString()!, StringComparer.Ordinal);
    }

    private static Dictionary<string, byte[]> ReadEntries(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            // The core-properties part has a random name in every pack.
            if (entry.FullName.StartsWith(CorePropertiesPrefix, StringComparison.Ordinal) || entry.FullName.EndsWith('/'))
                continue;
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            entries.Add(entry.FullName, buffer.ToArray());
        }

        return entries;
    }

    private static List<string> PresentSelectedAssets(Dictionary<string, byte[]> entries) =>
        ExpectedRemoved.Where(path => entries.ContainsKey(ToolRoot + path)).ToList();

    private static HashSet<string> DepsRuntimeTargets(Dictionary<string, byte[]> entries)
    {
        using var document = JsonDocument.Parse(entries[ToolRoot + "Lurp.deps.json"]);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
        foreach (var library in target.Value.EnumerateObject())
            if (library.Value.TryGetProperty("runtimeTargets", out var runtimeTargets))
                foreach (var asset in runtimeTargets.EnumerateObject())
                    paths.Add(asset.Name);
        return paths;
    }
}
