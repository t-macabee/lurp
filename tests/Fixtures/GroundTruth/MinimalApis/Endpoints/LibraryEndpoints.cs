using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Endpoints;

public static class LibraryEndpoints
{
    public static IEndpointRouteBuilder MapLibrary(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/books/{id:int}", LibraryHandlers.GetBook);
        var admin = endpoints.MapGroup("/admin");
        admin.MapDelete("/books/{id:int}", LibraryHandlers.DeleteBook);
        return endpoints;
    }

    public static RouteGroupBuilder MakeGroup(IEndpointRouteBuilder endpoints, string name)
    {
        return endpoints.MapGroup(name);
    }
}

public static class LibraryHandlers
{
    public static int GetBook(int id) => id;
    public static int DeleteBook(int id) => id;
}
