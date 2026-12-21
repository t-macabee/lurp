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

    // Stage 1 uses CustomAfterMicrosoftCommonProps. It imports the machine-wide
    // default props file and saves the current CustomBeforeMicrosoftCommonTargets.
    // It runs after Directory.Build.props and the NuGet props imports. The SDK
    // uses CustomAfterDirectoryBuildProps to enable the artifacts layout.
    // Stage 2 imports the saved targets file or the machine-wide default targets
    // file. It then sets IntermediateOutputPath and OutputPath.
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
    // The redirect folder of a project is <project name>-<hash of the project file path>, so two
    // projects with one name in different folders do not share one intermediate directory and
    // overwrite each other's MSBuild-written compile items (AssemblyInfo.cs and others).
    //
    // The SDK finds .editorconfig and .globalconfig files by walking the directories above
    // every Compile item (Microsoft.Managed.Core.targets, _AllDirectoriesAbove), and it
    // does so before this hook is imported. With the redirect, a project that loses its
    // last in-tree source file has no Compile item left in the repository tree and would
    // lose those files. The hook adds the files above the project file, which an in-tree
    // obj directory would have contributed, and excludes the ones the SDK already found.
    //
    // OutputPath is redirected too: PrepareForBuild makes $(OutDir), which would
    // otherwise leave empty bin/<config>/<tfm> directories in the target tree.
    //
    // Known limits: (a) a solution that sets CustomAfterMicrosoftCommonProps itself loses
    // that value to Lurp's global -- the redirect still applies and the loss is not
    // detected; (b) a project that assigns CustomBeforeMicrosoftCommonTargets in its own
    // body keeps that hook and loses the redirect -- WorkspaceLoader reports it as the
    // intermediate_redirect_not_applied boundary; (c) no machine-wide
    // Custom.Before.Microsoft.Common.targets exists on the development machine, so only
    // the chained-value branch is exercised by the tests.
    private const string RedirectPropsContent = """
        <Project>
          <Import Project="$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.After.Microsoft.Common.props"
                  Condition="Exists('$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.After.Microsoft.Common.props')" />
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
            <_LurpProjectDir>$(MSBuildProjectName)-$([MSBuild]::StableStringHash($(MSBuildProjectFullPath)))</_LurpProjectDir>
            <IntermediateOutputPath>$(LurpIntermediateRootDir)\$(_LurpProjectDir)\$(TargetFramework)\</IntermediateOutputPath>
            <OutputPath>$(LurpIntermediateRootDir)\$(_LurpProjectDir)\$(TargetFramework)\bin\</OutputPath>
          </PropertyGroup>
          <ItemGroup>
            <_LurpProjectAnchor Include="$(MSBuildProjectFullPath)" />
            <_LurpDirectoriesAbove Include="@(_LurpProjectAnchor->GetPathsOfAllDirectoriesAbove())" />
          </ItemGroup>
          <ItemGroup Condition="'$(DiscoverEditorConfigFiles)' != 'false'">
            <PotentialEditorConfigFiles Include="@(_LurpDirectoriesAbove->'%(FullPath)'->Distinct()->Combine('.editorconfig'))" Exclude="@(PotentialEditorConfigFiles)" />
            <EditorConfigFiles Include="@(PotentialEditorConfigFiles->Exists())" Exclude="@(EditorConfigFiles)" />
          </ItemGroup>
          <ItemGroup Condition="'$(DiscoverGlobalAnalyzerConfigFiles)' != 'false'">
            <GlobalAnalyzerConfigFiles Include="@(_LurpDirectoriesAbove->'%(FullPath)'->Distinct()->Combine('.globalconfig'))" Exclude="@(GlobalAnalyzerConfigFiles)" />
            <EditorConfigFiles Include="@(GlobalAnalyzerConfigFiles->Exists())" Exclude="@(EditorConfigFiles)" />
          </ItemGroup>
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
    ///     once and pass it in. The containment rule is
    ///     <see cref="PathNormalizer.TryGetRelativePathInside" />, which the intermediate
    ///     document map of <see cref="WorkspaceInfo" /> shares.
    /// </summary>
    public static string? TryGetCacheRelativePath(string fullPath, string cacheRoot) =>
        PathNormalizer.TryGetRelativePathInside(fullPath, cacheRoot);

    /// <summary>Whether <paramref name="fullPath" /> lies under <paramref name="cacheRoot" />.</summary>
    public static bool IsInsideCacheRoot(string fullPath, string cacheRoot) =>
        TryGetCacheRelativePath(fullPath, cacheRoot) is not null;

    /// <summary>
    ///     Global properties for <c>MSBuildWorkspace.Create</c> that redirect every
    ///     project's design-time intermediates into the cache instead of the target
    ///     tree. The <c>CustomAfterMicrosoftCommonProps</c> props file (stage 1) chains
    ///     the solution's own <c>CustomBeforeMicrosoftCommonTargets</c> into
    ///     <c>LurpHookFile</c> (stage 2) before replacing it.
    ///     MSBuild uses the project's <c>MSBuildProjectExtensionsPath</c> to find
    ///     restore assets. The redirect
    ///     folder is named <c>obj</c> so relocated generated documents are still
    ///     classified as build output by the existing path filter.
    /// </summary>
    public static Dictionary<string, string> CreateWorkspaceGlobalProperties(string solutionPath)
    {
        var cacheDir = ResolveSolutionCacheDir(solutionPath);
        var hookFile = EnsureRedirectFile(cacheDir, RedirectTargetsFileName, RedirectTargetsContent);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CustomAfterMicrosoftCommonProps"] = EnsureRedirectFile(cacheDir, RedirectPropsFileName, RedirectPropsContent),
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
