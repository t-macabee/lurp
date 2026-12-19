using Lurp.Handlers;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class CapsuleOutputPathTests
{
    [Fact]
    public void CaseDistinctSymbolIdsHaveCaseDistinctPaths()
    {
        var upper = GetPath("M:Dto.Get|App");
        var lower = GetPath("M:Dto.get|App");

        Assert.False(string.Equals(upper, lower, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(upper, GetPath("M:Dto.Get|App"));
        Assert.Matches(@"\Acapsule-M_Dto\.Get_App-[0-9A-F]{16}\.json\z", Path.GetFileName(upper));

        static string GetPath(string symbolId)
        {
            var anchor = new CapsuleAnchor(symbolId, "Dto.Get", "Method", "")
            {
                SnapshotId = "snapshot",
                Scope = "scope",
                MaxHops = 3
            };
            var capsule = new ContextCapsule(anchor) { Budget = 8000 };
            return ContextHandler.GetCapsuleOutputPath(".", capsule, new ContextAssemblyOptions(ContextIntent.Inspect, null, 3));
        }
    }
}

public sealed class CapsuleOutputFileTests : IntegrationTestBase
{
    [Fact]
    public async Task ContextWritesSeparateFilesForDistinctCapsuleRequests()
    {
        const string source = """
                              namespace Demo;
                              public class Service
                              {
                                  public void Run() { }
                              }
                              """;
        var snapshot = await IndexFullAsync("App", new Dictionary<string, string> { ["Service.cs"] = source });

        var original = Write("--file=src/App/Service.cs", "--line=4");
        var originalJson = File.ReadAllText(original);
        const string symbol = "--symbol=Demo.Service.Run";
        Assert.Equal(original, Write(symbol, "--intent=INSPECT", "--content-budget=24000", "--max-hops=3"));

        var affectedProjectsPath = Write(symbol, "--affected-project=App", "--affected-project=Lib");
        var paths = new[]
        {
            original,
            Write(symbol, "--intent=diagnose"),
            Write(symbol, "--content-budget=4000"),
            Write(symbol, "--max-hops=1"),
            Write(symbol, "--scope=other"),
            affectedProjectsPath,
            Write(symbol, "--include-generated"),
            Write(symbol, "--completeness-detail")
        };
        Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(affectedProjectsPath, Write(symbol, "--affected-project=Lib", "--affected-project=App", "--affected-project=App"));

        WriteFile("App", "Service.cs", source.Replace("{ }", "{ System.Console.WriteLine(1); }"));
        var nextSnapshot = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot, nextSnapshot);
        var nextPath = Write(symbol, $"--snapshot={nextSnapshot}");
        Assert.DoesNotContain(nextPath, paths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(originalJson, File.ReadAllText(original));
        Assert.Equal(original, Write(symbol, $"--snapshot={snapshot}"));

        string Write(params string[] args)
        {
            var result = CapturingOutputSink.Capture(sink => ContextHandler.Run([
                "--mode=context", "--quiet", $"--output-dir={TestDir}", .. args
            ], sink));
            Assert.Null(result.Failure);
            var path = result.Stdout.Trim();
            Assert.True(File.Exists(path), path);
            return path;
        }
    }
}
