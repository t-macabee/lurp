using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Lurp.Workspace;

/// <summary>
///     Finds the analyzer and generator assemblies that the hosted Roslyn does not load. Roslyn
///     reports such a failure only through <see cref="AnalyzerFileReference.AnalyzerLoadFailed" />,
///     and only to a handler that is attached when the reference first creates its extensions.
///     The check therefore loads each assembly through a new reference with the same loader, so
///     it sees the failure whether or not Roslyn already loaded the original reference.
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
            var references = project.AnalyzerReferences
                .OfType<AnalyzerFileReference>()
                .DistinctBy(static reference => reference.FullPath, PathNormalizer.PathComparer)
                .OrderBy(static reference => reference.FullPath, StringComparer.Ordinal);
            foreach (var reference in references)
            {
                if (!failureByPath.TryGetValue(reference.FullPath, out var failure))
                    failureByPath[reference.FullPath] = failure = FirstFailure(reference);
                if (failure is null)
                    continue;

                counts[project.Name] = counts.GetValueOrDefault(project.Name) + 1;
                output.WriteErrorLine(
                    $"WARNING: Project '{project.Name}': analyzer or generator assembly '{Path.GetFileName(reference.FullPath)}' " +
                    $"did not load ({failure.ErrorCode}: {Describe(failure)}). Its diagnostics and generated code are missing from the index.");
            }
        }

        return counts;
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
