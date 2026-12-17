namespace Lurp.Tests;

public sealed class SourceGeneratorSdkPinTests
{
    [Fact]
    public void FixtureTreeInheritsTheRepositoryGlobalJson()
    {
        using var tree = new SourceGeneratorTree();
        var expected = File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "global.json"));
        for (var directory = Path.GetDirectoryName(tree.SolutionPath); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            var path = Path.Combine(directory, "global.json");
            if (!File.Exists(path))
                continue;

            Assert.Equal(expected, File.ReadAllText(path));
            return;
        }

        Assert.Fail($"No global.json above fixture solution '{tree.SolutionPath}'.");
    }
}
