using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.CodeAnalysis;

namespace Lurp.Workspace;

/// <summary>How much of a project's compilation Roslyn actually managed to bind.</summary>
internal enum CompilationReadability
{
    /// <summary>Reference resolution succeeded. Binding results are trustworthy.</summary>
    Readable,

    /// <summary>
    ///     Core reference assemblies are missing. Nothing this compilation reports about
    ///     symbol relationships can be trusted, including the absence of a relationship.
    /// </summary>
    Blind
}

/// <summary>
///     Classifies compilations before extraction runs, so an unreadable project is
///     reported as unreadable instead of being indexed into a confident empty graph.
/// </summary>
/// <remarks>
///     MSBuildWorkspace does not throw when project evaluation fails. It returns a
///     project whose metadata references were never resolved, and Roslyn then reports
///     CS0518 ("predefined type 'System.Object' is not defined") across every document.
///     Extraction over such a compilation still succeeds mechanically : it yields
///     declarations with almost no edges : and a capsule built from it reports
///     "directCallers: []" as a proved absence rather than as an inability to look.
///     This gate exists to make that state unrepresentable.
/// </remarks>
internal static class WorkspaceLoadGate
{
    internal static CompilationReadability Classify(Compilation compilation)
    {
        // System.Object binding to an error type means the compilation has no corlib:
        // MSBuild never handed Roslyn a reference set. That is always an environment
        // fault (missing restore, absent SDK, uninstalled target framework) and never
        // a property of the source under analysis.
        var objectType = compilation.GetSpecialType(SpecialType.System_Object);
        return objectType.TypeKind == TypeKind.Error
            ? CompilationReadability.Blind
            : CompilationReadability.Readable;
    }

    /// <summary>
    ///     Records every document of an unreadable project as unresolved, so capsules
    ///     anchored in it can distinguish "no relationships exist" from "no relationships
    ///     were observable". One record per document keeps the blind set document-precise
    ///     and reuses the existing incompleteness channel end to end.
    /// </summary>
    internal static List<BindingIncompletenessRecord> DescribeBlindProject(
        string projectName, IReadOnlyDictionary<SyntaxTree, DocumentId> documentIds)
    {
        var records = documentIds.Values.Distinct()
            .Select(id => new BindingIncompletenessRecord(
                projectName,
                id.RelativePath,
                BindingIncompletenessReason.ProjectUnreadable,
                1,
                VersionConstants.ExtractorVersion))
            .ToList();

        // A project with no syntax trees still needs one project-scoped marker.
        if (records.Count == 0)
            records.Add(new BindingIncompletenessRecord(
                projectName,
                null,
                BindingIncompletenessReason.ProjectUnreadable,
                1,
                VersionConstants.ExtractorVersion));

        return records;
    }

    /// <summary>
    ///     Returns project names whose evaluated <c>ProjectAssetsFile</c> is missing.
    ///     Without this file MSBuildWorkspace cannot resolve project-to-project or
    ///     package references, producing phantom diagnostics and silently dropping
    ///     edges — even when <see cref="Classify" /> would not flag the project as
    ///     blind because the SDK/resolved corlib is present.
    /// </summary>
    internal static List<string> GetUnrestoredProjectNames(
        Solution solution, string solutionPath, IOutputSink output, CancellationToken cancellationToken = default)
    {
        var globalProperties = LurpCache.CreateWorkspaceGlobalProperties(solutionPath);
        // Roslyn supplies SolutionDir when it opens a solution.
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        globalProperties["SolutionDir"] = Path.EndsInDirectorySeparator(solutionDir)
            ? solutionDir
            : solutionDir + Path.DirectorySeparatorChar;
        var projectPaths = solution.Projects.Select(project => project.FilePath).OfType<string>()
            .Distinct(PathNormalizer.PathComparer).ToArray();
        var results = new (bool Missing, string? Error)[projectPaths.Length];
        var context = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);

        // Each worker owns its collection. They share the evaluation cache.
        Parallel.For(0, projectPaths.Length,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4 },
            () => new ProjectOptions
            {
                ProjectCollection = new ProjectCollection(),
                GlobalProperties = globalProperties,
                EvaluationContext = context
            },
            (index, _, options) =>
            {
                results[index] = CheckRestoreAssets(projectPaths[index], options);
                return options;
            },
            options => options.ProjectCollection.Dispose());

        var unrestored = new List<string>();
        for (var index = 0; index < projectPaths.Length; index++)
        {
            var path = projectPaths[index];
            var (missing, error) = results[index];
            if (error != null)
                output.WriteErrorLine($"WARNING: Could not check restore assets for '{path}'. {error}");
            if (missing)
                unrestored.Add(Path.GetFileNameWithoutExtension(path));
        }

        return unrestored;
    }

    private static (bool Missing, string? Error) CheckRestoreAssets(string path, ProjectOptions options)
    {
        try
        {
            // Read the evaluated property without creating an editable project model.
            var project = ProjectInstance.FromFile(path, options);
            var assetsPath = project.GetPropertyValue("ProjectAssetsFile");
            var missing = string.IsNullOrEmpty(assetsPath) ||
                          !File.Exists(Path.Combine(project.Directory, assetsPath));
            return (missing, null);
        }
        catch (InvalidProjectFileException ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    ///     Operator-facing remediation for a blind project. The failure is in the build
    ///     environment, so the message names what to run rather than what went wrong.
    /// </summary>
    internal static string DescribeRemediation(IReadOnlyCollection<string> blindProjects)
    {
        var names = string.Join(", ", blindProjects.OrderBy(static name => name, StringComparer.Ordinal));
        return $"No metadata references resolved for: {names}. "
               + "The compilation had no corlib, so no call graph can be derived from it. "
               + "This is a build-environment fault, not a source defect : run 'dotnet restore' on the "
               + "solution and confirm the required SDK and target frameworks are installed, then re-index.";
    }

    /// <summary>
    ///     Operator-facing warning for projects whose restore assets are missing.
    /// </summary>
    internal static string DescribeUnrestored(IReadOnlyCollection<string> unrestoredProjects)
    {
        var names = string.Join(", ", unrestoredProjects.OrderBy(static name => name, StringComparer.Ordinal));
        return $"project.assets.json missing for: {names}. "
               + "Run 'dotnet restore' on the solution before indexing — "
               + "without it MSBuildWorkspace cannot resolve project-to-project references, "
               + "which produces phantom diagnostics and silently drops edges.";
    }
}
