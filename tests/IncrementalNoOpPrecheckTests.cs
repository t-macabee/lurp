using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class IncrementalNoOpPrecheckTests : IntegrationTestBase
{
    private const string Project = "Core";

    private const string WidgetSource = """
                                        namespace Core;

                                        public class Widget
                                        {
                                            public int Value { get; set; }
                                        }
                                        """;

    private void Seed()
    {
        CreateProject(Project, new Dictionary<string, string> { ["Widget.cs"] = WidgetSource });
    }

    private Task<string> RunIncrementalAsync(bool force = false) => RunIndexAsync("incremental", force);

    private async Task<string> RunIndexAsync(string strategy, bool force = false, string? solutionPath = null)
    {
        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, solutionPath ?? SolutionPath, [], strategy, false, sink, false, force, CancellationToken.None);
        return sink.Output.ToString();
    }

    [Fact]
    public async Task UnchangedWorkspace_SkipsWorkspaceLoad()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var output = await RunIncrementalAsync();

        Assert.Contains("Workspace load skipped: stored snapshot is still current.", output);
        Assert.DoesNotContain("Loading solution...", output);
        Assert.Contains("documents_changed_this_run:          0", output);
        Assert.Contains($"Index complete. Snapshot: {snapshotId}", output);
    }

    [Fact]
    public async Task NewEditorConfig_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);
        File.WriteAllText(Path.Combine(TestDir, ".editorconfig"),
            "root = true\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");

        Assert.Contains("Loading solution...", await RunIncrementalAsync());
    }

    [Fact]
    public async Task ChangedSkippedAdapters_DoesNotSkipAndRebuilds()
    {
        Seed();
        await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, ["EF Core"], "incremental", false, sink, false, false, CancellationToken.None);
        Assert.Contains("Loading solution...", sink.Output.ToString());
        Assert.Contains("Full rebuild required", sink.Output.ToString());
        var selected = store.LoadSelectedLatestSnapshot(WorkspaceId.Create(TestDir, SolutionPath).Value);
        Assert.Contains("EF Core", selected!.SkippedAdapters);
    }

    [Fact]
    public async Task MissingConfigurationHash_ForcesFullRebuild()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);
        using (var connection = TestDatabase.Open(DbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE snapshots SET configuration_hash = NULL";
            command.ExecuteNonQuery();
        }
        var output = await RunIncrementalAsync();
        Assert.Contains("Full rebuild required", output);
        using var store = OpenStore(DbPath);
        Assert.NotNull(store.LoadSnapshotMetadata(snapshotId)!.ConfigurationHash);
    }

    [Fact]
    public async Task EditedDocument_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        WriteFile(Project, "Widget.cs", WidgetSource + Environment.NewLine + "public class Extra { }");
        Touch(Path.Combine(TestDir, "src", Project, "Widget.cs"));

        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
        Assert.Contains("Loading solution...", output);
    }

    [Fact]
    public async Task IncrementalRun_PrintsTheSummaryOnce()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        WriteFile(Project, "Widget.cs", WidgetSource + Environment.NewLine + "public class Extra { }");
        Touch(Path.Combine(TestDir, "src", Project, "Widget.cs"));

        var output = await RunIncrementalAsync();

        using var store = OpenStore(DbPath);
        var snapshotId = store.GetLatestSnapshotId();
        Assert.False(string.IsNullOrEmpty(snapshotId));
        Assert.Equal(1, CountOccurrences(output, "Index complete. Snapshot: "));
        Assert.Contains($"Index complete. Snapshot: {snapshotId}", output);
        Assert.Contains("documents_in_snapshot:", output);
        Assert.Contains("projects_reextracted_this_run:", output);
        Assert.True(
            CountOccurrences(output, "edges_dropped_reason_other") <= 1,
            "the orphan-drop warning must print at most once");
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    [Fact]
    public async Task NewSourceFile_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        File.WriteAllText(Path.Combine(TestDir, "src", Project, "Added.cs"), "namespace Core; public class Added { }");

        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
        Assert.Contains("Loading solution...", output);
    }

    [Fact]
    public async Task TouchedProjectFile_KeepsTheSkip()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        Touch(Path.Combine(TestDir, "src", Project, $"{Project}.csproj"));

        var output = await RunIncrementalAsync();

        Assert.Contains("Workspace load skipped", output);
        Assert.DoesNotContain("Loading solution...", output);
    }

    [Fact]
    public async Task RemovedBuildProps_RebuildsWithoutConditionalSymbol()
    {
        CreateProject(Project, new Dictionary<string, string>
        {
            ["Widget.cs"] = WidgetSource + "\n#if FEATURE\npublic class ConditionalWidget { }\n#endif\n"
        });
        var propsPath = Path.Combine(TestDir, "Directory.Build.props");
        File.WriteAllText(propsPath, """
            <Project><PropertyGroup><DefineConstants>$(DefineConstants);FEATURE</DefineConstants></PropertyGroup></Project>
            """);
        var originalId = await RunFullIndexAsync(DbPath);

        TestFiles.DeleteFile(propsPath);
        var output = await RunIncrementalAsync();

        Assert.Contains("Full rebuild required", output);
        using var store = OpenStore(DbPath);
        Assert.Contains(store.SearchSymbolsPage("ConditionalWidget", originalId, 10, false, null, null).Items,
            item => item.DocCommentId == "T:Core.ConditionalWidget");
        var workspaceId = WorkspaceId.Create(TestDir, SolutionPath);
        var selectedId = store.GetSelectedLatestSnapshotId(workspaceId.Value);
        Assert.NotNull(selectedId);
        Assert.NotEqual(originalId, selectedId);
        Assert.DoesNotContain(store.SearchSymbolsPage("ConditionalWidget", selectedId, 10, false, null, null).Items,
            item => item.DocCommentId == "T:Core.ConditionalWidget");
    }

    [Fact]
    public async Task DeletedProject_DoesNotSkipAndRecordsUnloadedProject()
    {
        Seed();
        CreateProject("Keep", new Dictionary<string, string> { ["Keep.cs"] = "public class Keep { }" });
        await RunFullIndexAsync(DbPath);

        TestFiles.DeleteFile(Path.Combine(TestDir, "src", Project, $"{Project}.csproj"));
        var output = await RunIncrementalAsync();

        Assert.Contains("Loading solution...", output);
        using var store = OpenStore(DbPath);
        var workspaceId = WorkspaceId.Create(TestDir, SolutionPath);
        var snapshot = store.LoadSelectedLatestSnapshot(workspaceId.Value);
        Assert.NotNull(snapshot);
        Assert.Contains($"src/{Project}/{Project}.csproj", SnapshotManifest.FromStorageManifest(snapshot).UnloadedProjects);
    }

    [Fact]
    public async Task BackdatedBuildProps_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        var propsPath = Path.Combine(TestDir, "Directory.Build.props");
        File.WriteAllText(propsPath, "<Project />");
        File.SetLastWriteTimeUtc(propsPath, DateTime.UtcNow.AddDays(-1));

        var output = await RunIncrementalAsync();

        Assert.Contains("Loading solution...", output);
        Assert.Contains("Workspace load skipped", await RunIncrementalAsync());
    }

    [Fact]
    public async Task BackdatedAssetsFile_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);
        var objDir = Path.Combine(TestDir, "src", Project, "obj");
        Directory.CreateDirectory(objDir);
        var assetsPath = Path.Combine(objDir, "project.assets.json");
        File.WriteAllText(assetsPath, "{}");
        File.SetLastWriteTimeUtc(assetsPath, DateTime.UtcNow.AddDays(-1));

        Assert.Contains("Loading solution...", await RunIncrementalAsync());
    }

    [Theory]
    [InlineData("incremental")]
    [InlineData("full")]
    public async Task ProjectComment_RefreshesInputsWhenTheSnapshotIsKept(string strategy)
    {
        Seed();
        var originalId = await RunFullIndexAsync(DbPath);

        var projectPath = Path.Combine(TestDir, "src", Project, $"{Project}.csproj");
        File.AppendAllText(projectPath, "<!-- comment -->");
        var output = await RunIndexAsync(strategy);

        Assert.Contains("Loading solution...", output);
        using var store = OpenStore(DbPath);
        var workspaceId = WorkspaceId.Create(TestDir, SolutionPath);
        Assert.Equal(originalId, store.GetSelectedLatestSnapshotId(workspaceId.Value));
        Assert.Contains("Workspace load skipped", await RunIncrementalAsync());
    }

    [Fact]
    public async Task SameIdFullRebuild_PromotesCapturedBuildInputs()
    {
        Seed();
        var originalId = await RunFullIndexAsync(DbPath);
        var projectPath = Path.Combine(TestDir, "src", Project, $"{Project}.csproj");
        File.AppendAllText(projectPath, "<!-- comment -->");

        await RunIndexAsync("full", force: true);
        var output = await RunIncrementalAsync();

        Assert.Contains("Workspace load skipped", output);
        Assert.Contains($"Index complete. Snapshot: {originalId}", output);
    }

    [Fact]
    public async Task RemovedAnalyzerReference_DoesNotLeakIntoTheNextSnapshot()
    {
        Seed();
        var projectDir = Path.Combine(TestDir, "src", Project);
        var analyzerPath = Path.Combine(projectDir, "OldAnalyzer.dll");
        File.Copy(typeof(WorkspaceInfo).Assembly.Location, analyzerPath);
        var projectPath = Path.Combine(projectDir, $"{Project}.csproj");
        var projectXml = File.ReadAllText(projectPath);
        File.WriteAllText(projectPath, projectXml.Replace("</Project>",
            "<ItemGroup><Analyzer Include=\"OldAnalyzer.dll\" /></ItemGroup></Project>", StringComparison.Ordinal));

        await RunFullIndexAsync(DbPath);

        // Remove the analyzer reference and keep the .dll on disk. The precheck reads the
        // stored .dll key, and the new snapshot must not keep it. A kept key would force a
        // workspace load after the .dll is deleted.
        File.WriteAllText(projectPath, projectXml);
        await RunIncrementalAsync();

        using (var store = OpenStore(DbPath))
        {
            var workspaceId = WorkspaceId.Create(TestDir, SolutionPath);
            var newSnapshotId = store.GetSelectedLatestSnapshotId(workspaceId.Value);
            Assert.NotNull(newSnapshotId);
            Assert.DoesNotContain(store.LoadBuildInputs(newSnapshotId),
                input => input.Key.EndsWith("OldAnalyzer.dll", StringComparison.OrdinalIgnoreCase));
        }

        TestFiles.DeleteFile(analyzerPath);
        var output = await RunIncrementalAsync();

        Assert.Contains("Workspace load skipped", output);
        Assert.DoesNotContain("Loading solution...", output);
    }

    [Fact]
    public async Task NamedGlobalConfigChange_DoesNotSkipWorkspaceLoad()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["X.cs"] = "public class X { public void M() { int unused; } }"
        });
        var projectDir = Path.Combine(TestDir, "src", "P");
        var globalConfigPath = Path.Combine(projectDir, "rules.globalconfig");
        File.WriteAllText(globalConfigPath, "is_global = true\ndotnet_diagnostic.CS0168.severity = warning\n");
        var projectPath = Path.Combine(projectDir, "P.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            "<ItemGroup><GlobalAnalyzerConfigFiles Include=\"rules.globalconfig\" /></ItemGroup></Project>",
            StringComparison.Ordinal));

        var originalId = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
            Assert.Contains(store.GetDiagnostics(originalId), d => d.Id == "CS0168" && d.Severity == "Warning");

        // A named global config file is a build input even though its file name is not
        // ".globalconfig". The precheck must not skip the load, and the changed
        // configuration must then force the full rebuild.
        File.WriteAllText(globalConfigPath, "is_global = true\ndotnet_diagnostic.CS0168.severity = error\n");
        var output = await RunIncrementalAsync();

        Assert.Contains("Loading solution...", output);
        Assert.Contains("Full rebuild required", output);
        using (var store = OpenStore(DbPath))
        {
            var snapshotId = store.GetSelectedLatestSnapshotId(WorkspaceId.Create(TestDir, SolutionPath).Value);
            Assert.NotNull(snapshotId);
            Assert.NotEqual(originalId, snapshotId);
            Assert.Contains(store.GetDiagnostics(snapshotId), d => d.Id == "CS0168" && d.Severity == "Error");
        }
    }

    [Fact]
    public async Task ExternalEditorConfigChange_DoesNotSkipWorkspaceLoad()
    {
        var solutionDir = Path.Combine(TestDir, "nested");
        WriteSolution(solutionDir, Project, new Dictionary<string, string>
        {
            ["Widget.cs"] = "namespace Core; public class Widget { public void M() { int unused; } }"
        });
        var solutionPath = Path.Combine(solutionDir, "Test.slnx");
        var externalConfigPath = Path.Combine(TestDir, "external.editorconfig");
        File.WriteAllText(externalConfigPath, "[*.cs]\ndotnet_diagnostic.CS0168.severity = warning\n");
        var projectPath = Path.Combine(solutionDir, "src", Project, $"{Project}.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            "<ItemGroup><EditorConfigFiles Include=\"../../../external.editorconfig\" /></ItemGroup></Project>",
            StringComparison.Ordinal));

        try
        {
            await RunIndexAsync("full", solutionPath: solutionPath);
            string? originalId;
            using (var store = OpenStore(DbPath))
            {
                originalId = store.GetSelectedLatestSnapshotId(
                    WorkspaceId.Create(solutionDir, solutionPath).Value);
                Assert.NotNull(originalId);
                Assert.Contains(store.GetDiagnostics(originalId),
                    d => d.Id == "CS0168" && d.Severity == "Warning");
            }

            // The walk cannot visit this file: it is outside the solution directory and
            // has no walked file name. The precheck captures it after the load.
            File.WriteAllText(externalConfigPath, "[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
            var output = await RunIndexAsync("incremental", solutionPath: solutionPath);

            Assert.Contains("Loading solution...", output);
            Assert.Contains("Full rebuild required", output);
            using (var store = OpenStore(DbPath))
            {
                var snapshotId = store.GetSelectedLatestSnapshotId(
                    WorkspaceId.Create(solutionDir, solutionPath).Value);
                Assert.NotNull(snapshotId);
                Assert.NotEqual(originalId, snapshotId);
                Assert.Contains(store.GetDiagnostics(snapshotId), d => d.Id == "CS0168" && d.Severity == "Error");
            }
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(solutionPath);
        }
    }

    [Fact]
    public async Task ParentBuildProps_DoesNotSkipWorkspaceLoad()
    {
        var solutionDir = Path.Combine(TestDir, "nested");
        WriteSolution(solutionDir, Project, new Dictionary<string, string> { ["Widget.cs"] = WidgetSource });
        var solutionPath = Path.Combine(solutionDir, "Test.slnx");
        var propsPath = Path.Combine(TestDir, "Directory.Build.props");
        File.WriteAllText(propsPath, "<Project />");
        try
        {
            await RunIndexAsync("full", solutionPath: solutionPath);
            File.AppendAllText(propsPath, "<!-- parent change -->");

            var output = await RunIndexAsync("incremental", solutionPath: solutionPath);

            Assert.Contains("Loading solution...", output);
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(solutionPath);
        }
    }

    [SkippableFact]
    public async Task UnreadableParentDirectory_KeepsTheSkip()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix directory permissions.");

        var solutionDir = Path.Combine(TestDir, "nested");
        WriteSolution(solutionDir, Project, new Dictionary<string, string> { ["Widget.cs"] = WidgetSource });
        var solutionPath = Path.Combine(solutionDir, "Test.slnx");
        await RunIndexAsync("full", solutionPath: solutionPath);

        var originalMode = UnixFileMode.None;
        if (!OperatingSystem.IsWindows())
        {
            originalMode = File.GetUnixFileMode(TestDir);
            File.SetUnixFileMode(TestDir, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            try
            {
                _ = Directory.EnumerateFiles(TestDir).Any();
                Skip.If(true, "The test process can list an unreadable directory (for example, it runs as root).");
            }
            catch (UnauthorizedAccessException)
            {
            }

            Assert.Contains("Workspace load skipped", await RunIndexAsync("incremental", solutionPath: solutionPath));
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(TestDir, originalMode);
            TestDatabase.DeleteSolutionCache(solutionPath);
        }
    }

    [SkippableFact]
    public async Task DanglingParentNuGetConfig_KeepsTheSkip()
    {
        Skip.If(OperatingSystem.IsWindows(), "Linux only (symlinks).");

        var solutionDir = Path.Combine(TestDir, "nested");
        WriteSolution(solutionDir, Project, new Dictionary<string, string> { ["Widget.cs"] = WidgetSource });
        var solutionPath = Path.Combine(solutionDir, "Test.slnx");
        var linkPath = Path.Combine(TestDir, "nuget.config");
        File.CreateSymbolicLink(linkPath, Path.Combine(TestDir, "missing.config"));
        try
        {
            await RunIndexAsync("full", solutionPath: solutionPath);

            Assert.Contains("Workspace load skipped", await RunIndexAsync("incremental", solutionPath: solutionPath));
        }
        finally
        {
            TestFiles.DeleteFile(linkPath);
            TestDatabase.DeleteSolutionCache(solutionPath);
        }
    }

    [Fact]
    public async Task ExternalProject_DoesNotSkipAfterBackdatedProjectChange()
    {
        Seed();
        var solutionDir = Path.Combine(TestDir, "nested");
        Directory.CreateDirectory(solutionDir);
        var solutionPath = Path.Combine(solutionDir, "External.slnx");
        File.WriteAllText(solutionPath, $"""
            <Solution><Project Path="../src/{Project}/{Project}.csproj" /></Solution>
            """);
        try
        {
            await RunIndexAsync("full", solutionPath: solutionPath);
            Assert.Contains("Workspace load skipped", await RunIndexAsync("incremental", solutionPath: solutionPath));

            var projectPath = Path.Combine(TestDir, "src", Project, $"{Project}.csproj");
            File.AppendAllText(projectPath, "<!-- external change -->");
            File.SetLastWriteTimeUtc(projectPath, DateTime.UtcNow.AddDays(-1));

            Assert.Contains("Loading solution...", await RunIndexAsync("incremental", solutionPath: solutionPath));
            Assert.Contains("Workspace load skipped", await RunIndexAsync("incremental", solutionPath: solutionPath));
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(solutionPath);
        }
    }

    [Fact]
    public async Task MigratedSnapshot_LoadsOnceToCaptureBuildInputs()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);
        using (var connection = TestDatabase.Open(DbPath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP INDEX idx_declarations_document_version;
                DROP INDEX idx_binding_incompleteness_snapshot_document;
                DROP INDEX idx_edges_snapshot_kind;
                CREATE INDEX idx_edges_snapshot_id ON edges(snapshot_id);
                DROP INDEX idx_semantic_changes_to_snapshot_symbol;
                CREATE INDEX idx_semantic_changes_to_snapshot ON semantic_changes(to_snapshot_id);
                DROP TABLE IF EXISTS snapshot_build_inputs;
                DROP TABLE snapshot_excluded_symbols;
                DROP TABLE workspace_annotations;
                DROP INDEX idx_snapshot_symbols_symbol;
                DROP INDEX idx_snapshot_documents_version;
                DROP INDEX idx_projects_snapshot;
                DROP INDEX idx_project_references_project;
                DROP INDEX idx_diagnostics_snapshot_project;
                DROP INDEX idx_edges_target_kind_source;
                CREATE TABLE symbol_target_frameworks (
                    snapshot_id TEXT NOT NULL REFERENCES snapshots(snapshot_id),
                    symbol_id TEXT NOT NULL,
                    tfm TEXT NOT NULL,
                    PRIMARY KEY (snapshot_id, symbol_id, tfm)
                );
                CREATE INDEX idx_symbol_tfm_snapshot_tfm ON symbol_target_frameworks(snapshot_id, tfm);
                CREATE INDEX idx_snapshot_timings_step_name ON snapshot_timings(step_name);
                CREATE INDEX idx_snapshot_graph_nodes_node_id ON snapshot_graph_nodes(node_id);
                CREATE INDEX idx_diagnostics_project ON diagnostics(project_name);
                CREATE INDEX idx_annotations_symbol_id ON annotations(symbol_id);
                CREATE INDEX idx_edges_snapshot_target ON edges(snapshot_id, target_symbol_id);
                ALTER TABLE snapshots DROP COLUMN analyzers_skipped;
                ALTER TABLE snapshots DROP COLUMN configuration_hash;
                ALTER TABLE projects DROP COLUMN excluded_documents_fingerprint;
                ALTER TABLE document_versions DROP COLUMN origin;
                ALTER TABLE snapshots DROP COLUMN generated_trees_included;
                DROP INDEX idx_declarations_unique;
                CREATE UNIQUE INDEX idx_declarations_unique
                ON declarations(symbol_id, document_version_id, COALESCE(full_start, -1), COALESCE(full_end, -1));
                ALTER TABLE edge_sites DROP COLUMN catch_filter_json;
                ALTER TABLE edge_sites DROP COLUMN registration_json;
                ALTER TABLE edge_sites DROP COLUMN type_arguments_json;
                ALTER TABLE edge_sites DROP COLUMN receiver_type_constraints_json;
                ALTER TABLE edge_sites DROP COLUMN in_attribute_argument;
                ALTER TABLE edge_sites DROP COLUMN target_assembly_identities_json;
                ALTER TABLE binding_incompleteness DROP COLUMN detail;
                DELETE FROM schema_metadata WHERE version > 52;
                UPDATE snapshots SET database_schema_version = 52;
                """;
            command.ExecuteNonQuery();
        }

        var firstRun = await RunIncrementalAsync();
        Assert.Contains("Loading solution...", firstRun);
        Assert.Contains("Full rebuild required", firstRun);
        using (var store = OpenStore(DbPath))
            Assert.NotNull(store.LoadSnapshotMetadata(snapshotId)!.ConfigurationHash);
        Assert.Contains("Workspace load skipped", await RunIncrementalAsync());
    }

    [Fact]
    public async Task Force_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        var output = await RunIncrementalAsync(force: true);

        Assert.DoesNotContain("Workspace load skipped", output);
        Assert.Contains("Loading solution...", output);
    }

    [Fact]
    public async Task TouchedGitIgnore_KeepsTheSkip()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        File.WriteAllText(Path.Combine(TestDir, ".gitignore"), "src/Core/Widget.cs\n");
        Touch(Path.Combine(TestDir, ".gitignore"));

        var output = await RunIncrementalAsync();

        Assert.Contains("Workspace load skipped: stored snapshot is still current.", output);
        Assert.DoesNotContain("Loading solution...", output);
    }

    [Fact]
    public async Task Cheap_UntrackedFileOlderThanTheSelection_IsFreshAndKeepsTheShortcut()
    {
        Seed();
        var projPath = Path.Combine(TestDir, "src", Project, $"{Project}.csproj");
        var csproj = File.ReadAllText(projPath).Replace(
            "</Project>",
            "  <ItemGroup>\n    <Compile Remove=\"Excluded/**\" />\n  </ItemGroup>\n</Project>",
            StringComparison.Ordinal);
        File.WriteAllText(projPath, csproj);

        var excludedDir = Path.Combine(TestDir, "src", Project, "Excluded");
        Directory.CreateDirectory(excludedDir);
        var oldFilePath = Path.Combine(excludedDir, "Old.cs");
        File.WriteAllText(oldFilePath, "namespace Core; class Old { }\n");
        var oldTime = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(oldFilePath, oldTime);
        Directory.SetLastWriteTimeUtc(excludedDir, oldTime);

        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto);
        Assert.Equal("fresh", stamp.State);
        Assert.Equal(0, stamp.ChangedDocumentCount);

        var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
        var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
        var shortcut = WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot);
        Assert.NotNull(shortcut);
    }

    [Fact]
    public async Task StaleProducerExtractorVersion_RebuildsAndConvergesWithCleanBuild()
    {
        Seed();
        var originalId = await RunFullIndexAsync(DbPath);

        using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE edges SET extractor_version = 'declares-v1' WHERE extractor_version = 'declares-v3';";
            Assert.True(command.ExecuteNonQuery() > 0);
        }

        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(VersionConstants.ExtractorVersion, store.LoadSnapshotMetadata(originalId)!.ExtractorVersion);
            Assert.True(store.HasStaleExtractorVersions(originalId, ExtractorRegistry.AllVersions));
        }

        var (rebuiltId, output) = await base.RunIndexAsync("incremental");
        Assert.DoesNotContain("Workspace load skipped", output);
        Assert.Contains("Loading solution...", output);
        Assert.Contains("Full rebuild required", output);
        Assert.DoesNotContain("Full rebuild required: Full rebuild required:", output);
        var freshDb = Path.Combine(TestDir, "fresh-stale-producer.db");
        var freshId = await RunFullIndexAsync(freshDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, rebuiltId, freshDb, freshId);
        using (var store = OpenStore(DbPath))
        {
            Assert.False(store.HasStaleExtractorVersions(rebuiltId, ExtractorRegistry.AllVersions));
            Assert.Equal(VersionConstants.ExtractorVersion, store.LoadSnapshotMetadata(rebuiltId)!.ExtractorVersion);
            Assert.DoesNotContain(store.GetEdges(rebuiltId), edge => edge.ExtractorVersion == "declares-v1");
        }

        var (reusedId, reusedOutput) = await base.RunIndexAsync("incremental");
        Assert.Equal(rebuiltId, reusedId);
        Assert.Contains("Workspace load skipped", reusedOutput);
    }

    [Fact]
    public async Task ChangedContentWithPreservedMtime_DoesNotSkipWorkspaceLoad()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        WriteFile(Project, "Widget.cs", WidgetSource + Environment.NewLine + "public class Extra { }");
        File.SetLastWriteTimeUtc(Path.Combine(TestDir, "src", Project, "Widget.cs"), DateTime.UtcNow.AddYears(-1));

        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
        Assert.Contains("Loading solution...", output);
    }

    [Fact]
    public async Task PrecheckWorkspaceId_MatchesWorkspaceInfoIdAfterRealLoad()
    {
        Seed();
        var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
        var precheckWorkspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));

        using var loader = new WorkspaceLoader();
        var (solution, _) = await loader.LoadAsync(SolutionPath, gitRoot, CancellationToken.None);
        var workspaceInfo = new WorkspaceInfo(solution, gitRoot);

        Assert.Equal(workspaceInfo.Id.Value, precheckWorkspaceId.Value);
    }

    [Fact]
    public async Task NewGitIgnoredCompileItem_DisablesTheSkip()
    {
        File.WriteAllText(Path.Combine(TestDir, ".gitignore"), "Late.cs\n");
        Seed();
        await RunFullIndexAsync(DbPath);

        WriteFile(Project, "Late.cs", "namespace Core; public class Late { }\n");

        using var store = OpenStore(DbPath);
        var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
        var workspaceId = WorkspaceId.Create(gitRoot, Path.GetFullPath(SolutionPath));
        var result = WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, gitRoot);

        Assert.Null(result);
    }
    [Fact]
    public async Task ParentEditorConfig_DoesNotSkipWorkspaceLoad()
    {
        var solutionDir = Path.Combine(TestDir, "nested");
        WriteSolution(solutionDir, Project, new Dictionary<string, string> { ["Widget.cs"] = WidgetSource });
        var solutionPath = Path.Combine(solutionDir, "Test.slnx");
        try
        {
            await RunIndexAsync("full", solutionPath: solutionPath);
            File.WriteAllText(Path.Combine(TestDir, ".editorconfig"), "root = true\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
            Assert.Contains("Loading solution...", await RunIndexAsync("incremental", solutionPath: solutionPath));
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(solutionPath);
        }
    }

    private void CreateRazorProject(string projectName, IReadOnlyDictionary<string, string> files)
    {
        var projDir = Path.Combine(TestDir, "src", projectName);
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, $"{projectName}.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        foreach (var (name, content) in files)
            File.WriteAllText(Path.Combine(projDir, name), content);
        var slnx = File.Exists(SolutionPath) ? File.ReadAllText(SolutionPath) : "<Solution>\n</Solution>";
        slnx = slnx.Replace("</Solution>",
            $"  <Folder Name=\"/src/{projectName}/\">\n    <Project Path=\"src/{projectName}/{projectName}.csproj\" />\n  </Folder>\n</Solution>");
        File.WriteAllText(SolutionPath, slnx);
        RestoreSolution();
    }

    [Fact]
    public async Task NewRazorComponentTriggersReindex()
    {
        CreateRazorProject("RazorApp", new Dictionary<string, string>
        {
            ["Hello.razor"] = "<h3>Hello</h3>\n"
        });
        await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        File.WriteAllText(Path.Combine(TestDir, "src", "RazorApp", "Bye.razor"), "<h3>Bye</h3>\n");
        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
        using var store = OpenStore(DbPath);
        var selectedId = store.GetSelectedLatestSnapshotId(WorkspaceId.Create(TestDir, SolutionPath).Value);
        Assert.NotNull(selectedId);
        Assert.Contains(store.GetSymbolIdsInSnapshot(selectedId), id => id.StartsWith("T:RazorApp.Bye|", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NewRazorPageTriggersReindex()
    {
        CreateRazorProject("RazorApp", new Dictionary<string, string>
        {
            ["Index.cshtml"] = "@page\n<h1>Index</h1>\n"
        });
        await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        File.WriteAllText(Path.Combine(TestDir, "src", "RazorApp", "About.cshtml"), "@page\n<h1>About</h1>\n");
        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
    }

    [Fact]
    public async Task NewResxTriggersReindex()
    {
        Seed();
        File.WriteAllText(Path.Combine(TestDir, "src", Project, "Initial.resx"),
            "<root><data name=\"A\"><value>1</value></data></root>\n");
        await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        File.WriteAllText(Path.Combine(TestDir, "src", Project, "Strings.resx"),
            "<root><data name=\"B\"><value>2</value></data></root>\n");
        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
    }

    [Fact]
    public async Task NewAdditionalFileTriggersReindex()
    {
        Seed();
        var projectDir = Path.Combine(TestDir, "src", Project);
        var dataDir = Path.Combine(projectDir, "data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "one.txt"), "one\n");
        var projectPath = Path.Combine(projectDir, $"{Project}.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            "<ItemGroup><AdditionalFiles Include=\"data\\*.txt\" /></ItemGroup></Project>",
            StringComparison.Ordinal));
        var originalId = await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        File.WriteAllText(Path.Combine(dataDir, "two.txt"), "two\n");
        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
        using var store = OpenStore(DbPath);
        var selectedId = store.GetSelectedLatestSnapshotId(WorkspaceId.Create(TestDir, SolutionPath).Value);
        Assert.NotNull(selectedId);
        Assert.NotEqual(originalId, selectedId);
    }

    private void AddProjectItems(string items)
    {
        var projectPath = Path.Combine(TestDir, "src", Project, $"{Project}.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            $"<ItemGroup>{items}</ItemGroup></Project>", StringComparison.Ordinal));
    }

    private string WriteProjectFile(string relativePath)
    {
        var path = Path.Combine(TestDir, "src", Project, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content\n");
        return path;
    }

    [Theory]
    [InlineData("<AdditionalFiles Include=\"data\\*.proto2\" />", "data/first.proto2")]
    [InlineData("<AdditionalFiles Include=\"data\\**\\*.proto2\" />", "data/a/b/first.proto2")]
    [InlineData("<AdditionalFiles Include=\"$(MSBuildProjectDirectory)\\data\\**\" />", "data/a/LICENSE")]
    [InlineData("<AdditionalFiles Include=\"data\\v?.proto2\" />", "data/v1.proto2")]
    [InlineData("<AdditionalFiles Include=\"data\\first.proto2\" />", "data/first.proto2")]
    public async Task NewAdditionalFileOfUnseenExtensionTriggersReindex(string item, string newFile)
    {
        Seed();
        AddProjectItems(item);
        var originalId = await RunFullIndexAsync(DbPath);
        Assert.Contains("Workspace load skipped", await RunIncrementalAsync());
        await Task.Delay(1100);

        WriteProjectFile(newFile);
        using (var store = OpenStore(DbPath))
        {
            foreach (var mode in new[] { FreshnessMode.Auto, FreshnessMode.Hash })
            {
                var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, originalId, mode);
                Assert.Equal("stale", stamp.State);
                Assert.Equal([$"src/{Project}/{newFile}"], stamp.ChangedDocumentsSample);
            }
        }

        var output = await RunIncrementalAsync();

        Assert.DoesNotContain("Workspace load skipped", output);
        using (var store = OpenStore(DbPath))
        {
            var selectedId = store.GetSelectedLatestSnapshotId(WorkspaceId.Create(TestDir, SolutionPath).Value);
            Assert.NotNull(selectedId);
            Assert.NotEqual(originalId, selectedId);
            Assert.Equal("fresh", WorkspaceFreshness.CheckFreshnessCheap(store, selectedId, FreshnessMode.Auto).State);
        }

        Assert.Contains("Workspace load skipped", await RunIncrementalAsync());
    }

    [Fact]
    public async Task NewAdditionalFileOfOneTargetFrameworkTriggersReindex()
    {
        CreateProject(Project, new Dictionary<string, string> { ["Widget.cs"] = WidgetSource },
            targetFramework: "net9.0;net10.0");
        AddProjectItems("<AdditionalFiles Include=\"data\\*.proto2\" Condition=\"'$(TargetFramework)' == 'net10.0'\" />");
        RestoreSolution();
        await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        WriteProjectFile("data/first.proto2");

        Assert.DoesNotContain("Workspace load skipped", await RunIncrementalAsync());
    }

    [Theory]
    [InlineData("other/first.proto2")]
    [InlineData("data/skip/first.proto2")]
    [InlineData("data/removed.proto2")]
    [InlineData("data/first.md")]
    public async Task NewFileOutsideTheAdditionalFilesGlobStillSkips(string newFile)
    {
        Seed();
        AddProjectItems("<AdditionalFiles Include=\"data\\**\\*.proto2\" Exclude=\"data\\skip\\**\" /><AdditionalFiles Remove=\"data\\removed.proto2\" />");
        var snapshotId = await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        WriteProjectFile(newFile);

        using (var store = OpenStore(DbPath))
            Assert.Equal("fresh", WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto).State);
        Assert.Contains("Workspace load skipped", await RunIncrementalAsync());
    }

    [Fact]
    public async Task RecordedAdditionalFile_IsStaleOnlyAfterItsOwnEdit()
    {
        Seed();
        AddProjectItems("<AdditionalFiles Include=\"data\\*.proto2\" />");
        var recorded = WriteProjectFile("data/one.proto2");
        var snapshotId = await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        WriteProjectFile("data/notes.md");
        using var store = OpenStore(DbPath);
        Assert.Equal("fresh", WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto).State);

        File.SetLastWriteTimeUtc(recorded, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal("stale", WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto).State);
        Assert.Equal("fresh", WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Hash).State);

        File.WriteAllText(recorded, "edited\n");
        File.SetLastWriteTimeUtc(recorded, DateTime.UtcNow.AddSeconds(5));
        var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Hash);
        Assert.Equal([$"src/{Project}/data/one.proto2"], stamp.ChangedDocumentsSample);
    }

    [Fact]
    public async Task UnrelatedNewFileStillSkips()
    {
        Seed();
        RestoreSolution();
        await RunFullIndexAsync(DbPath);
        await Task.Delay(1100);

        File.WriteAllText(Path.Combine(TestDir, "src", Project, "notes.md"), "hello\n");
        File.WriteAllText(Path.Combine(TestDir, "src", Project, "notes.json"), "{}\n");
        var output = await RunIncrementalAsync();

        Assert.Contains("Workspace load skipped", output);
    }
}
