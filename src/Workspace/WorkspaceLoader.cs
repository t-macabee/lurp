using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;
using System.Diagnostics;

namespace Lurp.Workspace;

/// <summary>
///     Owns workspace acquisition for indexing: MSBuild registration, workspace
///     creation, solution loading, language-version recovery, and disposal.
///     After MSBuild loads the solution, C# projects in <c>Parse</c> mode use
///     <c>None</c> to match the compiler. Extraction uses the recovered solution.
/// </summary>
internal sealed class WorkspaceLoader : IDisposable
{
    private readonly Func<string, CancellationToken, Task<Solution>> _openSolutionAsync;
    private readonly IOutputSink _output;
    private IReadOnlyList<WorkspaceDiagnostic> _loadDiagnostics = [];
    private MSBuildWorkspace? _workspace;
    private NonLockingAnalyzerService? _analyzerService;

    public WorkspaceLoader(IOutputSink? output = null)
    {
        _output = output ?? ConsoleOutputSink.Instance;
        if (MSBuildRegistration.Instance is null)
        {
            var instance = MSBuildRegistration.RegisterOrThrow();

            _output.WriteLine($"MSBuild: {instance.MSBuildPath}");
        }

        _openSolutionAsync = OpenWithWorkspaceAsync;
    }

    /// <summary>
    ///     Test seam: substitutes the solution opener so recovery ordering can be
    ///     verified deterministically without MSBuild. No workspace is created.
    /// </summary>
    internal WorkspaceLoader(Func<string, CancellationToken, Task<Solution>> openSolutionAsync, IOutputSink? output = null, IReadOnlyList<WorkspaceDiagnostic>? loadDiagnostics = null)
    {
        _output = output ?? ConsoleOutputSink.Instance;
        _openSolutionAsync = openSolutionAsync ?? throw new ArgumentNullException(nameof(openSolutionAsync));
        _loadDiagnostics = loadDiagnostics ?? [];
    }

    public void Dispose()
    {
        var workspace = _workspace;
        var analyzerService = _analyzerService;
        _workspace = null;
        _analyzerService = null;

        // Workspace.Dispose does not dispose the analyzer service. Release its load
        // contexts after the workspace, so the shared cache unloads a replaced context only
        // once this workspace no longer uses its analyzers.
        try
        {
            workspace?.Dispose();
        }
        finally
        {
            analyzerService?.Dispose();
        }
    }

    /// <summary>
    ///     Open <paramref name="solutionPath" /> and apply language-version recovery
    ///     to the result before it is returned. The stopwatch and console output
    ///     mirror the previous inline behavior: timing covers workspace creation
    ///     and <c>OpenSolutionAsync</c>, and "Loading solution... done (N
    ///     projects)." is written before recovery lines.
    /// </summary>
    public async Task<LoadedSolution> LoadAsync(string solutionPath, string gitRoot, CancellationToken cancellationToken,
        Action<IEnumerable<string>>? captureDeclaredProjects = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        _output.Write("Loading solution... ");

        Solution solution;
        IReadOnlyList<string> unloadedProjects;
        try
        {
            string[]? declaredPaths = null;
            if (captureDeclaredProjects is not null)
            {
                declaredPaths = await ReadDeclaredProjectPathsAsync(solutionPath, cancellationToken);
                captureDeclaredProjects(declaredPaths);
            }
            solution = await _openSolutionAsync(solutionPath, cancellationToken);
            // The injected opener has no solution file or MSBuild workspace.
            unloadedProjects = _workspace is null
                ? []
                : GetUnloadedProjects(declaredPaths ?? await ReadDeclaredProjectPathsAsync(solutionPath, cancellationToken),
                    solution, Path.GetDirectoryName(Path.GetFullPath(solutionPath))!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var fullPath = Path.GetFullPath(solutionPath);
            throw new WorkspaceUnreadableException(
                $"Could not open solution '{fullPath}': {ex.Message}", ex,
                $"Check that '{fullPath}' is a valid .sln or .slnx file and that the required .NET SDK is installed.");
        }

        _output.WriteLine($"done ({solution.Projects.Count()} projects).");
        ReportLoadDiagnostics();
        ReportProjectsOutsideRedirect(solution, solutionPath);
        var analyzerLoadFailures = AnalyzerLoadCheck.Report(solution, _output);
        sw.Stop();

        // Restore compiler fidelity: MSBuildWorkspace can silently fall back to
        // C# 7.3 parse options when a project fails to evaluate. Derive each
        // failed project's effective language version from its own inputs
        // (explicit LangVersion, or the target-framework default) without
        // altering projects that evaluated cleanly.
        var recovered = LanguageVersionRecovery.Apply(solution, gitRoot, _loadDiagnostics, _output);

        return new LoadedSolution(recovered, sw.ElapsedMilliseconds)
        {
            UnloadedProjects = unloadedProjects,
            AnalyzerLoadFailures = analyzerLoadFailures
        };
    }

    private async Task<Solution> OpenWithWorkspaceAsync(string solutionPath, CancellationToken cancellationToken)
    {
        _workspace = MSBuildWorkspace.Create(
            LurpCache.CreateWorkspaceGlobalProperties(solutionPath), WorkspaceHostServices.Services);
        _analyzerService = (NonLockingAnalyzerService)_workspace.Services.GetRequiredService<IAnalyzerService>();
        var solution = await _workspace.OpenSolutionAsync(solutionPath, cancellationToken: cancellationToken);
        solution = CompilerDocumentationMode.Apply(solution);
        _loadDiagnostics = _workspace.Diagnostics;
        return solution;
    }

    private static async Task<string[]> ReadDeclaredProjectPathsAsync(string solutionPath, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(solutionPath);
        var serializer = SolutionSerializers.GetSerializerByMoniker(fullPath)
                         ?? throw new InvalidOperationException("Expected a .sln or .slnx file.");
        var declared = await serializer.OpenAsync(fullPath, cancellationToken);
        var solutionDir = Path.GetDirectoryName(fullPath)!;
        return declared.SolutionProjects
            .Where(project => string.Equals(project.Extension, ".csproj", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(project.Extension, ".vbproj", StringComparison.OrdinalIgnoreCase))
            .Select(project => Path.GetFullPath(PathNormalizer.ToForwardSlash(project.FilePath), solutionDir))
            .Distinct(PathNormalizer.PathComparer)
            .ToArray();
    }

    private static string[] GetUnloadedProjects(IEnumerable<string> declaredPaths, Solution solution, string solutionDir)
    {
        var loadedPaths = solution.Projects
            .Where(project => project.Language == LanguageNames.CSharp && project.FilePath != null)
            .Select(project => Path.GetFullPath(project.FilePath!, solutionDir))
            .ToHashSet(PathNormalizer.PathComparer);

        return declaredPaths
            .Where(path => string.Equals(Path.GetExtension(path), ".csproj", StringComparison.OrdinalIgnoreCase))
            .Where(path => !loadedPaths.Contains(path))
            .Select(path => PathNormalizer.ToGitRelativeFromNormalizedRoot(path, solutionDir))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    ///     Prints the workspace diagnostics of kind <see cref="WorkspaceDiagnosticKind.Failure" />.
    ///     Roslyn gives that kind to each MSBuild error and to each MSBuild warning, with the
    ///     text "Msbuild failed when processing the file" and without the MSBuild code. So the
    ///     heading does not claim a severity. Items of kind <see cref="WorkspaceDiagnosticKind.Warning" />
    ///     are Roslyn's own load notes and are not printed.
    /// </summary>
    private void ReportLoadDiagnostics()
    {
        var items = _loadDiagnostics
            .Where(static diagnostic => diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            .ToList();
        if (items.Count == 0)
            return;

        _output.WriteErrorLine();
        _output.WriteErrorLine($"WARNING: the workspace load reported {items.Count} error(s) or warning(s):");
        foreach (var item in items)
            _output.WriteErrorLine($"  - {item.Message}");
        _output.WriteErrorLine();
    }

    /// <summary>
    ///     Warns once per project whose design-time intermediate assembly did not land
    ///     under the cache. That happens when a project moves its own intermediate path
    ///     or assigns <c>CustomBeforeMicrosoftCommonTargets</c> in its own body, which
    ///     overwrites the redirect installed by the props file. The project's own build
    ///     hooks still run; only the redirect is lost.
    /// </summary>
    private void ReportProjectsOutsideRedirect(Solution solution, string solutionPath)
    {
        string? cacheObjDir = null;
        foreach (var project in solution.Projects)
        {
            var assemblyPath = project.CompilationOutputInfo.AssemblyPath;
            if (string.IsNullOrEmpty(assemblyPath))
                continue;

            cacheObjDir ??= Path.Combine(LurpCache.ResolveSolutionCacheDir(solutionPath), "obj");
            if (IsUnder(assemblyPath, cacheObjDir))
                continue;

            _output.WriteErrorLine(
                $"WARNING: Project '{project.Name}': the intermediate-output redirect was not applied, so its "
                + $"design-time build files are written under '{Path.GetDirectoryName(assemblyPath)}' in the target tree. "
                + "Declared boundary (intermediate_redirect_not_applied).");
        }
    }

    private static bool IsUnder(string path, string directory)
    {
        var fullPath = Path.GetFullPath(path);
        var fullDirectory = Path.GetFullPath(directory);
        var prefix = fullDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? fullDirectory
            : fullDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, PathNormalizer.PathComparison);
    }
}

/// <summary>The opened and language-version-recovered solution, ready for extraction.</summary>
internal sealed record LoadedSolution(Solution Solution, long LoadElapsedMilliseconds)
{
    public IReadOnlyList<string> UnloadedProjects { get; init; } = [];

    /// <summary>Roslyn project name to the number of analyzer or generator assemblies that did not load.</summary>
    public IReadOnlyDictionary<string, int> AnalyzerLoadFailures { get; init; } = new Dictionary<string, int>();
}
