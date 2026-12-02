internal static class EndpointExtensions
{
    internal static RouteGroupBuilder BuildGroup(IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapGroup("/helper");
    }

    internal static RouteGroupBuilder Pick(IEndpointRouteBuilder endpoints, bool useFirst)
    {
        if (useFirst)
        {
            return endpoints.MapGroup("/a");
        }

        return endpoints.MapGroup("/b");
    }

    internal static void MapUserEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/extension", Handlers.ExtensionHandler);
    }
}

internal class Handlers
{
    internal static string PostHandler(string? slug) => slug ?? "post";
    internal static int PutHandler(int id) => id;
    internal string DeleteHandler() => "delete";
    internal static string DelegateHandler() => "multi";
    internal static string FirstChoice() => "first";
    internal static string SecondChoice() => "second";
    internal static string AnyHandler() => "any";
    internal static string FallbackHandler(string path) => path;
    internal static string GroupHandler() => "group";
    internal static int NestedHandler(int id) => id;
    internal static string HelperHandler() => "helper";
    internal static string ExtensionHandler() => "extension";
}

internal class StaticHandlers
{
    internal StaticHandlers(int value)
    {
    }

    internal static string LowerHandler() => "lower";
    internal static string DefaultFallback() => "fallback";
    internal static string GroupRoot() => "root";
    internal static string PickedHandler() => "picked";
    internal static string HeldHandler() => "held";
    internal static string MadeHandler() => "made";
    internal static string LegacyHandler() => "legacy";
}

internal static class PhaseService
{
    internal static int FromLambda(int id) => id;
    internal static int FromAnonymous() => 1;
    internal static string FromLocal() => "local";
    internal static int Nested(int id) => id;
    internal static string Raw() => "raw";
}
