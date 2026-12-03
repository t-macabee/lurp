using Lurp.Workspace;
using Microsoft.CodeAnalysis;

namespace Lurp.Tests;

/// <summary>
/// Contract tests for <see cref="WorkspaceLoader" /> load-diagnostic reporting.
/// Roslyn reports each MSBuild error and each MSBuild warning as a
/// <see cref="WorkspaceDiagnosticKind.Failure" /> item, so the heading names
/// errors and warnings together and does not claim a severity. Items of kind
/// <see cref="WorkspaceDiagnosticKind.Warning" /> are not printed, and a clean
/// load stays silent.
/// </summary>
public sealed class WorkspaceLoaderDiagnosticsTests
{
    [Fact]
    public async Task LoadAsync_ListsFailureKindItemsUnderOneHeadingAndSkipsWarningKind()
    {
        var sink = new CapturingOutputSink();
        var diagnostics = new[]
        {
            new WorkspaceDiagnostic(WorkspaceDiagnosticKind.Warning, "warning that must not be printed"),
            new WorkspaceDiagnostic(WorkspaceDiagnosticKind.Failure, "design-time build failed")
        };

        using var workspace = new AdhocWorkspace();
        using var loader = CreateLoader(workspace, sink, diagnostics);
        await loader.LoadAsync("unused.sln", Path.GetTempPath(), CancellationToken.None);

        Assert.Contains("WARNING: the workspace load reported 1 error(s) or warning(s):", sink.ErrorLines);
        Assert.Contains("  - design-time build failed", sink.ErrorLines);
        Assert.DoesNotContain(sink.ErrorLines, l => l.Contains("failure-level", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.ErrorLines, l => l.Contains("warning that must not be printed"));
    }

    [Fact]
    public async Task LoadAsync_WarningOnlyDiagnostics_WritesNothingToErrorOutput()
    {
        var sink = new CapturingOutputSink();
        var diagnostics = new[]
        {
            new WorkspaceDiagnostic(WorkspaceDiagnosticKind.Warning, "normal load noise")
        };

        using var workspace = new AdhocWorkspace();
        using var loader = CreateLoader(workspace, sink, diagnostics);
        await loader.LoadAsync("unused.sln", Path.GetTempPath(), CancellationToken.None);

        Assert.Empty(sink.ErrorLines);
    }

    private static WorkspaceLoader CreateLoader(AdhocWorkspace workspace, CapturingOutputSink sink, IReadOnlyList<WorkspaceDiagnostic> diagnostics)
    {
        return new WorkspaceLoader(
            (_, _) => Task.FromResult(workspace.CurrentSolution),
            sink,
            diagnostics);
    }
}

/// <summary>
/// A real workspace load of a project whose target before <c>CoreCompile</c> raises an
/// MSBuild warning. Oracle: <c>dotnet build</c> of the same fixture prints
/// <c>warning PROBE001: probe warning before CoreCompile</c>. Roslyn 5.12.0
/// (<c>DiagnosticReporter.Report(IEnumerable&lt;DiagnosticLogItem&gt;)</c>) reports the item
/// as <see cref="WorkspaceDiagnosticKind.Failure" /> with its message and without its code,
/// as README "Known limitations" states.
/// </summary>
[Trait("Category", "Slow")]
public sealed class WorkspaceLoaderMSBuildWarningTests : IntegrationTestBase
{
    private const string WarningText = "probe warning before CoreCompile";

    [Fact]
    public async Task MSBuildWarning_ShowsAsOneItemUnderTheLoadHeading()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = "namespace App; public class C { }"
        });
        var projectPath = Path.Combine(TestDir, "src", "App", "App.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            $"""
              <Target Name="ProbeWarning" BeforeTargets="CoreCompile">
                <Warning Code="PROBE001" Text="{WarningText}" />
              </Target>
            </Project>
            """, StringComparison.Ordinal));
        RestoreSolution();

        var sink = new CapturingOutputSink();
        using (var loader = new WorkspaceLoader(sink))
            await loader.LoadAsync(SolutionPath, TestDir, CancellationToken.None);

        var lines = sink.ErrorLines.ToList();
        var heading = lines.FindIndex(l => l.StartsWith("WARNING: the workspace load reported ", StringComparison.Ordinal));
        Assert.True(heading >= 0, string.Join(Environment.NewLine, lines));
        Assert.EndsWith(" error(s) or warning(s):", lines[heading]);
        var item = Assert.Single(lines.Skip(heading + 1), l => l.Contains(WarningText, StringComparison.Ordinal));
        Assert.StartsWith("  - ", item);
        Assert.DoesNotContain("PROBE001", item);
    }
}
