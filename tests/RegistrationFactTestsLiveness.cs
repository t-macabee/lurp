using Lurp.Storage;

namespace Lurp.Tests;

public sealed class RegistrationFactTestsLiveness : IntegrationTestBase
{
    [Fact]
    public async Task SelfRegistrationDoesNotActivate()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Types.cs"] = """
                namespace App;
                internal class Local { public Local() { } }
                internal class Active { public Active() { } }
                internal class Weak { public Weak() { } }
                internal class Setup { }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, "global::App." + name);
        EdgeRecord Edge(string source, string target, string provenance) => new()
        {
            SourceSymbolId = Id(source), TargetSymbolId = Id(target), Kind = "Registers",
            Provenance = provenance, ExtractorVersion = "fixture"
        };
        store.SaveEdges(snapshot,
        [
            Edge("Local", "Local", "framework_derived"),
            Edge("Setup", "Active", "framework_derived"),
            Edge("Setup", "Weak", "runtime_unknown")
        ]);
        var candidates = store.GetDeadCandidatesPage(snapshot, null, null, null, true, false, false, 200, null)
            .Candidates.ToDictionary(row => row.SymbolId.Split('|')[0], row => row.Reason);
        Assert.DoesNotContain("T:App.Active", candidates.Keys);
        Assert.Equal(DeadCandidateReason.FrameworkConvention, candidates["M:App.Active.#ctor"]);
        Assert.Equal("runtime_unknown", candidates["T:App.Weak"]);
        Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, candidates["T:App.Local"]);
        Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, candidates["M:App.Local.#ctor"]);
    }
}
