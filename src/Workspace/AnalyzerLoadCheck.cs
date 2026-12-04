using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Lurp.Workspace;

/// <summary>
///     Reports unresolved analyzer references and assemblies that Roslyn fails to load.
///     For a file reference, use a new reference with the same loader. This lets the check
///     receive the load event even if Roslyn already used the original reference.
/// </summary>
internal static class AnalyzerLoadCheck
{
    /// <summary>
    ///     Writes one warning for each assembly that did not load, and returns the number of
    ///     such assemblies for each Roslyn project that has at least one.
    /// </summary>
    internal static IReadOnlyDictionary<string, int> Report(Solution solution, IOutputSink output)
    {
        var failureByPath = new Dictionary<string, AnalyzerLoadFailureEventArgs?>(PathNormalizer.PathComparer);
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var project in solution.Projects.OrderBy(static project => project.Name, StringComparer.Ordinal))
        {
            var projectDirectory = Path.GetDirectoryName(project.FilePath);
            var references = project.AnalyzerReferences
                .Where(static reference => reference is AnalyzerFileReference or UnresolvedAnalyzerReference)
                .Select(reference => (Reference: reference, Path: ResolvePath(reference.FullPath!, projectDirectory)))
                .DistinctBy(static entry => entry.Path, PathNormalizer.PathComparer)
                .OrderBy(static entry => entry.Path, StringComparer.Ordinal);
            foreach (var (reference, path) in references)
            {
                string reason;
                if (reference is AnalyzerFileReference fileReference)
                {
                    if (!failureByPath.TryGetValue(path, out var failure))
                        failureByPath[path] = failure = FirstFailure(fileReference);
                    if (failure is null)
                        continue;

                    reason = $"{failure.ErrorCode}: {Describe(failure)}";
                }
                else
                {
                    reason = $"Unresolved: file not found at '{path}'";
                }

                counts[project.Name] = counts.GetValueOrDefault(project.Name) + 1;
                output.WriteErrorLine(
                    $"WARNING: Project '{project.Name}': analyzer or generator assembly '{Path.GetFileName(path)}' " +
                    $"did not load ({reason}). Its diagnostics and generated code are missing from the index.");
            }
        }

        return counts;
    }

    private static string ResolvePath(string path, string? projectDirectory)
    {
        // Roslyn can keep the relative include path when it cannot resolve the file.
        return projectDirectory is not null && Path.IsPathFullyQualified(projectDirectory) &&
               !Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path, projectDirectory)
            : path;
    }

    /// <summary>
    ///     The first load failure of the assembly, or <c>null</c> when it loads. <c>NoAnalyzers</c> is
    ///     not a failure: the assembly loaded and declares no analyzer or generator.
    /// </summary>
    private static AnalyzerLoadFailureEventArgs? FirstFailure(AnalyzerFileReference reference)
    {
        AnalyzerLoadFailureEventArgs? first = null;
        var probe = new AnalyzerFileReference(reference.FullPath, reference.AssemblyLoader);
        probe.AnalyzerLoadFailed += (_, args) =>
        {
            if (args.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
                first ??= args;
        };
        _ = probe.GetAnalyzersForAllLanguages();
        _ = probe.GetGeneratorsForAllLanguages();
        return first;
    }

    private static string Describe(AnalyzerLoadFailureEventArgs failure)
    {
        // Roslyn leaves the message empty for ReferencesNewerCompiler and gives the version instead.
        var message = failure.ErrorCode == AnalyzerLoadFailureEventArgs.FailureErrorCode.ReferencesNewerCompiler &&
                      string.IsNullOrEmpty(failure.Message)
            ? $"it references compiler version {failure.ReferencedCompilerVersion}, newer than the hosted compiler {WorkspaceInfo.CurrentCompilerVersion}"
            : failure.Message;
        return message.ReplaceLineEndings(" ");
    }
}
