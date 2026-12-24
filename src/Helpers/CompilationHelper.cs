using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Lurp.Helpers;

internal static class CompilationHelper
{
    internal static readonly AsyncLocal<Action<string>?> CompilationRequestObserver = new();

    internal static Task<Compilation?> GetCompilationAsync(Project project, CancellationToken cancellationToken)
    {
        CompilationRequestObserver.Value?.Invoke(project.Name);
        return project.GetCompilationAsync(cancellationToken);
    }

    public static async IAsyncEnumerable<(Project Project, Compilation Compilation)> GetAllAsync(
        Solution solution,
        Action<string>? logWarning = null,
        Func<Project, bool>? include = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var project in solution.Projects)
        {
            if (include != null && !include(project))
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            var compilation = await GetCompilationAsync(project, cancellationToken)
                .ConfigureAwait(false);
            if (compilation == null)
            {
                // MSBuildWorkspace loads a project shell for a language it does not
                // support (VB/F#) but returns no compilation for it. That skip is a
                // declared boundary (non_csharp_projects), not a full-index failure.
                logWarning?.Invoke($"Project '{project.Name}' ({project.Language}) has no C# compilation and is skipped. " +
                                   "Non-C# projects are a declared boundary (non_csharp_projects).");
                continue;
            }

            yield return (project, compilation);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    internal static List<DiagnosticRecord> GetCompilerDiagnostics(
        string projectName,
        Compilation compilation,
        List<CompilationFactExtractor.ExtractionMeasurement>? measurements,
        EdgeLocationResolver? locations) =>
        InCanonicalOrder(CollectCompilerDiagnostics(projectName, compilation, measurements, locations, null, null));

    internal static List<DiagnosticRecord> InCanonicalOrder(List<DiagnosticRecord> records) =>
        records.OrderBy(r => r.ProjectName, StringComparer.Ordinal)
            .ThenBy(r => r.DocumentPath, StringComparer.Ordinal)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ThenBy(r => r.StartLine)
            .ThenBy(r => r.StartColumn)
            .ThenBy(r => r.EndLine)
            .ThenBy(r => r.EndColumn)
            .ThenBy(r => r.Severity, StringComparer.Ordinal)
            .ThenBy(r => r.Message, StringComparer.Ordinal)
            .ToList();

    private static List<DiagnosticRecord> CollectCompilerDiagnostics(
        string projectName,
        Compilation compilation,
        List<CompilationFactExtractor.ExtractionMeasurement>? measurements,
        EdgeLocationResolver? locations,
        Project? project,
        string? solutionCache)
    {
        var allocatedBefore = measurements != null ? GC.GetAllocatedBytesForCurrentThread() : 0;
        var stopwatch = measurements != null ? Stopwatch.StartNew() : null;

        var results = new List<DiagnosticRecord>();

        var diagnostics = compilation.GetDiagnostics();
        foreach (var diag in diagnostics)
            results.Add(ToRecord(diag, projectName, locations, project, solutionCache));

        if (stopwatch != null)
        {
            stopwatch.Stop();
            measurements!.Add(new CompilationFactExtractor.ExtractionMeasurement(
                "CompilerDiagnostics",
                stopwatch.ElapsedMilliseconds,
                GC.GetAllocatedBytesForCurrentThread() - allocatedBefore));
        }

        return results;
    }

    private static DiagnosticRecord ToRecord(
        Diagnostic diagnostic, string projectName, EdgeLocationResolver? locations, Project? project, string? solutionCache)
    {
        var loc = diagnostic.Location;
        int? startLine = null, startColumn = null, endLine = null, endColumn = null;
        string? documentPath = null;

        if (loc is { IsInSource: true, SourceTree: not null })
        {
            var span = loc.GetLineSpan();
            documentPath = locations?.ResolveDocumentId(loc.SourceTree)?.RelativePath;
            if (documentPath == null &&
                (locations == null || project?.GetDocument(loc.SourceTree) is Document and not SourceGeneratedDocument))
            {
                var filePath = loc.SourceTree.FilePath;
                // Keep the obj/ path for redirected build outputs. The diagnostics filter uses it.
                var cachePath = solutionCache != null && Path.IsPathRooted(filePath)
                    ? LurpCache.TryGetCacheRelativePath(filePath, solutionCache)
                    : null;
                documentPath = cachePath == null ? filePath : PathNormalizer.ToForwardSlash(cachePath);
            }
            startLine = span.StartLinePosition.Line;
            startColumn = span.StartLinePosition.Character;
            endLine = span.EndLinePosition.Line;
            endColumn = span.EndLinePosition.Character;
        }

        return new DiagnosticRecord
        {
            ProjectName = projectName,
            DocumentPath = documentPath,
            Severity = diagnostic.Severity.ToString(),
            Id = diagnostic.Id,
            Message = diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StartLine = startLine,
            StartColumn = startColumn,
            EndLine = endLine,
            EndColumn = endColumn
        };
    }

    public static List<DiagnosticRecord> GetDiagnostics(Project project, Compilation compilation, Action<string>? logWarning)
    {
        return GetDiagnostics(project, compilation, logWarning, measurements: null, skipAnalyzers: false);
    }

    internal static List<DiagnosticRecord> GetDiagnostics(
        Project project,
        Compilation compilation,
        Action<string>? logWarning,
        List<CompilationFactExtractor.ExtractionMeasurement>? measurements,
        bool skipAnalyzers = false,
        EdgeLocationResolver? locations = null)
    {
        var solutionCache = locations != null && project.Solution.FilePath is { } path
            ? LurpCache.ResolveSolutionCacheDir(path)
            : null;
        // Start with compiler diagnostics (covers CS8019/CS8933 etc.)
        var results = CollectCompilerDiagnostics(project.Name, compilation, measurements, locations, project, solutionCache);

        if (!skipAnalyzers && project.AnalyzerReferences.Count != 0)
            AddAnalyzerDiagnostics(project, compilation, logWarning, measurements, locations, solutionCache, results);

        return InCanonicalOrder(results);
    }

    private static void AddAnalyzerDiagnostics(
        Project project,
        Compilation compilation,
        Action<string>? logWarning,
        List<CompilationFactExtractor.ExtractionMeasurement>? measurements,
        EdgeLocationResolver? locations,
        string? solutionCache,
        List<DiagnosticRecord> results)
    {
        var allocatedBefore = measurements != null ? GC.GetAllocatedBytesForCurrentThread() : 0;
        var stopwatch = measurements != null ? Stopwatch.StartNew() : null;

        try
        {
            var collected = CollectAnalyzerDiagnosticsAsync(
                project, compilation, locations, solutionCache, collectMeasurement: false, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (collected.Warning != null)
                logWarning?.Invoke(collected.Warning);
            results.AddRange(collected.Diagnostics);
        }
        finally
        {
            if (stopwatch != null)
            {
                stopwatch.Stop();
                measurements!.Add(new CompilationFactExtractor.ExtractionMeasurement(
                    "AnalyzerDiagnostics",
                    stopwatch.ElapsedMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread() - allocatedBefore));
            }
        }
    }

    internal sealed record AnalyzerDiagnosticsResult(
        string ProjectName,
        List<DiagnosticRecord> Diagnostics,
        string? Warning,
        CompilationFactExtractor.ExtractionMeasurement? Measurement);

    internal static async Task<AnalyzerDiagnosticsResult> CollectAnalyzerDiagnosticsAsync(
        Project project,
        Compilation compilation,
        EdgeLocationResolver? locations,
        string? solutionCache,
        bool collectMeasurement,
        CancellationToken cancellationToken)
    {
        var stopwatch = collectMeasurement ? Stopwatch.StartNew() : null;
        var diagnostics = new List<DiagnosticRecord>();
        string? warning = null;

        try
        {
            var analyzers = project.AnalyzerReferences
                .SelectMany(r => r.GetAnalyzers(project.Language))
                .ToImmutableArray();
            if (analyzers.Length > 0)
            {
                var options = new CompilationWithAnalyzersOptions(
                    project.AnalyzerOptions,
                    onAnalyzerException: null,
                    concurrentAnalysis: false,
                    logAnalyzerExecutionTime: false);
                var withAnalyzers = compilation.WithAnalyzers(analyzers, options);
                var analyzerDiags = await withAnalyzers.GetAnalyzerDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
                foreach (var diag in analyzerDiags)
                    diagnostics.Add(ToRecord(diag, project.Name, locations, project, solutionCache));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warning = $"WARNING: Analyzer diagnostics for project '{project.Name}' are not stored: {ex.GetType().Name}: {ex.Message}. Compiler diagnostics are stored.";
        }
        finally
        {
            stopwatch?.Stop();
        }

        var measurement = stopwatch != null
            ? new CompilationFactExtractor.ExtractionMeasurement("AnalyzerDiagnostics", stopwatch.ElapsedMilliseconds, 0)
            : null;
        return new AnalyzerDiagnosticsResult(project.Name, diagnostics, warning, measurement);
    }
}

internal sealed class ParallelAnalyzerBatch : IAsyncDisposable
{
    private readonly string? _solutionCache;
    private readonly bool _collectMeasurements;
    private readonly SemaphoreSlim _semaphore;
    private readonly CancellationTokenSource _cts;
    private readonly List<Task<CompilationHelper.AnalyzerDiagnosticsResult>> _tasks = [];
    private bool _completed;

    public ParallelAnalyzerBatch(string? solutionCache, bool collectMeasurements, CancellationToken cancellationToken, int? maxConcurrency = null)
    {
        _solutionCache = solutionCache;
        _collectMeasurements = collectMeasurements;
        _semaphore = new SemaphoreSlim(Math.Max(1, maxConcurrency ?? Environment.ProcessorCount));
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public void Enqueue(Project project, Compilation compilation, EdgeLocationResolver? locations)
    {
        if (project.AnalyzerReferences.Count == 0)
            return;

        _tasks.Add(Task.Run(async () =>
        {
            await _semaphore.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                return await CompilationHelper.CollectAnalyzerDiagnosticsAsync(
                    project, compilation, locations, _solutionCache, _collectMeasurements, _cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _semaphore.Release();
            }
        }, CancellationToken.None));
    }

    public async Task<IReadOnlyList<CompilationHelper.AnalyzerDiagnosticsResult>> CompleteAsync()
    {
        if (_tasks.Count == 0)
        {
            _completed = true;
            return [];
        }

        var results = await Task.WhenAll(_tasks).ConfigureAwait(false);
        _completed = true;
        return results
            .OrderBy(static r => r.ProjectName, StringComparer.Ordinal)
            .ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_completed && _tasks.Count > 0)
        {
            _cts.Cancel();
            try
            {
                await Task.WhenAll(_tasks).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _semaphore.Dispose();
        _cts.Dispose();
    }
}
