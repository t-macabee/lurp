using System.Reflection;
using Endpoints;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddAuthorization();
var app = builder.Build();
app.UseRouting();

const string post = "/post/{slug?}";
const string stem = "/put";
const string tail = "/{id:int}";
var dynamicRoute = Environment.GetEnvironmentVariable("LURP_MINIMAL_API_ROUTE") ?? "/runtime";
var handlers = new Handlers();
Func<string> saved = Handlers.DelegateHandler;
Func<string> changing = Handlers.FirstChoice;
changing = Handlers.SecondChoice;
var group = app.MapGroup("/group").RequireAuthorization().AddEndpointFilter<GroupFilter>();
Holder.Group = app.MapGroup("/held");

app.MapGet("/get/{id:int}", (int id) => PhaseService.FromLambda(id)).AddEndpointFilter<AuditFilter>();
app.MapPost(post, Handlers.PostHandler);
app.MapPut($"{stem}{tail}", Handlers.PutHandler);
app.MapDelete(dynamicRoute, handlers.DeleteHandler);
app.MapPatch("/patch", LocalHandler);
app.MapMethods("/multi", [HttpMethods.Head, HttpMethods.Options], saved);
app.MapMethods("/lower", ["get"], StaticHandlers.LowerHandler);
app.MapGet("/changing", changing);
app.Map("/any", (Delegate)Handlers.AnyHandler);
app.MapFallback("/fallback/{*path:nonfile}", Handlers.FallbackHandler);
app.MapFallback(StaticHandlers.DefaultFallback);
app.MapGet("/anon", (Func<int>)delegate { return PhaseService.FromAnonymous(); });
app.MapGet("/nested", () => new[] { 1 }.Select(id => PhaseService.Nested(id)).ToArray());
app.MapGet("/raw", async context => await context.Response.WriteAsync(PhaseService.Raw()));
group.MapGet("/first", Handlers.GroupHandler);
group.MapGet("/", StaticHandlers.GroupRoot);
group.MapGroup("/nested").MapGet("/{id:int}", Handlers.NestedHandler);
EndpointExtensions.BuildGroup(app).MapGet("/leaf", Handlers.HelperHandler);
EndpointExtensions.Pick(app, false).MapGet("/picked", StaticHandlers.PickedHandler);
Holder.Group.MapGet("/x", StaticHandlers.HeldHandler);
app.MapUserEndpoints();
app.MapGroup("/v1").MapLibrary();
app.MapGroup("/v2/").MapLibrary();
LibraryEndpoints.MakeGroup(app, "/made").MapGet("/x", StaticHandlers.MadeHandler);
#pragma warning disable ASP0014
app.UseEndpoints(endpoints =>
{
    endpoints.MapGet("/legacy", StaticHandlers.LegacyHandler);
});
#pragma warning restore ASP0014
app.MapControllers();

if (args.Contains("--lurp-endpoints"))
{
    foreach (var endpoint in ((IEndpointRouteBuilder)app).DataSources
                 .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>())
    {
        var httpMethods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var methods = httpMethods is { Count: > 0 } ? string.Join(",", httpMethods) : "*";
        var method = endpoint.Metadata.GetMetadata<MethodInfo>()
            ?? endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo;
        var handler = method is null ? "-" : $"{method.DeclaringType?.FullName}.{method.Name}";
        Console.WriteLine($"{endpoint.RoutePattern.RawText}\t{methods}\t{handler}\t{endpoint.Order}");
    }

    return;
}

app.Run();

string LocalHandler() => PhaseService.FromLocal();

internal static class Holder
{
    internal static RouteGroupBuilder Group = null!;
}

internal sealed class AuditFilter : IEndpointFilter
{
    public AuditFilter(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
    }

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        => next(context);
}

internal sealed class GroupFilter : IEndpointFilter
{
    public GroupFilter(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
    }

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        => next(context);
}

[Route("mvc/[controller]")]
public class ProbeController : ControllerBase
{
    [HttpGet("{id:int}")]
    public int Read(int id) => id;
}

public abstract class BaseApiController : ControllerBase
{
    [HttpGet("ping")]
    public string Ping() => "pong";
}

[Route("mvc/derived")]
public class DerivedController : BaseApiController
{
    public DerivedController(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
    }
}
