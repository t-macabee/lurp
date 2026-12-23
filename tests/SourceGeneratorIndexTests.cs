using Lurp.Parity.Shared;
using Lurp.Storage;
using Xunit.Abstractions;
using static Lurp.Tests.SourceGeneratorFixture;

namespace Lurp.Tests;

public sealed class SourceGeneratorIndexTests(ITestOutputHelper output)
{
    [SkippableFact]
    public void A7_IncrementalMatchesFullWhenCacheMoves()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "This case moves the cache with XDG_DATA_HOME.");
        using var tree = new SourceGeneratorTree();
        var before = tree.RunIndex("full");
        EditRegex(tree);
        var incremental = tree.RunIndex("incremental", before);
        var full = tree.RunIndex("full");

        RecordIncrementalLog(incremental);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(incremental.DbPath, incremental.Snapshot, full.DbPath, full.Snapshot);
        Assert.Contains("widened scope to ", incremental.Log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A8_ChangedBinderTreeIsReextractedWithoutAnOldEdgeSite()
    {
        using var tree = new SourceGeneratorTree();
        var before = tree.RunIndex("full");
        var oldOracle = await RunOracleAsync(tree.SolutionPath);

        // Remove binder sites. Mark its old binding counts so this test detects reuse even
        // when the checksum edit leaves the true counts unchanged.
        using (var connection = TestDatabase.Open(before.DbPath))
        using (var command = connection.CreateCommand())
        {
            command.Parameters.AddWithValue("@snapshot", before.Snapshot);
            command.CommandText = """
                DELETE FROM edge_sites WHERE document_path LIKE '%/BindingExtensions.g.cs'
                  AND edge_id IN (SELECT edge_id FROM edges WHERE snapshot_id = @snapshot);
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                UPDATE binding_incompleteness SET occurrence_count = occurrence_count + 100000
                WHERE snapshot_id = @snapshot AND document_path LIKE '%/BindingExtensions.g.cs';
                """;
            Assert.True(command.ExecuteNonQuery() > 0, "The baseline must contain binder binding rows.");
        }

        EditRegex(tree);
        var newOracle = await RunOracleAsync(tree.SolutionPath);
        var oldHash = Assert.Single(oldOracle, document => document.Id == Binder).Hash;
        var newHash = Assert.Single(newOracle, document => document.Id == Binder).Hash;
        Assert.NotEqual(oldHash, newHash);

        var incremental = tree.RunIndex("incremental", before, before.Cache);
        var full = tree.RunIndex("full");
        RecordIncrementalLog(incremental);

        var actual = BinderBindings(incremental);
        var expected = BinderBindings(full);
        Assert.NotEmpty(expected);
        Assert.All(actual, row => Assert.True(row.Count < 100000,
            $"Incremental extraction kept the old binder row: {row}"));
        Assert.Equal(expected, actual);
        using var store = incremental.OpenStore();
        Assert.Equal($"{Binder}:{newHash}", store.GetDocumentVersionIdsByPath(incremental.Snapshot)[Binder]);
        Assert.Contains("widened scope to ", incremental.Log, StringComparison.Ordinal);

        static BindingIncompletenessRecord[] BinderBindings(GeneratorIndex index)
        {
            using var store = index.OpenStore();
            return store.GetBindingIncompleteness(index.Snapshot, "Web")
                .Where(row => row.DocumentPath?.EndsWith("/BindingExtensions.g.cs", StringComparison.Ordinal) == true)
                .OrderBy(row => row.DocumentPath, StringComparer.Ordinal)
                .ThenBy(row => row.Reason, StringComparer.Ordinal)
                .ToArray();
        }
    }

    [Fact]
    public void A9_AdditionalFileChangeRequiresFullRebuild()
    {
        using var tree = new SourceGeneratorTree();
        var before = tree.RunIndex("full");
        tree.Replace("Web/GeneratorInput.txt", "original", "edited");
        var rebuilt = tree.RunIndex("incremental", before);
        output.WriteLine(rebuilt.Log);
        Assert.NotEqual(before.Snapshot, rebuilt.Snapshot);
        Assert.Contains("Full rebuild required: Configuration inputs changed.", rebuilt.Log, StringComparison.Ordinal);
        Assert.Contains("Total time (full", rebuilt.Log, StringComparison.Ordinal);

        var full = tree.RunIndex("full");
        SnapshotAssertions.CompareSnapshotsAreEquivalent(rebuilt.DbPath, rebuilt.Snapshot, full.DbPath, full.Snapshot);
    }

    [Fact]
    public async Task A11_ReferencedPropertyChangeRegeneratesJsonDocumentsInWeb()
    {
        using var tree = new SourceGeneratorTree();
        var before = tree.RunIndex("full");
        var original = await RunOracleAsync(tree.SolutionPath);
        tree.Replace("Lib/SharedPayload.cs", "public sealed record SharedPayload(string Value);",
            "public sealed record SharedPayload(string Value) { public string Extra { get; init; } = string.Empty; }");
        var edited = await RunOracleAsync(tree.SolutionPath);
        var changed = edited.Except(original).Where(document =>
            document.Id.Contains("/PayloadJson.", StringComparison.Ordinal)).ToArray();
        Assert.Contains(changed, document => document.Id == JsonSharedPayload);

        var incremental = tree.RunIndex("incremental", before);
        RecordIncrementalLog(incremental);
        using var store = incremental.OpenStore();
        var oldVersions = store.GetDocumentVersionIdsByPath(before.Snapshot);
        var newVersions = store.GetDocumentVersionIdsByPath(incremental.Snapshot);
        Assert.All(changed, document =>
        {
            Assert.True(newVersions.ContainsKey(document.Id), $"Incremental snapshot omitted {document.Id}.");
            Assert.NotEqual(oldVersions[document.Id], newVersions[document.Id]);
            Assert.Equal($"{document.Id}:{document.Hash}", newVersions[document.Id]);
        });

        var full = tree.RunIndex("full");
        SnapshotAssertions.CompareSnapshotsAreEquivalent(incremental.DbPath, incremental.Snapshot, full.DbPath, full.Snapshot);
    }

    [SkippableFact]
    public void FileLocalDocumentWithAssemblySeparatorFailsFullAndIncrementalIndex()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows file names cannot contain '|'.");
        using var tree = new SourceGeneratorTree();
        var before = tree.RunIndex("full");
        Assert.Equal(0, before.ExitCode);

        const string document = "Web/Invalid|Helper.cs";
        File.WriteAllText(Path.Combine(tree.Root, document), "file class InvalidHelper { }");

        var full = tree.RunIndex("full");
        AssertFailure(full);

        var incremental = tree.RunIndex("incremental", before, before.Cache);
        AssertFailure(incremental);
        Assert.Contains("Extracting replacement facts for affected projects", incremental.Log, StringComparison.Ordinal);
        using var store = before.OpenStore();
        Assert.Equal(before.Snapshot, store.GetLatestSnapshotId());

        static void AssertFailure(GeneratorIndex result)
        {
            Assert.True(result.ExitCode != 0, result.Log);
            Assert.Contains("File-local symbol document 'Web/Invalid|Helper.cs'", result.Log, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A13a_PhysicalFileCannotClaimAGeneratedDocumentId()
    {
        using var tree = new SourceGeneratorTree();
        var path = Path.Combine(tree.Root, WebRegex);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "internal class PhysicalCollision { }");

        var result = tree.RunIndex("full");
        Assert.True(result.ExitCode != 0, $"Index accepted both documents at {WebRegex}.\n{result.Log}");
        Assert.Contains(result.Log.Split('\n'), line =>
            line.Contains("collision", StringComparison.OrdinalIgnoreCase)
            && line.Contains(WebRegex, StringComparison.Ordinal)
            && line.Contains("generator", StringComparison.OrdinalIgnoreCase)
            && (line.Contains("source", StringComparison.OrdinalIgnoreCase)
                || line.Contains("ordinary", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task A13b_RootLevelWebProjectsHaveDifferentGeneratedIds()
    {
        using var tree = new SourceGeneratorTree(SharedDirectoryCorpus);
        string[] expected =
        [
            "~generated/First/Microsoft.AspNetCore.App.SourceGenerators/Microsoft.AspNetCore.SourceGenerators.PublicProgramSourceGenerator/PublicTopLevelProgram.Generated.g.cs",
            "~generated/Second/Microsoft.AspNetCore.App.SourceGenerators/Microsoft.AspNetCore.SourceGenerators.PublicProgramSourceGenerator/PublicTopLevelProgram.Generated.g.cs"
        ];
        await RunOracleAsync(tree.SolutionPath, expected);
        var index = tree.RunIndex("full");
        using var store = index.OpenStore();
        var programIds = store.GetDocumentVersionIdsByPath(index.Snapshot).Keys
            .Where(id => id.EndsWith("/PublicTopLevelProgram.Generated.g.cs", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected, programIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A14_NewSnapshotReportsGeneratedCompleteness(bool incremental)
    {
        using var tree = new SourceGeneratorTree();
        var index = tree.RunIndex("full");
        if (incremental)
        {
            EditRegex(tree);
            var edited = tree.RunIndex("incremental", index);
            RecordIncrementalLog(edited);
            Assert.NotEqual(index.Snapshot, edited.Snapshot);
            index = edited;
        }

        using var status = index.Json("status", "--detail=completeness");
        Assert.True(status.RootElement.GetProperty("manifest").GetProperty("completeness")
            .GetProperty("generated_trees_included").GetBoolean());
    }

    [SkippableFact]
    public void SanitizeArtifactPathsReplacesPipeInEvidenceFile()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows file names cannot contain '|'.");
        var root = Path.Combine(Path.GetTempPath(), $"lurp-artifact-sanitize-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "Web"));
        try
        {
            var raw = Path.Combine(root, "Web", "Invalid|Helper.cs");
            File.WriteAllText(raw, "file class InvalidHelper { }");

            SourceGeneratorTree.SanitizeArtifactPaths(root);

            Assert.False(File.Exists(raw));
            Assert.True(File.Exists(Path.Combine(root, "Web", "Invalid_Helper.cs")));
        }
        finally
        {
            TestDatabase.DeleteDirectory(root);
        }
    }

    private static void EditRegex(SourceGeneratorTree tree) =>
        tree.Replace("Web/GeneratedInputs.cs", "GeneratedRegex(\"a+\")", "GeneratedRegex(\"z{2,4}\")");

    private void RecordIncrementalLog(GeneratorIndex index)
    {
        _ = index.Snapshot;
        output.WriteLine(index.Log);
        Assert.Contains("Total time (incremental):", index.Log, StringComparison.Ordinal);
    }
}
