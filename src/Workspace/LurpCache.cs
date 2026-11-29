using System.Security.Cryptography;
using System.Text;

namespace Lurp.Workspace;

/// <summary>
///     Per-user cache location for the default index database and MSBuild
///     design-time intermediates (audit B2). The location is keyed by the
///     canonical solution path, so the same solution resolves to the same
///     directory regardless of how the path was spelled.
/// </summary>
internal static class LurpCache
{
    private const string RedirectTargetsFileName = "intermediate-redirect.targets";
    private const string RedirectPropsFileName = "intermediate-redirect.props";

    // Two files, imported in two stages. Stage 1 (a props file, imported right after
    // the solution's Directory.Build.props through the CustomAfterDirectoryBuildProps
    // global property) remembers the solution's own CustomBeforeMicrosoftCommonTargets
    // value and points that property at the hook. Stage 2 (the hook) imports the
    // remembered file -- or, when the solution set none, the machine-wide default, with
    // the SDK's own path text -- then sets IntermediateOutputPath and OutputPath.
    //
    // The pair exists because a global property replaces the solution's own value at
    // Microsoft.Common.CurrentVersion.targets:38, and the import at :43 then reads the
    // replaced value; a global property value cannot carry $(...) (verified: it stays
    // literal). Running after Directory.Build.props is what lets stage 1 read the
    // solution's value before it is replaced.
    //
    // The hook must stay on CustomBeforeMicrosoftCommonTargets: the
    // CustomBefore/AfterDirectoryBuildProps pair (Microsoft.Common.props:32,36) runs
    // too early ($(TargetFramework) is empty), and CustomBefore/AfterDirectoryBuildTargets
    // (Microsoft.Common.targets:58,62) runs after CurrentVersion.targets has derived
    // properties from $(IntermediateOutputPath), so generated files (TargetRefPath, TFM
    // attributes, app.config) go back into the target tree.
    //
    // OutputPath is redirected too: PrepareForBuild makes $(OutDir), which would
    // otherwise leave empty bin/<config>/<tfm> directories in the target tree.
    //
    // Known limits: (a) a solution that sets CustomAfterDirectoryBuildProps itself loses
    // that value to Lurp's global -- the redirect still applies and the loss is not
    // detected; (b) a project that assigns CustomBeforeMicrosoftCommonTargets in its own
    // body keeps that hook and loses the redirect -- WorkspaceLoader reports it as the
    // intermediate_redirect_not_applied boundary; (c) no machine-wide
    // Custom.Before.Microsoft.Common.targets exists on the development machine, so only
    // the chained-value branch is exercised by the tests.
    private const string RedirectPropsContent = """
        <Project>
          <PropertyGroup>
            <_LurpPreviousCustomBefore>$(CustomBeforeMicrosoftCommonTargets)</_LurpPreviousCustomBefore>
            <CustomBeforeMicrosoftCommonTargets>$(LurpHookFile)</CustomBeforeMicrosoftCommonTargets>
          </PropertyGroup>
        </Project>
        """;

    private const string RedirectTargetsContent = """
        <Project>
          <PropertyGroup>
            <_LurpChain Condition="'$(_LurpPreviousCustomBefore)' != ''">$(_LurpPreviousCustomBefore)</_LurpChain>
            <_LurpChain Condition="'$(_LurpChain)' == ''">$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.Before.Microsoft.Common.targets</_LurpChain>
          </PropertyGroup>
          <Import Project="$(_LurpChain)" Condition="Exists('$(_LurpChain)')" />
          <PropertyGroup>
            <IntermediateOutputPath>$(LurpIntermediateRootDir)\$(MSBuildProjectName)\$(TargetFramework)\</IntermediateOutputPath>
            <OutputPath>$(LurpIntermediateRootDir)\$(MSBuildProjectName)\$(TargetFramework)\bin\</OutputPath>
          </PropertyGroup>
        </Project>
        """;

    /// <summary>
    ///     <c>&lt;CacheRoot&gt;/&lt;sha256-12&gt;</c> for the canonical solution
    ///     path: the default output directory and the intermediate-redirect root.
    /// </summary>
    public static string ResolveSolutionCacheDir(string solutionPath)
    {
        var key = PathIdentity.CanonicalKey(solutionPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(CacheRoot(), hash[..12]);
    }

    /// <summary>
    ///     The folder that holds every solution cache: <c>%LOCALAPPDATA%\lurp</c> on
    ///     Windows, <c>~/.local/share/lurp</c> on Linux (<c>$XDG_DATA_HOME/lurp</c> when
    ///     that is set). Falls back to the temp folder when the OS gives no
    ///     local-application-data folder.
    /// </summary>
    public static string CacheRoot()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
            root = Path.GetTempPath();

        return Path.Combine(root, "lurp");
    }

    /// <summary>
    ///     The <paramref name="fullPath" /> relative to <paramref name="cacheRoot" />
    ///     (from <see cref="CacheRoot" />), or <see langword="null" /> when the path
    ///     lies outside the cache root. Callers that test many paths resolve the root
    ///     once and pass it in, so the containment rule lives here and cannot drift
    ///     between the build-input capture and the analyzer-config map.
    ///     <see cref="Path.GetRelativePath" /> compares with the OS case rule, and the
    ///     <c>..</c> test runs on <see cref="Path.DirectorySeparatorChar" />, which is
    ///     what that method emits.
    /// </summary>
    public static string? TryGetCacheRelativePath(string fullPath, string cacheRoot)
    {
        var relativePath = Path.GetRelativePath(cacheRoot, fullPath);
        return Path.IsPathRooted(relativePath) || relativePath == ".." ||
               relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? null
            : relativePath;
    }

    /// <summary>Whether <paramref name="fullPath" /> lies under <paramref name="cacheRoot" />.</summary>
    public static bool IsInsideCacheRoot(string fullPath, string cacheRoot) =>
        TryGetCacheRelativePath(fullPath, cacheRoot) is not null;

    /// <summary>
    ///     Global properties for <c>MSBuildWorkspace.Create</c> that redirect every
    ///     project's design-time intermediates into the cache instead of the target
    ///     tree. The <c>CustomAfterDirectoryBuildProps</c> props file (stage 1) chains
    ///     the solution's own <c>CustomBeforeMicrosoftCommonTargets</c> into
    ///     <c>LurpHookFile</c> (stage 2) before replacing it.
    ///     <c>MSBuildProjectExtensionsPath</c> is deliberately left alone: it still
    ///     points at the real <c>obj/</c>, so restore assets resolve. The redirect
    ///     folder is named <c>obj</c> so relocated generated documents are still
    ///     classified as build output by the existing path filter.
    /// </summary>
    public static Dictionary<string, string> CreateWorkspaceGlobalProperties(string solutionPath)
    {
        var cacheDir = ResolveSolutionCacheDir(solutionPath);
        var hookFile = EnsureRedirectFile(cacheDir, RedirectTargetsFileName, RedirectTargetsContent);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CustomAfterDirectoryBuildProps"] = EnsureRedirectFile(cacheDir, RedirectPropsFileName, RedirectPropsContent),
            ["LurpHookFile"] = hookFile,
            ["LurpIntermediateRootDir"] = Path.Combine(cacheDir, "obj")
        };
    }

    private static string EnsureRedirectFile(string cacheDir, string fileName, string content)
    {
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, fileName);
        if (File.Exists(path) && File.ReadAllText(path) == content)
            return path;

        try
        {
            File.WriteAllText(path, content);
        }
        catch (IOException) when (File.Exists(path))
        {
            // A concurrent run wrote the file first; its content is read-only data.
        }

        return path;
    }
}
