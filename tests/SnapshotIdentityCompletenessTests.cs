using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Lurp.Handlers;
using System.Text.Json;

namespace Lurp.Tests;

/// <summary>
///     Phase-A identity-completeness tests: configuration-only changes that must
///     force a rebuild but do not on main. Both fail on main because
///     <see cref="SnapshotIdentityInput" /> hashes only workspace id, document
///     hashes, target frameworks, project references, SDK/compiler/extractor
///     versions, and skipped adapters — not metadata references (A3) or
///     compilation options (A4) — and <see cref="WorkspaceFreshness" /> has no
///     comparators for either.
/// </summary>
public sealed class SnapshotIdentityCompletenessTests : IntegrationTestBase
{
    [Fact]
    public void SpecificDiagnosticOptions_OrderDoesNotChangeIdentity()
    {
        using var workspace = new AdhocWorkspace();
        workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), filePath: SolutionPath));
        var project = workspace.AddProject("P", LanguageNames.CSharp);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        WorkspaceInfo Info(IEnumerable<KeyValuePair<string, ReportDiagnostic>> values) =>
            new(project.WithCompilationOptions(options.WithSpecificDiagnosticOptions(values)).Solution, TestDir);

        var first = Info([new("CS0168", ReportDiagnostic.Suppress), new("CS0219", ReportDiagnostic.Error)]);
        var reversed = Info([new("CS0219", ReportDiagnostic.Error), new("CS0168", ReportDiagnostic.Suppress)]);
        var changed = Info([new("CS0168", ReportDiagnostic.Warn), new("CS0219", ReportDiagnostic.Error)]);
        Assert.Equal(first.CompilationOptionsFingerprints["P"], reversed.CompilationOptionsFingerprints["P"]);
        Assert.Equal(SnapshotIdentity.Create(first, new HashSet<string>()), SnapshotIdentity.Create(reversed, new HashSet<string>()));
        Assert.NotEqual(SnapshotIdentity.Create(first, new HashSet<string>()), SnapshotIdentity.Create(changed, new HashSet<string>()));
    }

    [Theory]
    [InlineData("<NoWarn>CS0168</NoWarn>", null)]
    [InlineData("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", "Error")]
    public async Task DiagnosticSettingsChange_ForcesRebuild(string property, string? expectedSeverity)
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["X.cs"] = "public class X { public void M() { int unused; } }"
        });
        var propsPath = Path.Combine(TestDir, "Directory.Build.props");
        File.WriteAllText(propsPath, "<Project />");
        var originalId = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
            Assert.Contains(store.GetDiagnostics(originalId), d => d.Id == "CS0168" && d.Severity == "Warning");

        File.WriteAllText(propsPath, $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");
        var status = await CapturingOutputSink.CaptureAsync(sink => StatusHandler.Run([
            $"--output-dir={TestDir}", $"--solution={SolutionPath}", "--json"
        ], sink));
        Assert.Null(status.Failure);
        using (var json = JsonDocument.Parse(status.Stdout))
        {
            Assert.False(json.RootElement.GetProperty("is_fresh").GetBoolean());
            Assert.Contains("CompilationOptionsChanged", json.RootElement.GetProperty("mismatches").GetRawText());
        }
        var info = await LoadWorkspaceInfoAsync();
        using (var store = OpenStore(DbPath))
        {
            var original = store.LoadLatestSnapshot(info.Id.Value)!;
            var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(info, SnapshotManifest.FromStorageManifest(original));
            Assert.Contains(mismatches, m => m.Kind == MismatchKind.CompilationOptionsChanged);
        }
        var freshDb = Path.Combine(TestDir, "fresh.db");
        var freshId = await RunFullIndexAsync(freshDb);
        Assert.NotEqual(originalId, freshId);

        var (newId, output) = await RunIndexAsync("incremental");
        Assert.Contains("Full rebuild required", output);
        Assert.NotEqual(originalId, newId);
        Assert.Equal(freshId, newId);
        using (var store = OpenStore(DbPath))
        {
            var diagnostics = store.GetDiagnostics(newId).Where(d => d.Id == "CS0168").ToList();
            if (expectedSeverity == null) Assert.Empty(diagnostics);
            else Assert.Contains(diagnostics, d => d.Severity == expectedSeverity);
        }
        using (var fresh = OpenStore(freshDb))
        using (var incremental = OpenStore(DbPath))
            Assert.Equal(fresh.GetDiagnostics(freshId).Where(d => d.Id == "CS0168").Select(d => d.Severity),
                incremental.GetDiagnostics(newId).Where(d => d.Id == "CS0168").Select(d => d.Severity));
        Assert.Equal(newId, await RunFullIndexNoDeleteAsync(DbPath));
    }

    [Fact]
    public async Task EditorConfigSeverityChange_ConvergesWithFullIndex()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["X.cs"] = "public class X { public void M() { int unused; } }"
        });
        var originalId = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
            Assert.Contains(store.GetDiagnostics(originalId), d => d.Id == "CS0168" && d.Severity == "Warning");

        File.WriteAllText(Path.Combine(TestDir, ".editorconfig"),
            "root = true\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
        var (incrementalId, output) = await RunIndexAsync("incremental");
        Assert.Contains("Full rebuild required", output);
        Assert.NotEqual(originalId, incrementalId);
        using (var store = OpenStore(DbPath))
            Assert.Contains(store.GetDiagnostics(incrementalId), d => d.Id == "CS0168" && d.Severity == "Error");

        var fullId = await RunFullIndexAsync(Path.Combine(TestDir, "fresh-editorconfig.db"));
        Assert.Equal(fullId, incrementalId);
        using var full = OpenStore(Path.Combine(TestDir, "fresh-editorconfig.db"));
        Assert.Contains(full.GetDiagnostics(fullId), d => d.Id == "CS0168" && d.Severity == "Error");
    }

    [Fact]
    public async Task DeletingLastDocument_KeepsRootEditorConfigInIdentity()
    {
        CreateProject("P", new Dictionary<string, string> { ["X.cs"] = "public class X { }" });
        File.WriteAllText(Path.Combine(TestDir, ".editorconfig"), "root = true\n[*.cs]\nindent_size = 4\n");
        var before = await LoadWorkspaceInfoAsync();
        Assert.Contains(before.AnalyzerConfigHashes["P"].Keys, k => k.EndsWith(".editorconfig", StringComparison.Ordinal));

        TestFiles.DeleteFile(Path.Combine(TestDir, "src", "P", "X.cs"));
        var after = await LoadWorkspaceInfoAsync();

        Assert.Equal(before.AnalyzerConfigHashes["P"], after.AnalyzerConfigHashes["P"]);
    }

    [Fact]
    public async Task AnalyzerReferenceContentChange_ChangesSnapshot()
    {
        CreateProject("P", new Dictionary<string, string> { ["X.cs"] = "public class X { }" });
        var projectDir = Path.Combine(TestDir, "src", "P");
        var analyzerPath = Path.Combine(projectDir, "Analyzer.dll");
        File.Copy(typeof(WorkspaceInfo).Assembly.Location, analyzerPath);
        var projectPath = Path.Combine(projectDir, "P.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            "<ItemGroup><Analyzer Include=\"Analyzer.dll\" /></ItemGroup></Project>", StringComparison.Ordinal));
        var originalId = await RunFullIndexAsync(DbPath);
        using (var stream = new FileStream(analyzerPath, FileMode.Append, FileAccess.Write))
            stream.WriteByte(0);

        var (incrementalId, output) = await RunIndexAsync("incremental");
        Assert.Contains("Full rebuild required", output);
        Assert.NotEqual(originalId, incrementalId);
        Assert.Equal(await RunFullIndexAsync(Path.Combine(TestDir, "fresh-analyzer.db")), incrementalId);
    }

    [SkippableFact]
    public async Task UnreadableAnalyzerReference_DoesNotThrow_AndRecordsUnreadable()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file permissions.");

        CreateProject("P", new Dictionary<string, string> { ["X.cs"] = "public class X { }" });
        var projectDir = Path.Combine(TestDir, "src", "P");
        var analyzerPath = Path.Combine(projectDir, "Locked.dll");
        File.Copy(typeof(WorkspaceInfo).Assembly.Location, analyzerPath);
        var projectPath = Path.Combine(projectDir, "P.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            "<ItemGroup><Analyzer Include=\"Locked.dll\" /></ItemGroup></Project>", StringComparison.Ordinal));

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(analyzerPath, UnixFileMode.None);
        try
        {
            try
            {
                using var stream = File.OpenRead(analyzerPath);
                Skip.If(true, "The test process can read an unreadable file (for example, it runs as root).");
            }
            catch (UnauthorizedAccessException)
            {
            }

            var info = await LoadWorkspaceInfoAsync();

            Assert.Contains("Locked.dll|sha256=unreadable", info.AnalyzerReferenceIdentities["P"]);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(analyzerPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task MovedProjectWithSameDocument_ForcesFullRebuild()
    {
        CreateProject("P", new Dictionary<string, string> { ["X.cs"] = "public class X { }" });
        var projectDir = Path.Combine(TestDir, "src", "P");
        var oldPath = Path.Combine(projectDir, "P.csproj");
        var project = File.ReadAllText(oldPath).Replace("</Project>",
            "<PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include=\"X.cs\" /></ItemGroup></Project>", StringComparison.Ordinal);
        File.WriteAllText(oldPath, project);
        var originalId = await RunFullIndexAsync(DbPath);

        var movedDir = Path.Combine(projectDir, "moved");
        Directory.CreateDirectory(movedDir);
        File.WriteAllText(Path.Combine(movedDir, "P.csproj"), project.Replace("Include=\"X.cs\"", "Include=\"../X.cs\"", StringComparison.Ordinal));
        TestFiles.DeleteFile(oldPath);
        File.WriteAllText(SolutionPath, File.ReadAllText(SolutionPath).Replace("src/P/P.csproj", "src/P/moved/P.csproj", StringComparison.Ordinal));
        RestoreSolution();

        var (newId, output) = await RunIndexAsync("incremental");
        Assert.Contains("Full rebuild required", output);
        Assert.NotEqual(originalId, newId);
        using var store = OpenStore(DbPath);
        Assert.Contains(store.LoadSnapshot(newId)!.Projects, p => p.Name == "P" && p.ProjectPath!.Replace('\\', '/').EndsWith("src/P/moved/P.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PackageReferenceChange_ForcesRebuild()
    {
        var source = new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        };

        CreateProject("P", source, []);
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);

        // Capture the V1 manifest now: after the second index writes V2, the
        // latest-snapshot lookup below would return V2's manifest and the
        // comparison would be current-vs-itself.
        SnapshotRow storedV1;
        using (var store = OpenStore(DbPath))
        {
            storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                       ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
        }

        // Rewrites the .csproj in place with a package reference. Written
        // directly rather than via CreateProject, whose slnx append would add
        // a duplicate project entry and make dotnet restore fail with MSB4025.
        WriteFile("P", "P.csproj", """
                                   <Project Sdk="Microsoft.NET.Sdk">
                                     <PropertyGroup>
                                       <TargetFramework>net10.0</TargetFramework>
                                       <ImplicitUsings>enable</ImplicitUsings>
                                       <Nullable>enable</Nullable>
                                     </PropertyGroup>
                                     <ItemGroup>
                                       <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                                     </ItemGroup>
                                   </Project>
                                   """);
        RestoreSolution();

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // Assertion 1: the identity must change. Fails on main: a
        // <PackageReference> change touches no hashed field, so
        // SnapshotIdentity.Create returns the same id for both.
        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        // Assertion 2: a second full index into the same db must write a new
        // snapshot. Fails on main: ExistingSnapshotPolicy returns Reuse, so
        // "reusing it" (IndexRunner).
        var snapshotV2 = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(2, store.GetSnapshotIds(workspaceInfoV1.Id.Value).Count);
            Assert.NotEqual(snapshotV1, snapshotV2);
        }

        // Assertion 3: the full-rebuild freshness gate must report a mismatch.
        // Fails on main: no metadata-reference comparator exists in
        // WorkspaceFreshness.GetFullRebuildMismatches.
        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
            workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
        Assert.NotEmpty(mismatches);
    }

    [Fact]
    public async Task DefineConstantsChange_ForcesRebuild()
    {
        var source = new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                         #if FEATURE
                             public int Extra() => 1;
                         #endif
                             public int Base() => 0;
                         }
                         """
        };

        CreateProject("P", source);
        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);

        // Capture the V1 manifest now: after the second index writes V2, the
        // latest-snapshot lookup below would return V2's manifest and the
        // comparison would be current-vs-itself.
        SnapshotRow storedV1;
        using (var store = OpenStore(DbPath))
        {
            storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                       ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
        }

        // Rewrites the .csproj in place to flip <DefineConstants>. Written
        // directly rather than via CreateProject, whose slnx append would add
        // a duplicate project entry and break solution loading.
        WriteFile("P", "P.csproj", """
                                   <Project Sdk="Microsoft.NET.Sdk">
                                     <PropertyGroup>
                                       <TargetFramework>net10.0</TargetFramework>
                                       <ImplicitUsings>enable</ImplicitUsings>
                                       <Nullable>enable</Nullable>
                                       <DefineConstants>FEATURE</DefineConstants>
                                     </PropertyGroup>
                                   </Project>
                                   """);
        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // Assertion 1: the identity must change. Fails on main: flipping
        // <DefineConstants> changes ParseOptions.PreprocessorSymbolNames, which
        // the identity payload does not capture, while the document bytes stay
        // byte-identical (only the #if branch taken changes).
        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        // Assertion 2: a second full index into the same db must write a new
        // snapshot. Fails on main for the same reason as assertion 1.
        var snapshotV2 = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(2, store.GetSnapshotIds(workspaceInfoV1.Id.Value).Count);
            Assert.NotEqual(snapshotV1, snapshotV2);
        }

        // Assertion 3: the full-rebuild freshness gate must report a mismatch.
        // Expected to fail on main: no compilation-options comparator exists
        // until Phase B adds CheckCompilationOptions — this is one of the
        // three things B closes.
        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
            workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
        Assert.NotEmpty(mismatches);
    }

    [Fact]
    public async Task AssemblyNameChange_ForcesRebuild()
    {
        var source = new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        };

        CreateProject("P", source);
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);

        // Capture the V1 manifest now: after the second index writes V2, the
        // latest-snapshot lookup below would return V2's manifest and the
        // comparison would be current-vs-itself.
        SnapshotRow storedV1;
        using (var store = OpenStore(DbPath))
        {
            storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                       ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
        }

        // Rewrites the .csproj in place to change <AssemblyName> and nothing
        // else. Written directly rather than via CreateProject, whose slnx
        // append would add a duplicate project entry and break solution loading.
        WriteFile("P", "P.csproj", """
                                   <Project Sdk="Microsoft.NET.Sdk">
                                     <PropertyGroup>
                                       <TargetFramework>net10.0</TargetFramework>
                                       <ImplicitUsings>enable</ImplicitUsings>
                                       <Nullable>enable</Nullable>
                                       <AssemblyName>Renamed.P</AssemblyName>
                                     </PropertyGroup>
                                   </Project>
                                   """);
        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // Assertion 1: the identity must change. Every symbol id ends with the
        // assembly identity, so an <AssemblyName> change makes every symbol id
        // of the project wrong; the identity payload must capture it.
        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        // Assertion 2: a second full index into the same db must write a new
        // snapshot.
        var snapshotV2 = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(2, store.GetSnapshotIds(workspaceInfoV1.Id.Value).Count);
            Assert.NotEqual(snapshotV1, snapshotV2);
        }

        // Assertion 3: the full-rebuild freshness gate must report a mismatch,
        // and it must be the assembly-name one.
        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
            workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
        Assert.Contains(mismatches, m => m.Kind == MismatchKind.AssemblyNameChanged);
    }

    [Fact]
    public async Task CompileRemoveForOneTfm_ForcesRebuild()
    {
        CreateProject("P",
            new Dictionary<string, string>
            {
                ["X.cs"] = """
                           namespace P;

                           public static class X
                           {
                           #if NET9_0
                               public static int OnlyNet9() => 9;
                           #endif
                           }
                           """
            },
            targetFramework: "net9.0;net10.0");
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);
        Assert.Contains("M:P.X.OnlyNet9", SymbolDocCommentIds(DbPath, snapshotV1));

        // Rewrites P.csproj in place to drop X.cs from the net9.0 compilation.
        // No document content changes, so before the fix the project → document
        // membership was not hashed anywhere.
        WriteFile("P", "P.csproj", """
                                   <Project Sdk="Microsoft.NET.Sdk">
                                     <PropertyGroup>
                                       <TargetFrameworks>net9.0;net10.0</TargetFrameworks>
                                       <ImplicitUsings>enable</ImplicitUsings>
                                       <Nullable>enable</Nullable>
                                     </PropertyGroup>
                                     <ItemGroup Condition="'$(TargetFramework)' == 'net9.0'">
                                       <Compile Remove="X.cs" />
                                     </ItemGroup>
                                   </Project>
                                   """);
        RestoreSolution();

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // Assertion 1: the identity must change. Fails before the fix: membership
        // is not part of the payload and the document bytes are identical.
        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        // Assertion 2: the full-rebuild freshness gate must report a mismatch.
        using (var store = OpenStore(DbPath))
        {
            var storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                           ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
            var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
                workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
            Assert.Contains(mismatches, m => m.Kind == MismatchKind.ProjectDocumentsChanged);
        }

        // Assertion 3: a full index over the same database must write the new
        // workspace and drop the net9.0-only member.
        var snapshotV2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshotV1, snapshotV2);
        Assert.DoesNotContain("M:P.X.OnlyNet9", SymbolDocCommentIds(DbPath, snapshotV2));
    }

    [Fact]
    public async Task LinkedFileAddedToSecondProject_ForcesRebuild()
    {
        CreateProject("A", new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                            namespace A;

                            public static class Shared
                            {
                                public static int Foo() => 1;
                            }
                            """
        });
        CreateProject("B", new Dictionary<string, string>
        {
            ["B.cs"] = """
                       namespace B;

                       public static class BType
                       {
                       }
                       """
        });
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);

        // Rewrites B.csproj in place to compile A's file through a link. The
        // file bytes do not change; only the project → document membership does.
        WriteFile("B", "B.csproj", """
                                   <Project Sdk="Microsoft.NET.Sdk">
                                     <PropertyGroup>
                                       <TargetFramework>net10.0</TargetFramework>
                                       <ImplicitUsings>enable</ImplicitUsings>
                                       <Nullable>enable</Nullable>
                                     </PropertyGroup>
                                     <ItemGroup>
                                       <Compile Include="..\A\Shared.cs" Link="Shared.cs" />
                                     </ItemGroup>
                                   </Project>
                                   """);
        RestoreSolution();

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // Assertion 1: the identity must change. Fails before the fix: the
        // linked file's bytes and every hashed option are unchanged.
        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        // Assertion 2: the full-rebuild freshness gate must report a mismatch.
        using (var store = OpenStore(DbPath))
        {
            var storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                           ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
            var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
                workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
            Assert.Contains(mismatches, m => m.Kind == MismatchKind.ProjectDocumentsChanged);
        }

        // Assertion 3: the rebuild must write a new snapshot instead of reusing
        // the stale identity.
        var snapshotV2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshotV1, snapshotV2);
    }

    [Fact]
    public async Task UnchangedMultiTargetProject_SecondIndex_ReportsNoChangesAndKeepsSnapshotId()
    {
        CreateProject("P",
            new Dictionary<string, string>
            {
                ["X.cs"] = """
                           namespace P;

                           public static class X
                           {
                               public static int Value() => 42;
                           }
                           """
            },
            targetFramework: "net9.0;net10.0");
        RestoreSolution();

        var snapshotV1 = await RunFullIndexAsync(DbPath);

        // A second full index over the same multi-target project. The
        // compilation-options fingerprint must hash exactly the documents
        // BuildDocumentMap keeps, not the generated obj/ documents it filters
        // out, so the identity must not change when no source changed.
        var sink = new CapturingOutputSink();
        using var store = OpenStore(DbPath);
        await IndexRunner.RunAsync(
            store, SolutionPath,
            [], "full",
            false, sink, false, false, CancellationToken.None);

        Assert.Contains("Identical complete snapshot", sink.Output.ToString());
        Assert.Contains($"Index complete. Snapshot: {snapshotV1}", sink.Output.ToString());
        Assert.Contains("Total time (snapshot reused, nothing rebuilt):", sink.Output.ToString());
        Assert.DoesNotContain("Total time (full rebuild)", sink.Output.ToString());

        var latest = store.LoadLatestSnapshot()
                     ?? throw new InvalidOperationException("No snapshot after the second index.");
        Assert.Equal(snapshotV1, latest.SnapshotId);
        Assert.Single(store.GetSnapshotIds(latest.WorkspaceId));
    }

    [Fact]
    public async Task AddedFile_StaysIncremental()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        });
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        _ = await RunFullIndexAsync(DbPath);

        WriteFile("P", "Extra.cs", """
                                    namespace P;

                                    public static class Extra
                                    {
                                        public static int Value() => 1;
                                    }
                                    """);

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // A plain file add must stay on the incremental path: the new path is
        // absent from the stored document set, so the membership gate is silent.
        using var store = OpenStore(DbPath);
        var storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                       ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
            workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
        Assert.DoesNotContain(mismatches, m => m.Kind == MismatchKind.ProjectDocumentsChanged);
    }

    [Fact]
    public async Task DeletedFile_StaysIncremental()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """,
            ["Extra.cs"] = """
                           namespace P;

                           public static class Extra
                           {
                               public static int Value() => 1;
                           }
                           """
        });
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        _ = await RunFullIndexAsync(DbPath);

        DeleteFile("P", "Extra.cs");

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // A plain file delete must stay on the incremental path: the removed
        // path is absent from the current document set, so the gate is silent.
        using var store = OpenStore(DbPath);
        var storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                       ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
            workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
        Assert.DoesNotContain(mismatches, m => m.Kind == MismatchKind.ProjectDocumentsChanged);
    }

    [Fact]
    public async Task NullStoredDocumentPaths_TreatedAsUnknown_NoMembershipMismatch()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        });
        RestoreSolution();

        var workspaceInfo = await LoadWorkspaceInfoAsync();
        var snapshotId = await RunFullIndexAsync(DbPath);

        // Simulates a pre-032 snapshot: the column exists but holds null, which
        // means "unknown", so the membership comparator must skip the project.
        await using (var connection = TestDatabase.Open(DbPath))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE projects SET document_paths_json = NULL WHERE snapshot_id = @sid;";
            command.Parameters.AddWithValue("@sid", snapshotId);
            command.ExecuteNonQuery();
        }

        using var store = OpenStore(DbPath);
        var stored = store.LoadLatestSnapshot(workspaceInfo.Id.Value)
                     ?? throw new InvalidOperationException("No stored snapshot manifest.");
        var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
            workspaceInfo, SnapshotManifest.FromStorageManifest(stored));
        Assert.DoesNotContain(mismatches, m => m.Kind == MismatchKind.ProjectDocumentsChanged);
    }

    [Fact]
    public async Task ProjectReferenceChange_ForcesRebuild()
    {
        CreateProject("Q", new Dictionary<string, string>
        {
            ["Q.cs"] = """
                       namespace Q;

                       public static class QHelper
                       {
                           public static int Twice(int v) => v * 2;
                       }
                       """
        });
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        }, projectReferences: ["Q"]);
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        _ = await RunFullIndexAsync(DbPath);

        // Rewrites P.csproj in place to drop the project reference. Written
        // directly rather than via CreateProject, whose slnx append would add
        // a duplicate project entry and break solution loading.
        WriteFile("P", "P.csproj", """
                                   <Project Sdk="Microsoft.NET.Sdk">
                                     <PropertyGroup>
                                       <TargetFramework>net10.0</TargetFramework>
                                       <ImplicitUsings>enable</ImplicitUsings>
                                       <Nullable>enable</Nullable>
                                     </PropertyGroup>
                                   </Project>
                                   """);
        RestoreSolution();

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        // Assertion 1: the identity must change (project graph is part of the
        // deterministic payload). Pins the existing correct gate.
        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        // Assertion 2: the full-rebuild freshness gate must report a mismatch.
        // Pins the existing CheckProjectGraph comparator.
        using (var store = OpenStore(DbPath))
        {
            var storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                           ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
            var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
                workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
            Assert.Contains(mismatches, m => m.Kind == MismatchKind.ProjectReferenceChanged);
        }
    }

    [Fact]
    public async Task ExtractorVersionBump_ForcesRebuildAndConvergesWithCleanBuild()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        });
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var originalId = await RunFullIndexAsync(DbPath);
        string? configurationHash;
        using (var store = OpenStore(DbPath))
            configurationHash = store.LoadSnapshotMetadata(originalId)!.ConfigurationHash;
        Assert.NotNull(configurationHash);

        await using (var connection = TestDatabase.Open(DbPath))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE snapshots SET extractor_version = @newVersion WHERE snapshot_id = @sid;";
            command.Parameters.AddWithValue("@newVersion", "9.9.9-bump");
            command.Parameters.AddWithValue("@sid", originalId);
            command.ExecuteNonQuery();
        }

        using (var store = OpenStore(DbPath))
        {
            var storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                           ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
            Assert.Equal(configurationHash, store.LoadSnapshotMetadata(originalId)!.ConfigurationHash);
            var mismatches = WorkspaceFreshness.GetFullRebuildMismatches(
                workspaceInfoV1, SnapshotManifest.FromStorageManifest(storedV1));
            var versionMismatch = Assert.Single(mismatches);
            Assert.Equal(MismatchKind.VersionChanged, versionMismatch.Kind);
            Assert.Equal("Extractor version changed.", versionMismatch.Description);
            Assert.DoesNotContain(mismatches, m => m.Description == "Configuration inputs changed.");
        }

        var (rebuiltId, output) = await RunIndexAsync("incremental");
        Assert.Contains("Loading solution...", output);
        Assert.Contains("Full rebuild required", output);
        var freshDb = Path.Combine(TestDir, "fresh-extractor-bump.db");
        var freshId = await RunFullIndexAsync(freshDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, rebuiltId, freshDb, freshId);
        using (var store = OpenStore(DbPath))
        {
            var rebuilt = store.LoadSnapshotMetadata(rebuiltId)
                          ?? throw new InvalidOperationException("No rebuilt snapshot metadata.");
            Assert.Equal(VersionConstants.ExtractorVersion, rebuilt.ExtractorVersion);
            Assert.Equal(configurationHash, rebuilt.ConfigurationHash);
        }

        var (reusedId, reusedOutput) = await RunIndexAsync("incremental");
        Assert.Equal(rebuiltId, reusedId);
        Assert.Contains("Workspace load skipped", reusedOutput);
    }

    [Fact]
    public async Task Force_RebuildsIdenticalWorkspace()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        });
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);

        // A second full index over the identical workspace must reuse the
        // deterministic snapshot id and write nothing new.
        var snapshotV2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.Equal(snapshotV1, snapshotV2);

        DateTime? builtBeforeForce;
        using (var store = OpenStore(DbPath))
        {
            builtBeforeForce = store.LoadLatestSnapshot()?.CreatedAtUtc;
        }

        // --force must run re-extraction anyway while keeping the same
        // deterministic id (identical workspace => identical id).
        await Task.Delay(100);
        var snapshotV3 = await RunFullIndexNoDeleteAsync(DbPath, true);
        Assert.Equal(snapshotV1, snapshotV3);

        using (var store = OpenStore(DbPath))
        {
            // The forced rebuild replaced the snapshot in place: no duplicate
            // id rows, and the row was re-written (built_at advanced).
            Assert.Single(store.GetSnapshotIds(workspaceInfoV1.Id.Value));
            var latest = store.LoadLatestSnapshot()
                         ?? throw new InvalidOperationException("No snapshot after forced rebuild.");
            Assert.True(latest.CreatedAtUtc > builtBeforeForce,
                $"Expected the forced rebuild to re-write the snapshot row (built_at {builtBeforeForce:o} -> {latest.CreatedAtUtc:o}).");
        }
    }

    [Fact]
    public async Task Freshness_StatVsHash_TouchWithoutEdit_IsFreshUnderHashMode()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = """
                         namespace P;

                         public class Svc
                         {
                             public int Value() => 42;
                         }
                         """
        });
        RestoreSolution();

        var snapshotV1 = await RunFullIndexAsync(DbPath);

        var svcPath = Path.Combine(TestDir, "src", "P", "Svc.cs");
        File.SetLastWriteTimeUtc(svcPath, DateTime.UtcNow.AddSeconds(5));

        // Stat-only mode sees the touched mtime and reports stale; hash mode
        // re-hashes the unchanged bytes and reports fresh. Pins the existing
        // CheckFreshnessCheap behavior.
        using (var store = OpenStore(DbPath))
        {
            var statStamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotV1, FreshnessMode.Auto);
            Assert.Equal("stale", statStamp.State);

            var hashStamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotV1, FreshnessMode.Hash);
            Assert.Equal("fresh", hashStamp.State);
        }
    }

    private static HashSet<string> SymbolDocCommentIds(string dbPath, string snapshotId)
    {
        using var connection = TestDatabase.Open(dbPath);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.doc_comment_id
            FROM snapshot_symbols ss
            JOIN symbols s ON s.symbol_id = ss.symbol_id
            WHERE ss.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);

        var result = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    [Fact]
    public async Task SnapshotIdentity_ChangesWhenOnePerExtractorVersionChanges()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = "namespace P; public class Svc { public int Value() => 42; }"
        }, []);
        RestoreSolution();

        var input = SnapshotIdentityInput.FromWorkspace(await LoadWorkspaceInfoAsync(), new HashSet<string>());

        Assert.Equal("di-v4", input.ExtractorVersions["Dependency Injection"]);
        var old = input with
        {
            ExtractorVersions = new Dictionary<string, string>(input.ExtractorVersions, StringComparer.Ordinal)
            {
                ["Dependency Injection"] = "di-v3"
            }
        };
        Assert.NotEqual(SnapshotIdentity.Create(old), SnapshotIdentity.Create(input));
        Assert.NotEqual(SnapshotIdentity.CreateConfigurationHash(old), SnapshotIdentity.CreateConfigurationHash(input));

        // Only one per-extractor version changes. Only the ExtractorVersions map can make the ids differ.
        var versions = new Dictionary<string, string>(input.ExtractorVersions, StringComparer.Ordinal);
        var name = versions.Keys.OrderBy(k => k, StringComparer.Ordinal).First();
        versions[name] += ".1";

        Assert.NotEqual(SnapshotIdentity.Create(input), SnapshotIdentity.Create(input with { ExtractorVersions = versions }));
    }

    [Fact]
    public async Task SnapshotIdentityInput_ExtractorVersions_CoverTheRegistry()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = "namespace P; public class Svc { public int Value() => 42; }"
        }, []);
        RestoreSolution();

        var input = SnapshotIdentityInput.FromWorkspace(await LoadWorkspaceInfoAsync(), new HashSet<string>());

        Assert.Equal(ExtractorRegistry.All.Count, input.ExtractorVersions.Count);
        foreach (var extractor in ExtractorRegistry.All)
            Assert.Equal(extractor.Version, input.ExtractorVersions[extractor.Name]);
    }

    [Fact]
    public async Task SnapshotIdentity_IsStableForEqualInputs()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Svc.cs"] = "namespace P; public class Svc { public int Value() => 42; }"
        }, []);
        RestoreSolution();

        var first = SnapshotIdentity.Create(await LoadWorkspaceInfoAsync(), new HashSet<string>());
        var second = SnapshotIdentity.Create(await LoadWorkspaceInfoAsync(), new HashSet<string>());

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task InternalsVisibleTo_FromTheProjectFileItem_IsAnIdentityInput()
    {
        CreateProject("Lib", new Dictionary<string, string>
        {
            ["Kept.cs"] = """
                          namespace Lib;

                          internal static class Kept
                          {
                              internal static void Unused() { }
                          }
                          """
        });
        WriteFile("Lib", "Lib.csproj", """
                                       <Project Sdk="Microsoft.NET.Sdk">
                                         <PropertyGroup>
                                           <TargetFramework>net10.0</TargetFramework>
                                           <ImplicitUsings>enable</ImplicitUsings>
                                           <Nullable>enable</Nullable>
                                         </PropertyGroup>
                                         <ItemGroup>
                                           <InternalsVisibleTo Include="Lib.Tests" />
                                         </ItemGroup>
                                       </Project>
                                       """);
        RestoreSolution();

        var workspaceInfoV1 = await LoadWorkspaceInfoAsync();
        var snapshotV1 = await RunFullIndexAsync(DbPath);

        SnapshotRow storedV1;
        using (var store = OpenStore(DbPath))
        {
            storedV1 = store.LoadLatestSnapshot(workspaceInfoV1.Id.Value)
                       ?? throw new InvalidOperationException("No stored V1 snapshot manifest.");
        }

        // Change only the <InternalsVisibleTo> item in the project file, with no source edit.
        WriteFile("Lib", "Lib.csproj", """
                                       <Project Sdk="Microsoft.NET.Sdk">
                                         <PropertyGroup>
                                           <TargetFramework>net10.0</TargetFramework>
                                           <ImplicitUsings>enable</ImplicitUsings>
                                           <Nullable>enable</Nullable>
                                         </PropertyGroup>
                                         <ItemGroup>
                                           <InternalsVisibleTo Include="Other" />
                                         </ItemGroup>
                                       </Project>
                                       """);
        RestoreSolution();

        var workspaceInfoV2 = await LoadWorkspaceInfoAsync();

        Assert.NotEqual(
            SnapshotIdentity.Create(workspaceInfoV1, new HashSet<string>()),
            SnapshotIdentity.Create(workspaceInfoV2, new HashSet<string>()));

        var freshness = WorkspaceFreshness.CheckFreshness(
            workspaceInfoV2, SnapshotManifest.FromStorageManifest(storedV1));
        Assert.False(freshness.IsFresh);
        Assert.Contains(freshness.Mismatches, m => m.Kind == MismatchKind.InternalsVisibleToChanged);

        // Also verify --mode=status reports the mismatch against the first snapshot.
        var output = new CapturingOutputSink();
        await Lurp.Handlers.StatusHandler.Run(
            [$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}", "--json"],
            output);
        var json = output.Stdout;
        Assert.Contains(nameof(MismatchKind.InternalsVisibleToChanged), json);
        Assert.NotEmpty(snapshotV1);
    }

    private async Task<WorkspaceInfo> LoadWorkspaceInfoAsync()
    {
        using var workspace = MSBuildWorkspace.Create(LurpCache.CreateWorkspaceGlobalProperties(SolutionPath));
        var solution = await workspace.OpenSolutionAsync(SolutionPath);
        solution = CompilerDocumentationMode.Apply(solution);
        return new WorkspaceInfo(solution, TestDir);
    }
}
