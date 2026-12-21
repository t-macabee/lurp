using System.Reflection;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class CursorFingerprintTests
{
    private static readonly string[] QueryRelations = ["Calls", "Reads"];
    private static readonly string[] QueryProjects = ["A", "B"];
    private static readonly string[] QueryDefaultRelations = ["Calls"];
    private static readonly string[] QueryGroupBy = ["project", "dispatch_route"];

    [Fact]
    public void ComputeFingerprint_JoinsPartsWithU0001_ForEveryCursor()
    {
        Assert.Equal("workspace-annotations-v57\u0001S\u0001\u0001note", AnnotationCursor.ComputeFingerprint("S", null, "note"));
        Assert.Equal("P\u0001\u0001Method\u0001True\u0001False\u0001True",
            DeadCandidateCursor.ComputeFingerprint("P", null, "Method", true, false, true));
        Assert.Equal("P\u0001\u0001Method\u0001True\u0001False\u0001True\u0001proved_dead",
            DeadCandidateCursor.ComputeFingerprint("P", null, "Method", true, false, true, "proved_dead"));
        Assert.Equal("\u0001a.cs\u0001Warning\u0001True\u0001False\u0001CS0219",
            DiagnosticsCursor.ComputeFingerprint(null, "a.cs", "Warning", true, false, "CS0219"));
        Assert.Equal("span\u0001a.cs\u0001True", OutlineCursor.ComputeFingerprint("a.cs", true));
        Assert.Equal("weighted\u0001Foo\u0001\u0001False", SearchCursor.ComputeFingerprint("Foo", null, false));
        Assert.Equal("x\u0001True\u0001False", TextSearchCursor.ComputeFingerprint("x", true, false));
        Assert.Equal("a\u0001\u0001b", SequenceCursor.ComputeFingerprint("a", null, "b"));
    }

    [Fact]
    public void QueryFingerprints_CarryTheQueryMarker()
    {
        var method = typeof(QueryRequest).GetMethod("ComputeFingerprint",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var filtered = (string)method!.Invoke(null,
        [
            "M:App.Target.Hit", "incoming", QueryRelations,
            true, false, QueryProjects, false, "Run", null, Array.Empty<string>(), false, null
        ])!;
        Assert.Equal("query-v1\u0001M:App.Target.Hit\u0001incoming\u0001Calls,Reads\u0001direct\u0001A,B\u0001False\u0001Run\u0001\u0001\u0001False\u0001",
            filtered);

        var defaults = (string)method!.Invoke(null,
        [
            "M:App.Target.Hit", "both", QueryDefaultRelations,
            true, true, null, false, null, null, Array.Empty<string>(), true, null
        ])!;
        Assert.Equal("query-v1\u0001M:App.Target.Hit\u0001both\u0001Calls\u0001direct,polymorphic\u0001\u0001False\u0001\u0001\u0001\u0001True\u0001",
            defaults);

        var grouped = (string)method!.Invoke(null,
        [
            "M:App.Target.Hit", "incoming", QueryRelations,
            true, false, QueryProjects, false, "Run", null, QueryGroupBy, false, null
        ])!;
        Assert.Equal("query-v1\u0001M:App.Target.Hit\u0001incoming\u0001Calls,Reads\u0001direct\u0001A,B\u0001False\u0001Run\u0001\u0001project,dispatch_route\u0001False\u0001",
            grouped);

        var evidence = (string)method!.Invoke(null,
        [
            "M:App.Target.Hit", "incoming", QueryRelations,
            true, false, QueryProjects, false, "Run", "Mapping", Array.Empty<string>(), false, null
        ])!;
        Assert.Equal("query-v1\u0001M:App.Target.Hit\u0001incoming\u0001Calls,Reads\u0001direct\u0001A,B\u0001False\u0001Run\u0001Mapping\u0001\u0001False\u0001",
            evidence);

        var scoped = (string)method!.Invoke(null,
        [
            "M:App.Target.Hit", "incoming", QueryRelations,
            true, false, QueryProjects, false, "Run", null, Array.Empty<string>(), false, "src/App"
        ])!;
        Assert.Equal("query-v1\u0001M:App.Target.Hit\u0001incoming\u0001Calls,Reads\u0001direct\u0001A,B\u0001False\u0001Run\u0001\u0001\u0001False\u0001src/App",
            scoped);
    }

    [Fact]
    public void ImpactAndContextFingerprints_CarryTheSequenceResetMarker()
    {
        // 4.2.0 changed both sequences, so the marker makes a 4.1.0 cursor bind to nothing.
        Assert.Equal("impact-v2\u0001M:App.Target.Hit\u0001Upstream\u00013\u0001\u0001\u0001symbols",
            ImpactRequest.ComputeFingerprint("M:App.Target.Hit", ImpactDirection.Upstream, 3, null, null));
        Assert.Equal("impact-v2\u0001M:App.Target.Hit\u0001Upstream\u00013\u0001\u0001\u0001symbols",
            ImpactRequest.ComputeFingerprint("M:App.Target.Hit", ImpactDirection.Upstream, 3, null, null, true));
        Assert.Equal("impact-v2\u0001M:App.Target.Hit\u0001Upstream\u00013\u0001\u0001\u0001symbols\u0001False",
            ImpactRequest.ComputeFingerprint("M:App.Target.Hit", ImpactDirection.Upstream, 3, null, null, false));
    }
}
