using System.Security.Cryptography;
using System.Text;
using CloudAgent.Contracts;
using CloudAgent.Runner;

var settings = RunnerSettings.TakeFromEnvironment();

var builder = WebApplication.CreateSlimBuilder(args);
// A line for every request would hide what matters: runners and Controller ask all the time.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(settings.Port));
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(28));
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<ApiClient>(http => ApiClient.Configure(http, settings)).RemoveAllLoggers();
builder.Services.AddSingleton<Workspace>();
builder.Services.AddSingleton<Worker>();
builder.Services.AddHostedService(services => services.GetRequiredService<Worker>());

var app = builder.Build();
var expected = Encoding.UTF8.GetBytes($"Bearer {settings.Key}");
app.Use((context, next) =>
{
    var shown = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
    if (CryptographicOperations.FixedTimeEquals(shown, expected))
        return next(context);
    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    return Task.CompletedTask;
});
app.MapPost(Routes.Look, (Worker worker) =>
{
    worker.Look();
    return Results.NoContent();
});
app.MapWorkspace();
await app.RunAsync();
return Environment.ExitCode;
