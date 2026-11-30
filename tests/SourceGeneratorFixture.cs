using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace Lurp.Tests;

public sealed class SourceGeneratorFixture : IAsyncLifetime
{
    internal const string Corpus = "SourceGenerators";
    internal const string SharedDirectoryCorpus = "SourceGeneratorSharedDirectory";
    internal const string WebAssembly = "|Web, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    internal const string Binder = "Web/~generated/Web/Microsoft.Extensions.Configuration.Binder.SourceGeneration/Microsoft.Extensions.Configuration.Binder.SourceGeneration.ConfigurationBindingGenerator/BindingExtensions.g.cs";
    internal const string WebRegex = "Web/~generated/Web/System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs";
    internal const string JsonSharedPayload = "Web/~generated/Web/System.Text.Json.SourceGeneration/System.Text.Json.SourceGeneration.JsonSourceGenerator/PayloadJson.SharedPayload.g.cs";
    internal const string Interceptor = "M:Microsoft.Extensions.Configuration.Binder.SourceGeneration.BindingExtensions.Get``1(Microsoft.Extensions.Configuration.IConfiguration);file=Web/~generated/Web/Microsoft.Extensions.Configuration.Binder.SourceGeneration/Microsoft.Extensions.Configuration.Binder.SourceGeneration.ConfigurationBindingGenerator/BindingExtensions.g.cs" + WebAssembly;

    // IDs follow D2. Assembly, type and hint names come from the SDK generators.
    private static readonly string[] ExpectedDocumentIds =
    [
        "Lib/~generated/Lib(net10.0)/System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs",
        "Lib/~generated/Lib(net9.0)/System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs",
        Binder,
        "Web/~generated/Web/Microsoft.AspNetCore.App.SourceGenerators/Microsoft.AspNetCore.SourceGenerators.PublicProgramSourceGenerator/PublicTopLevelProgram.Generated.g.cs",
        "Web/~generated/Web/Microsoft.Extensions.Logging.Generators/Microsoft.Extensions.Logging.Generators.LoggerMessageGenerator/LoggerMessage.g.cs",
        "Web/~generated/Web/Microsoft.Extensions.Options.SourceGeneration/Microsoft.Extensions.Options.Generators.OptionsValidatorGenerator/Validators.g.cs",
        "Web/~generated/Web/System.Text.Json.SourceGeneration/System.Text.Json.SourceGeneration.JsonSourceGenerator/PayloadJson.GetJsonTypeInfo.g.cs",
        "Web/~generated/Web/System.Text.Json.SourceGeneration/System.Text.Json.SourceGeneration.JsonSourceGenerator/PayloadJson.Payload.g.cs",
        "Web/~generated/Web/System.Text.Json.SourceGeneration/System.Text.Json.SourceGeneration.JsonSourceGenerator/PayloadJson.PropertyNames.g.cs",
        JsonSharedPayload,
        "Web/~generated/Web/System.Text.Json.SourceGeneration/System.Text.Json.SourceGeneration.JsonSourceGenerator/PayloadJson.String.g.cs",
        "Web/~generated/Web/System.Text.Json.SourceGeneration/System.Text.Json.SourceGeneration.JsonSourceGenerator/PayloadJson.g.cs",
        WebRegex
    ];

    internal SourceGeneratorTree Tree { get; } = new();
    internal GeneratorIndex Index { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Index = Tree.RunIndex("full");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Tree.Dispose();
        return Task.CompletedTask;
    }

    internal static async Task<IReadOnlyList<(string Id, string Hash)>> RunOracleAsync(
        string solutionPath, IReadOnlyList<string>? expectedIds = null)
    {
        expectedIds ??= ExpectedDocumentIds;
        IntegrationHarness.EnsureMSBuildRegistered();
        using var workspace = MSBuildWorkspace.Create();
        var solution = await workspace.OpenSolutionAsync(solutionPath);
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var project in solution.Projects)
        {
            var compilation = Assert.IsType<CSharpCompilation>(await project.GetCompilationAsync());
            Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);

            // Use the workspace for compiler inputs. Remove its generated trees before replay.
            var generated = await project.GetSourceGeneratedDocumentsAsync();
            var trees = await Task.WhenAll(generated.Select(async doc => (await doc.GetSyntaxTreeAsync())!));
            var analyzers = project.AnalyzerOptions;
            var driver = CSharpGeneratorDriver.Create(
                project.AnalyzerReferences.SelectMany(reference => reference.GetGenerators(project.Language)),
                analyzers.AdditionalFiles, Assert.IsType<CSharpParseOptions>(project.ParseOptions),
                analyzers.AnalyzerConfigOptionsProvider);
            var run = driver.RunGenerators(compilation.RemoveSyntaxTrees(trees)).GetRunResult();
            Assert.DoesNotContain(run.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

            foreach (var result in run.Results)
            {
                Assert.Null(result.Exception);
                var type = result.Generator.GetGeneratorType();
                foreach (var source in result.GeneratedSources)
                {
                    var key = $"{project.Name}/{type.Assembly.GetName().Name}/{type.FullName}/{source.HintName.Replace('\\', '/')}";
                    Assert.True(WorkspaceInfo.TryNormalizeSourceBytesForFreshnessCheck(
                        Encoding.UTF8.GetBytes(source.SourceText.ToString()), out var bytes));
                    outputs.Add(key, Convert.ToHexStringLower(SHA256.HashData(bytes)));
                }
            }
        }

        Assert.Equal(expectedIds.Select(OracleKey).Order(StringComparer.Ordinal),
            outputs.Keys.Order(StringComparer.Ordinal));
        return expectedIds.Order(StringComparer.Ordinal).Select(id => (id, outputs[OracleKey(id)])).ToArray();

        static string OracleKey(string id) => id[(id.IndexOf("~generated/", StringComparison.Ordinal) + "~generated/".Length)..];
    }
}

internal sealed class SourceGeneratorTree : IDisposable
{
    private readonly string _scratch = Directory.CreateDirectory(Path.Combine(
        OperatingSystem.IsLinux() ? "/var/tmp" : Path.GetTempPath(),
        $"lurp-generators-{Guid.NewGuid():N}")).FullName;

    internal SourceGeneratorTree(string corpus = SourceGeneratorFixture.Corpus)
    {
        Root = Path.Combine(_scratch, "GroundTruth", corpus);
        var fixtures = GroundTruthFixtureBase.LocateFixtureRoot();
        GroundTruthFixtureBase.CopyTree(Path.Combine(fixtures, corpus), Root);
        File.Copy(Path.Combine(fixtures, "Directory.Build.props"),
            Path.Combine(_scratch, "GroundTruth", "Directory.Build.props"));
        SolutionPath = Path.Combine(Root, corpus + ".slnx");
        TestProcess.RestoreSolution(SolutionPath);
    }

    internal string Root { get; }
    internal string SolutionPath { get; }
    internal string NewCache() => NewDirectory("xdg");

    private string NewDirectory(string prefix) =>
        Directory.CreateDirectory(Path.Combine(_scratch, prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;

    internal static (int ExitCode, string Stdout, string Stderr) Command(
        string mode, string outputDir, string cache, params string[] args)
    {
        var argv = LurpTool.Argv([$"--mode={mode}", $"--output-dir={outputDir}", .. args]);
        return TestProcess.Run(argv[0], argv[1..], TimeSpan.FromMinutes(2),
            new Dictionary<string, string> { ["XDG_DATA_HOME"] = cache, ["LURP_OUTPUT_DIR"] = outputDir },
            ["LURP_SOLUTION_PATH"]);
    }

    internal GeneratorIndex RunIndex(string strategy, GeneratorIndex? previous = null, string? cache = null)
    {
        var outputDir = previous?.OutputDir ?? NewDirectory("output");
        cache ??= NewCache();
        var result = Command("index", outputDir, cache, $"--solution={SolutionPath}", $"--strategy={strategy}", "--skip-analyzers");
        var log = result.Stdout + result.Stderr;
        if (result.ExitCode != 0)
            return new(outputDir, cache, result.ExitCode, log, null);

        var dbPath = Path.Combine(outputDir, "index.db");
        using var store = new SqliteIndexStore(dbPath);
        store.Open();
        var snapshot = store.LoadLatestSnapshot();
        Assert.True(snapshot != null, log);
        return new(outputDir, cache, result.ExitCode, log, snapshot.SnapshotId);
    }

    internal void Replace(string relativePath, string oldText, string newText)
    {
        var path = Path.Combine(Root, relativePath);
        var text = File.ReadAllText(path);
        Assert.Contains(oldText, text, StringComparison.Ordinal);
        File.WriteAllText(path, text.Replace(oldText, newText, StringComparison.Ordinal));
        IntegrationTestBase.Touch(path);
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            TestDatabase.DeleteSolutionCache(SolutionPath);
        TestDatabase.DeleteDirectory(_scratch);
    }
}

internal sealed record GeneratorIndex(string OutputDir, string Cache, int ExitCode, string Log, string? Id)
{
    internal string DbPath => Path.Combine(OutputDir, "index.db");

    internal string Snapshot
    {
        get
        {
            Assert.True(ExitCode == 0 && Id != null, Log);
            return Id;
        }
    }

    internal SqliteIndexStore OpenStore()
    {
        _ = Snapshot;
        var store = new SqliteIndexStore(DbPath);
        store.Open();
        return store;
    }

    internal string[] ReadStrings(string sql)
    {
        using var connection = TestDatabase.OpenReadOnly(DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshot", Snapshot);
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    internal JsonDocument Json(string mode, params string[] args)
    {
        var result = SourceGeneratorTree.Command(mode, OutputDir, Cache, ["--output=json", .. args]);
        Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}\n{result.Stderr}\n{result.Stdout}");
        return JsonDocument.Parse(result.Stdout);
    }
}
