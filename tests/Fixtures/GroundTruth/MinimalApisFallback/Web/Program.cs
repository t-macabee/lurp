using Endpoints;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
Facade.MapEndpoints(app);
app.Run();
