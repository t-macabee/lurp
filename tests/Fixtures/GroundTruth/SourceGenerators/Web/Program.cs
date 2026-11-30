var builder = WebApplication.CreateBuilder(args);
using var app = builder.Build();
GeneratedInputs.RegexCaller("sample");
GeneratedInputs.LogCaller(app.Logger);
GeneratedInputs.JsonCaller();
GeneratedInputs.BindCaller(app.Configuration);
GeneratedInputs.ValidateCaller();
