var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
var app = builder.Build();
app.MapPut("/x", (HttpRequest request) =>
{
    Console.WriteLine($"handler CL={request.ContentLength}");
    return Results.StatusCode(413);
});
await app.RunAsync();
