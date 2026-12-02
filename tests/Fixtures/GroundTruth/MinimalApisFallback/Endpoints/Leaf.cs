using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Endpoints;

public static class Leaf
{
    public static RouteGroupBuilder MakeGroup(IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapGroup("/before");
    }
}
