using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class QueryDefaultRelationTests
{
    [Fact]
    public void DefaultQueryRelationsOmitOnlyTheDispatchMarker()
    {
        var (request, error) = QueryRequest.Parse(
            "Some.Symbol", null, null, "both", null, null, null, false, null, null,
            null, null, null, null, null, false);

        Assert.Null(error);
        Assert.DoesNotContain(nameof(EdgeKind.StaticallyCalls), request!.Relations);
        Assert.Contains(nameof(EdgeKind.Calls), request.Relations);
        Assert.Equal(
            ImpactReachability.DefaultTraversalKinds.Where(static name => name != nameof(EdgeKind.StaticallyCalls))
                .Order(StringComparer.Ordinal),
            request.Relations);
    }

    [Fact]
    public void ExplicitRelationsStillAcceptTheDispatchMarker()
    {
        var (request, error) = QueryRequest.Parse(
            "Some.Symbol", null, null, "both", "Calls,StaticallyCalls", null, null, false, null, null,
            null, null, null, null, null, false);

        Assert.Null(error);
        Assert.Contains(nameof(EdgeKind.StaticallyCalls), request!.Relations);
    }

    [Fact]
    public void ImpactAndContextDefaultsKeepTheDispatchMarker()
    {
        Assert.Contains(nameof(EdgeKind.StaticallyCalls), ImpactReachability.DefaultTraversalKinds);
    }
}
