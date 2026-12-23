using System.Text.Json.Nodes;
using Lurp.PerfHarness;

namespace Lurp.Tests;

public sealed class PerfBaselineOperationNamesTests
{
    [Fact]
    public void EvaluatorRequiredOperationsUseOperationNames()
    {
        var namesField = typeof(OperationNames).GetField("RequiredOperations",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Assert.NotNull(namesField);
        var evaluatorField = typeof(BaselineEvaluator).GetField("RequiredOperations",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(evaluatorField);
        var namesRequired = Assert.IsType<string[]>(namesField.GetValue(null));
        Assert.Same(namesRequired, evaluatorField.GetValue(null));
        Assert.All(namesRequired, name => Assert.Contains(name, OperationNames.All()));
    }

    [Fact(Skip = "Pending real-parity.yml measure_only baseline refresh")]
    public void BaselineOperationNamesMatchHarness()
    {
        var root = TestRepoRoot.Find();
        var expected = OperationNames.All();
        var baselineFiles = Directory.GetFiles(Path.Combine(root, "perf", "baselines"), "*.json")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(baselineFiles);
        foreach (var path in baselineFiles)
        {
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var actual = json["operations"]!.AsArray()
                .Select(operation => (string)operation!["name"]!)
                .ToList();
            Assert.True(expected.SequenceEqual(actual),
                $"{Path.GetRelativePath(root, path)} operation names differ from the harness: " +
                $"missing=[{string.Join(", ", expected.Except(actual))}], " +
                $"unexpected=[{string.Join(", ", actual.Except(expected))}]");
        }
    }
}
