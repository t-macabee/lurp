using System.Text.Json.Nodes;
using Lurp.PerfHarness;

namespace Lurp.Tests;

public sealed class PerfBaselineOperationNamesTests
{
    [Fact]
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
