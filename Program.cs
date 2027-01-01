var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
var app = builder.Build();
app.MapPut("/x", (HttpRequest request) => Results.StatusCode(413));
await app.RunAsync();
