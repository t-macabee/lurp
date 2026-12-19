using System.Text.Json;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
///     T04: a compile item that an MSBuild target writes into the project's intermediate
///     directory is indexed as a generated document with a stable
///     <c>~generated/&lt;Project&gt;/msbuild/obj/&lt;relative path&gt;</c> id.
/// </summary>
public sealed class MsBuildIntermediateDocumentTests : IntegrationTestBase
{
    private const string ProjectName = "App";

    // Expected ids follow the T04 identity rule: <project dir>/~generated/<project>/msbuild/obj/
    // plus the item path relative to the intermediate directory.
    private const string GenDocument = "src/App/~generated/App/msbuild/obj/Extra/Gen.cs";

    // Microsoft.NET.GenerateAssemblyInfo.targets:21 writes
    // $(IntermediateOutputPath)$(MSBuildProjectName).AssemblyInfo.cs.
    private const string AssemblyInfoDocument = "src/App/~generated/App/msbuild/obj/App.AssemblyInfo.cs";

    private const string GenLine = "public static class Gen { public static int M() { return 1%3B } }";
    private const string GenLineWithM2 =
        "public static class Gen { public static int M() { return 1%3B } public static int M2() { return 2%3B } }";

    [Fact]
    public async Task IntermediateCompileItem_IsIndexedAsGeneratedDocument()
    {
        CreateFixture();

        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, CancellationToken.None);
        var snapshotId = store.LoadLatestSnapshot()!.SnapshotId;

        var documents = ReadDocuments(snapshotId);
        Assert.Equal((true, DocumentOrigins.Source), documents[GenDocument]);
        Assert.Equal((true, DocumentOrigins.Source), documents[AssemblyInfoDocument]);
        Assert.DoesNotContain(store.GetBindingIncompleteness(snapshotId, ProjectName),
            row => row.Reason == BindingIncompletenessReason.ExcludedDocument);

        var symbolIds = store.GetSymbolIdsInSnapshot(snapshotId);
        var genMethod = Assert.Single(symbolIds, id => id.StartsWith("M:Fix.Gen.M|", StringComparison.Ordinal));
        var runMethod = Assert.Single(symbolIds, id => id.StartsWith("M:Fix.Caller.Run|", StringComparison.Ordinal));
        Assert.Single(FakeEdgePages.ReadOutgoing(store, snapshotId, runMethod),
            edge => edge.Kind == "Calls" && edge.TargetSymbolId == genMethod);

        var dropLine = Assert.Single(sink.Output.ToString().Split('\n'),
            line => line.Contains("edges_dropped_outside_snapshot_scope:", StringComparison.Ordinal));
        Assert.Contains("other=0", dropLine, StringComparison.Ordinal);
        store.Close();

        var hidden = CapturingOutputSink.Capture(output => GetSymbolHandler.Run(
            ["--mode=get-symbol", "--symbol=T:Fix.Gen", "--view=metadata", $"--output-dir={TestDir}"], output));
        Assert.NotNull(hidden.Failure);

        var found = CapturingOutputSink.Capture(output => GetSymbolHandler.Run(
            ["--mode=get-symbol", "--symbol=T:Fix.Gen", "--view=metadata", $"--output-dir={TestDir}", "--include-generated"], output));
        Assert.Null(found.Failure);
        using var payload = JsonDocument.Parse(found.Stdout);
        var location = Assert.Single(payload.RootElement.GetProperty("locations").EnumerateArray());
        Assert.Equal(GenDocument, location.GetProperty("document_path").GetString());
        Assert.True(location.GetProperty("is_generated").GetBoolean());
    }

    [Fact]
    public async Task ChangedTargetWithoutSourceEdit_IncrementalMatchesFull()
    {
        CreateFixture();
        await RunFullIndexAsync(DbPath);

        var csproj = ProjectFile();
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace(GenLine, GenLineWithM2, StringComparison.Ordinal));

        var incremental = await RunIncrementalIndexAsync();
        using (var store = OpenStore(DbPath))
            Assert.Contains(store.GetSymbolIdsInSnapshot(incremental),
                id => id.StartsWith("M:Fix.Gen.M2|", StringComparison.Ordinal));

        var fullDb = Path.Combine(TestDir, "full.db");
        var full = await RunFullIndexAsync(fullDb);
        Assert.Equal(full, incremental);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(fullDb, full, DbPath, incremental);
    }

    [Fact]
    public async Task ChangedTargetInputOnly_IncrementalDetectsTheItemAndMatchesFull()
    {
        CreateFixture();
        await RunFullIndexAsync(DbPath);

        File.WriteAllText(SchemaFile(), "// schema v2\n");

        var result = await RunIncrementalIndexWithResultAsync();
        Assert.True(result.SnapshotWritten);
        Assert.Equal(1, result.ChangedDocumentCount);

        var fullDb = Path.Combine(TestDir, "full.db");
        var full = await RunFullIndexAsync(fullDb);
        Assert.Equal(full, result.NewSnapshotId);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(fullDb, full, DbPath, result.NewSnapshotId);
    }

    [Fact]
    public async Task ChangedTargetInput_InvalidatesPrecheckAndStatusReportsStale()
    {
        CreateFixture();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var workspaceId = WorkspaceId.Create(TestDir, SolutionPath);
        using (var store = OpenStore(DbPath))
            Assert.NotNull(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, TestDir));

        File.WriteAllText(SchemaFile(), "// schema v2\n");

        using (var store = OpenStore(DbPath))
        {
            Assert.Null(WorkspaceFreshness.CanSkipIncrementalIndex(store, workspaceId, TestDir));
            Assert.Equal("fresh", WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Hash).State);
        }

        var status = await CapturingOutputSink.CaptureAsync(output => StatusHandler.Run(
            [$"--output-dir={TestDir}", $"--solution={SolutionPath}", "--json"], output));
        Assert.Null(status.Failure);
        using var payload = JsonDocument.Parse(status.Stdout);
        Assert.False(payload.RootElement.GetProperty("is_fresh").GetBoolean());
        Assert.Contains(payload.RootElement.GetProperty("mismatches").EnumerateArray(),
            mismatch => mismatch.GetRawText().Contains(GenDocument, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SharedIntermediateCompileItem_HasOneGeneratedDocumentPerProject()
    {
        const string generatedA = "src/A/~generated/A/msbuild/obj/Shared.cs";
        const string generatedB = "src/B/~generated/B/msbuild/obj/Shared.cs";
        foreach (var name in new[] { "A", "B" })
        {
            CreateProject(name, new Dictionary<string, string> { ["Caller.cs"] = "class Caller : Shared { }" },
                msbuildProperties: new Dictionary<string, string>
                {
                    ["IntermediateOutputPath"] = "../shared-obj/",
                    ["CustomBeforeMicrosoftCommonTargets"] = "$(MSBuildProjectDirectory)/../shared.targets"
                });
            var projectFile = Path.Combine(TestDir, "src", name, name + ".csproj");
            File.WriteAllText(projectFile, File.ReadAllText(projectFile).Replace("</Project>", """
                  <ItemGroup>
                    <Compile Include="$(IntermediateOutputPath)Shared.cs" />
                  </ItemGroup>
                </Project>
                """, StringComparison.Ordinal));
        }

        File.WriteAllText(Path.Combine(TestDir, "src", "shared.targets"), "<Project />");
        var sharedDirectory = Path.Combine(TestDir, "src", "shared-obj", "net10.0");
        Directory.CreateDirectory(sharedDirectory);
        var sharedFile = Path.Combine(sharedDirectory, "Shared.cs");
        File.WriteAllText(sharedFile, "class Shared { }");
        RestoreSolution();

        var snapshot = await RunFullIndexAsync(DbPath);
        var documents = ReadDocuments(snapshot);
        Assert.Equal((true, DocumentOrigins.Source), documents[generatedA]);
        Assert.Equal((true, DocumentOrigins.Source), documents[generatedB]);

        File.WriteAllText(sharedFile, "class Shared { public void Added() { } }");
        var incremental = await RunIncrementalIndexWithResultAsync();
        Assert.Equal(2, incremental.ChangedDocumentCount);
        using (var store = OpenStore(DbPath))
        {
            var declarationPaths = store.GetSymbolIdsInSnapshot(incremental.NewSnapshotId)
                .Where(id => id.StartsWith("M:Shared.Added|", StringComparison.Ordinal))
                .Select(id => Assert.Single(store.GetDeclarationLocations(id, incremental.NewSnapshotId, includeGenerated: true)))
                .Select(location => location.DocumentPath)
                .Order(StringComparer.Ordinal);
            Assert.Equal(new[] { generatedA, generatedB }, declarationPaths);
        }

        var fullDb = Path.Combine(TestDir, "full.db");
        var full = await RunFullIndexAsync(fullDb);
        Assert.Equal(full, incremental.NewSnapshotId);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(fullDb, full, DbPath, incremental.NewSnapshotId);
    }

    private Dictionary<string, (bool IsGenerated, string Origin)> ReadDocuments(string snapshotId)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.relative_path, dv.is_generated, dv.origin
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents d ON d.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var result = new Dictionary<string, (bool, string)>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result[reader.GetString(0)] = (reader.GetInt64(1) == 1, reader.GetString(2));
        return result;
    }

    private string ProjectFile() => Path.Combine(TestDir, "src", ProjectName, ProjectName + ".csproj");

    private string SchemaFile() => Path.Combine(TestDir, "src", ProjectName, "Schema.proto");

    private void CreateFixture()
    {
        CreateProject(ProjectName, new Dictionary<string, string>
        {
            ["Caller.cs"] = """
                            namespace Fix;

                            public static class Caller
                            {
                                public static int Run() => Gen.M();
                            }
                            """,
            ["Schema.proto"] = "// schema v1\n"
        });

        // The target writes Extra/Gen.cs into the intermediate directory from fixed lines and
        // the lines of Schema.proto, and adds it to Compile, as Grpc.Tools does.
        var csproj = ProjectFile();
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("</Project>", $"""
              <ItemGroup>
                <_FixGenLine Include="namespace Fix%3B" />
                <_FixGenLine Include="{GenLine}" />
              </ItemGroup>
              <Target Name="WriteFixGen" BeforeTargets="CoreCompile">
                <ReadLinesFromFile File="$(MSBuildProjectDirectory)/Schema.proto">
                  <Output TaskParameter="Lines" ItemName="_FixGenLine" />
                </ReadLinesFromFile>
                <WriteLinesToFile File="$(IntermediateOutputPath)Extra/Gen.cs" Lines="@(_FixGenLine)"
                                  Overwrite="true" WriteOnlyWhenDifferent="true" />
                <ItemGroup>
                  <Compile Include="$(IntermediateOutputPath)Extra/Gen.cs" />
                </ItemGroup>
              </Target>
            </Project>
            """, StringComparison.Ordinal));
        RestoreSolution();
    }
}
