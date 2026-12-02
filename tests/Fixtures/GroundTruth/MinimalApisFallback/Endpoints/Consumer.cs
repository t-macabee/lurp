using Microsoft.AspNetCore.Routing;

namespace Endpoints;

public static class Consumer
{
    public static RouteGroupBuilder MakeGroup(IEndpointRouteBuilder endpoints)
    {
        return Leaf.MakeGroup(endpoints);
    }
}
