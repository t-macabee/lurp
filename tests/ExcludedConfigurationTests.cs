using Lurp.Parity.Shared;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class ExcludedConfigurationTests : IntegrationTestBase
{
    [Fact]
    public async Task ExcludedCompileItems_AddChangeRemove_ConvergeWithFullIndex()
    {
        CreateProject("P", new Dictionary<string, string> { ["X.cs"] = "public class X { public int M() => 0; }" });
        var projectDir = Path.Combine(TestDir, "src", "P");
        var objDir = Path.Combine(projectDir, "obj");
        Directory.CreateDirectory(objDir);
        var projectPath = Path.Combine(projectDir, "P.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            "<ItemGroup><Compile Include=\"obj/Gen*.cs\" /></ItemGroup></Project>", StringComparison.Ordinal));
        RestoreSolution();
        await RunFullIndexAsync(DbPath);
        var generated = Path.Combine(objDir, "Gen.cs");
        for (var step = 0; step < 3; step++)
        {
            if (step == 2) TestFiles.DeleteFile(generated);
            else File.WriteAllText(generated, $"public class Generated{step} {{ }}");
            WriteFile("P", "X.cs", $"public class X {{ public int M() => {step + 1}; }}");
            var (id, output) = await RunIndexAsync("incremental");
            Assert.Contains("Full rebuild required", output);
            var fullDb = Path.Combine(TestDir, $"excluded-full-{step}.db");
            var fullId = await RunFullIndexAsync(fullDb);
            Assert.Equal(fullId, id);
            var differences = SnapshotComparison.Compare(DbPath, id, fullDb, fullId);
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
            using var store = OpenStore(DbPath);
            var rows = store.GetBindingIncompleteness(id).Where(x => x.Reason == BindingIncompletenessReason.ExcludedDocument && x.DocumentPath!.EndsWith("obj/Gen.cs", StringComparison.Ordinal)).ToList();
            if (step == 2) Assert.Empty(rows); else Assert.Single(rows);
            var symbols = store.LoadExcludedSymbolsByProject(id).Values.SelectMany(x => x).ToList();
            if (step == 2) Assert.DoesNotContain(symbols, x => x.Contains("Generated", StringComparison.Ordinal));
            else Assert.Contains(symbols, x => x.Contains($"Generated{step}", StringComparison.Ordinal));
        }
    }
}
