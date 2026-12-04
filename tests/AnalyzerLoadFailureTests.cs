using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection;
using System.Runtime.Loader;

namespace Lurp.Tests;

/// <summary>
///     An analyzer reference that Roslyn refuses to load must show as a warning and as one
///     project-scoped <c>analyzer_load_failed</c> binding-incompleteness row. The fixture
///     analyzer references <c>Microsoft.CodeAnalysis</c> 99.0.0.0, so Roslyn raises
///     <c>AnalyzerLoadFailed</c> with <c>FailureErrorCode.ReferencesNewerCompiler</c> for it.
/// </summary>
[Trait("Category", "Slow")]
public sealed class AnalyzerLoadFailureTests : IntegrationTestBase
{
    private const string ProjectName = "App";
    private const string AnalyzerFileName = "NewerCompilerAnalyzer.dll";
    private const string AnalyzerLoadFailed = "analyzer_load_failed";

    [SkippableFact]
    public async Task UnreadableAnalyzer_WarnsAndRecordsOneProjectRow()
    {
        Skip.If(!OperatingSystem.IsLinux(), "Linux file permissions are required.");
        var analyzerPath = CreateFixture();
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(analyzerPath, UnixFileMode.None);
        try
        {
            try
            {
                using var stream = File.OpenRead(analyzerPath);
                Skip.If(true, "The test process can read the analyzer despite its permissions.");
            }
            catch (UnauthorizedAccessException)
            {
            }

            var sink = new CapturingOutputSink();
            string snapshotId;
            using (var store = OpenStore(DbPath))
                snapshotId = await IndexRunner.RunAsync(store, SolutionPath, [], "full", output: sink);

            Assert.Single(sink.ErrorLines, line => line.Contains(AnalyzerFileName, StringComparison.Ordinal)
                && line.Contains("did not load", StringComparison.Ordinal));
            Assert.Equal([$"{ProjectName}||1"], AnalyzerRows(DbPath, snapshotId));
        }
        finally
        {
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(analyzerPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task MissingAnalyzer_WarnsAndRecordsOneProjectRow()
    {
        const string missingFileName = "NoSuchAnalyzer.dll";
        var analyzerPath = Path.Combine("missing", missingFileName);
        CreateFixture(analyzerPath);

        var sink = new CapturingOutputSink();
        string snapshotId;
        using (var store = OpenStore(DbPath))
            snapshotId = await IndexRunner.RunAsync(store, SolutionPath, [], "full", output: sink);

        var warning = Assert.Single(sink.ErrorLines, line => line.Contains(missingFileName, StringComparison.Ordinal));
        Assert.StartsWith(
            $"WARNING: Project '{ProjectName}': analyzer or generator assembly '{missingFileName}' did not load (Unresolved: ",
            warning);
        Assert.Contains(Path.Combine(TestDir, "src", ProjectName, analyzerPath), warning);
        Assert.Equal([$"{ProjectName}||1"], AnalyzerRows(DbPath, snapshotId));
    }

    [Fact]
    public async Task NewerCompilerAnalyzer_WarnsAndRecordsOneProjectRow()
    {
        CreateFixture();

        var sink = new CapturingOutputSink();
        string snapshotId;
        using (var store = OpenStore(DbPath))
            snapshotId = await IndexRunner.RunAsync(store, SolutionPath, [], "full", output: sink);

        var warning = Assert.Single(sink.ErrorLines, line => line.Contains(AnalyzerFileName, StringComparison.Ordinal));
        Assert.StartsWith(
            $"WARNING: Project '{ProjectName}': analyzer or generator assembly '{AnalyzerFileName}' did not load (ReferencesNewerCompiler: ",
            warning);
        Assert.Contains("99.0.0.0", warning);
        Assert.EndsWith("). Its diagnostics and generated code are missing from the index.", warning);

        using var read = OpenStore(DbPath);
        var row = Assert.Single(read.GetBindingIncompleteness(snapshotId), r => r.Reason == AnalyzerLoadFailed);
        Assert.Equal(ProjectName, row.ProjectName);
        Assert.Null(row.DocumentPath);
        Assert.Equal(1, row.Count);
    }

    [Fact]
    public async Task NewerCompilerAnalyzer_IncrementalAndFullGiveTheSameRows()
    {
        CreateFixture();
        await RunFullIndexAsync(DbPath);
        WriteFile(ProjectName, "Hidden.cs",
            "namespace App; internal sealed class Hidden { internal void Never() { } internal void Later() { } }");

        var (incrementalId, output) = await RunIndexAsync("incremental");
        Assert.DoesNotContain("Falling back to full index", output);
        var fullDbPath = Path.Combine(TestDir, "full.db");
        var fullId = await RunFullIndexAsync(fullDbPath);

        Assert.Equal(fullId, incrementalId);
        Assert.Equal(AnalyzerRows(fullDbPath, fullId), AnalyzerRows(DbPath, incrementalId));
        Assert.Single(AnalyzerRows(DbPath, incrementalId));
    }

    [Fact]
    public async Task NewerCompilerAnalyzer_DoesNotLeaveADiskLoadedAssembly()
    {
        var analyzerPath = CreateFixture();

        var sink = new CapturingOutputSink();
        using (var store = OpenStore(DbPath))
            await IndexRunner.RunAsync(store, SolutionPath, [], "full", output: sink);

        // A disk load maps the DLL into a non-collectible context; the mapping keeps
        // the file locked on Windows even after the workspace is disposed.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var diskLoaded = LoadedAssemblies()
            .Select(assembly => assembly.Location)
            .Where(location => !string.IsNullOrEmpty(location));
        Assert.DoesNotContain(diskLoaded, location => PathNormalizer.PathComparer.Equals(location, analyzerPath));
    }

    [Fact]
    public async Task NewerCompilerAnalyzer_MakesUnreferencedSymbolsUnresolved()
    {
        CreateFixture();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 500, null);
        var never = Assert.Single(page.Candidates, c => c.SymbolId.StartsWith("M:App.Hidden.Never", StringComparison.Ordinal));
        Assert.Equal("unresolved", never.Status);
        Assert.Equal("binding_incompleteness", never.Reason);
    }

    private static List<string> AnalyzerRows(string dbPath, string snapshotId)
    {
        using var store = OpenStore(dbPath);
        return
        [
            .. store.GetBindingIncompleteness(snapshotId)
                .Where(r => r.Reason == AnalyzerLoadFailed)
                .Select(r => $"{r.ProjectName}|{r.DocumentPath}|{r.Count}")
                .Order(StringComparer.Ordinal)
        ];
    }

    private static IEnumerable<Assembly> LoadedAssemblies()
    {
        foreach (var context in AssemblyLoadContext.All)
        {
            Assembly[] assemblies;
            try
            {
                assemblies = [.. context.Assemblies];
            }
            catch (InvalidOperationException)
            {
                // A context that is already unloading can refuse enumeration.
                continue;
            }

            foreach (var assembly in assemblies)
                yield return assembly;
        }
    }

    private string CreateFixture(string? analyzerPath = null)
    {
        analyzerPath ??= NewerCompilerAnalyzer.Write(Path.Combine(TestDir, "analyzers"));
        CreateProject(ProjectName, new Dictionary<string, string>
        {
            ["Hidden.cs"] = "namespace App; internal sealed class Hidden { internal void Never() { } }"
        });
        var projectPath = Path.Combine(TestDir, "src", ProjectName, ProjectName + ".csproj");
        var project = File.ReadAllText(projectPath);
        File.WriteAllText(projectPath, project.Replace("</Project>",
            $"""
              <ItemGroup>
                <Analyzer Include="{analyzerPath}" />
              </ItemGroup>
            </Project>
            """, StringComparison.Ordinal));
        RestoreSolution();
        return Path.IsPathFullyQualified(analyzerPath)
            ? analyzerPath
            : Path.GetFullPath(analyzerPath, Path.Combine(TestDir, "src", ProjectName));
    }
}

/// <summary>
///     Builds an analyzer assembly against a stub <c>Microsoft.CodeAnalysis</c> 99.0.0.0, the
///     way Roslyn's own tests build a <c>ReferencesNewerCompiler</c> case.
/// </summary>
internal static class NewerCompilerAnalyzer
{
    internal static string Write(string directory)
    {
        Directory.CreateDirectory(directory);
        var frameworkReferences = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll")
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();

        var stubPath = Path.Combine(directory, "stub", "Microsoft.CodeAnalysis.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(stubPath)!);
        Emit("Microsoft.CodeAnalysis", """
            [assembly: System.Reflection.AssemblyVersion("99.0.0.0")]
            namespace Microsoft.CodeAnalysis.Diagnostics
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class DiagnosticAnalyzerAttribute : System.Attribute
                {
                    public DiagnosticAnalyzerAttribute(string firstLanguage, params string[] additionalLanguages) { }
                }

                public abstract class DiagnosticAnalyzer { }
            }
            """, frameworkReferences, stubPath);

        var analyzerPath = Path.Combine(directory, "NewerCompilerAnalyzer.dll");
        Emit("NewerCompilerAnalyzer", """
            [Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer("C#")]
            public sealed class NewerCompilerProbe : Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer { }
            """, [.. frameworkReferences, MetadataReference.CreateFromFile(stubPath)], analyzerPath);
        return analyzerPath;
    }

    private static void Emit(string assemblyName, string source, IEnumerable<MetadataReference> references, string path)
    {
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }
}
