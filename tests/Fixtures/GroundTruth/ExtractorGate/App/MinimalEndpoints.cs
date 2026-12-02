using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ExtractorGate.App;

public static class MinimalEndpoints
{
    public static void Map(WebApplication app)
    {
        var items = app.MapGroup("/items");
        items.MapGet("/{id}", (Calculator calculator, int id) => calculator.Add(id, 1))
            .AddEndpointFilter<ItemEndpointFilter>();
    }
}

internal sealed class ItemEndpointFilter : IEndpointFilter
{
    private readonly ILogger<ItemEndpointFilter> _logger;

    public ItemEndpointFilter(ILoggerFactory loggerFactory)
    {
        _logger = loggerFactory.CreateLogger<ItemEndpointFilter>();
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        using var scope = _logger.BeginScope("Items");
        return await next(context);
    }
}
