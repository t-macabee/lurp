using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Lurp.Storage;
using Lurp.Workspace;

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
        var solutionDirectory = Path.GetDirectoryName(solutionPath)!;
        var layouts = XDocument.Load(solutionPath).Descendants("Project")
            .Select(project => (string)project.Attribute("Path")!)
            .SelectMany(path => GetGeneratedLayouts(solutionDirectory, path))
            .ToArray();

        // Remove old output before the build so this run can detect missing files.
        foreach (var (directory, _) in layouts)
        {
            if (Directory.Exists(directory))
                TestFiles.DeleteDirectory(directory);
        }

        var (exitCode, stdout, stderr) = TestProcess.Run("dotnet",
            ["build", solutionPath, "--no-restore", "--no-incremental", "-c", "Debug",
                "-p:EmitCompilerGeneratedFiles=true"], TimeSpan.FromMinutes(2));
        Assert.True(exitCode == 0, $"Oracle build failed ({exitCode})\n{stdout}\n{stderr}");

        var outputs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (directory, prefix) in layouts)
        {
            if (!Directory.Exists(directory))
                continue;

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(directory, file).Replace('\\', '/');
                var rawBytes = await File.ReadAllBytesAsync(file);
                Assert.True(WorkspaceInfo.TryNormalizeSourceBytesForFreshnessCheck(rawBytes, out var bytes), file);
                outputs.Add(prefix + relativePath, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            }
        }

        Assert.Equal(expectedIds.Order(StringComparer.Ordinal), outputs.Keys);
        return outputs.Select(output => (output.Key, output.Value)).ToArray();
    }

    private static IEnumerable<(string Directory, string Prefix)> GetGeneratedLayouts(
        string solutionDirectory, string relativeProjectPath)
    {
        var projectPath = Path.Combine(solutionDirectory, relativeProjectPath);
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var relativeDirectory = Path.GetRelativePath(solutionDirectory, projectDirectory).Replace('\\', '/');
        var projectName = Path.GetFileNameWithoutExtension(projectPath);
        var properties = XDocument.Load(projectPath).Descendants("PropertyGroup").Elements();
        var frameworks = properties.Single(property => property.Name.LocalName is "TargetFramework" or "TargetFrameworks")
            .Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // The root-level fixture puts each project's intermediates in its own obj subdirectory.
        var intermediate = relativeDirectory == "." ? Path.Combine("obj", projectName) : "obj";
        var prefix = relativeDirectory == "." ? "" : relativeDirectory + "/";
        foreach (var framework in frameworks)
        {
            var key = frameworks.Length == 1 ? projectName : $"{projectName}({framework})";
            yield return (Path.Combine(projectDirectory, intermediate, "Debug", framework, "generated"),
                $"{prefix}~generated/{key}/");
        }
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
        GroundTruthFixtureBase.CopyGlobalJson(_scratch);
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

    private static readonly SearchValues<char> InvalidArtifactChars = SearchValues.Create("\":<>|*?\r\n");

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            TestDatabase.DeleteSolutionCache(SolutionPath);
        var evidenceDir = Environment.GetEnvironmentVariable("LURP_TEST_EVIDENCE_DIR");
        if (!string.IsNullOrEmpty(evidenceDir))
        {
            Directory.CreateDirectory(evidenceDir);
            var destination = Path.Combine(evidenceDir, Path.GetFileName(_scratch));
            try
            {
                Directory.Move(_scratch, destination);
                SanitizeArtifactPaths(destination);
                return;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            CopyDirectory(_scratch, destination);
            SanitizeArtifactPaths(destination);
        }
        TestDatabase.DeleteDirectory(_scratch);
    }

    internal static void SanitizeArtifactPaths(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList())
        {
            var name = Path.GetFileName(file);
            var sanitized = SanitizeSegment(name);
            if (!string.Equals(name, sanitized, StringComparison.Ordinal))
                File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, sanitized), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(static path => path.Length)
                     .ToList())
        {
            var name = Path.GetFileName(directory);
            var sanitized = SanitizeSegment(name);
            if (!string.Equals(name, sanitized, StringComparison.Ordinal))
                Directory.Move(directory, Path.Combine(Path.GetDirectoryName(directory)!, sanitized));
        }
    }

    private static string SanitizeSegment(string segment)
    {
        if (segment.AsSpan().IndexOfAny(InvalidArtifactChars) < 0)
            return segment;
        var chars = segment.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (InvalidArtifactChars.Contains(chars[i]))
                chars[i] = '_';
        }
        return new string(chars);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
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
