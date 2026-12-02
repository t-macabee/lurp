using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Endpoints;

public static class Facade
{
    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        Leaf.MakeGroup(endpoints).MapGet("/item", ReadItem);
    }

    private static string ReadItem() => "item";
}
