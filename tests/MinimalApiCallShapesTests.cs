using System.Xml.Linq;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class MinimalApiCallShapesTests
{
    [Fact]
    public void A13_CallShapesIncludesTheMinimalApiRoute()
    {
        using var tree = new SourceGeneratorTree("CallShapes");
        // Index from the parent directory to keep CallShapes/ in the site path.
        var solution = XDocument.Load(tree.SolutionPath);
        foreach (var project in solution.Descendants("Project"))
        {
            var path = project.Attribute("Path")!;
            path.Value = "CallShapes/" + path.Value;
        }

        var solutionPath = Path.Combine(Path.GetDirectoryName(tree.Root)!, "CallShapes.slnx");
        solution.Save(solutionPath);
        var output = tree.NewCache();
        var (exitCode, stdout, stderr) = SourceGeneratorTree.Command("index", output, tree.NewCache(),
            $"--solution={solutionPath}", "--strategy=full", "--skip-analyzers");
        Assert.True(exitCode == 0, stdout + stderr);

        using var store = new SqliteIndexStore(Path.Combine(output, "index.db"));
        store.Open();
        var snapshot = Assert.IsType<SnapshotRow>(store.LoadLatestSnapshot()).SnapshotId;
        var edge = MinimalApiRouteTests.RequireRoute(store.GetEdges(snapshot).Where(edge => edge.Kind == "RoutesTo"),
            "route://GET /shape",
            "M:CallShapes.Core.CoreApi.MinimalApiTarget|CallShapes.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");

        var sites = store.GetEdgeSites(snapshot, [(edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)]);
        var site = Assert.Single(Assert.Single(sites).Value);
        Assert.Equal("CallShapes/App/Program.cs", site.DocumentPath);
        Assert.Equal(12, site.StartLine + 1);
    }
}
