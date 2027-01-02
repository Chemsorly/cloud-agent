using CloudAgent.Api;
using CloudAgent.Contracts;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

var builder = WebApplication.CreateBuilder(args);
// A line for every request would hide what matters: runners and Controller ask all the time.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
var settings = ApiSettings.From(builder.Configuration);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenAnyIP(settings.PublicPort);
    kestrel.ListenAnyIP(settings.InternalPort);
});
builder.Services.ConfigureHttpJsonOptions(json => ContractJson.Configure(json.SerializerOptions));
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(settings.Postgres));
builder.Services.AddSingleton<SessionKeys>();
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<StorageStore>();
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<AgentLogins>();
builder.Services.AddSingleton<FileStore>();
builder.Services.AddSingleton<SessionStream>();
builder.Services.AddSingleton<SessionListStream>();
builder.Services.AddSingleton<RunnerStore>();
builder.Services.AddSingleton<ControllerStore>();
builder.Services.AddSingleton<SessionNews>();
builder.Services.AddHostedService(services => services.GetRequiredService<SessionNews>());
builder.Services.AddLogin(settings.Login);
// It warns about a key ring that nobody uses, see Protection.
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);
builder.Services.AddHttpClient<RunnerCaller>(http => http.Timeout = TimeSpan.FromSeconds(3)).RemoveAllLoggers();
builder.Services.AddHttpClient<WorkspaceCaller>(http => http.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) }).RemoveAllLoggers();

if (!string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("cloud-agent"))
        .WithMetrics(metrics => metrics.AddMeter(Metrics.Name).AddOtlpExporter());

var app = builder.Build();
await Database.UpdateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UsePublicAddress(settings);
app.UseHeaders(settings.Login);
app.UseLogin();
app.UseMiddleware<AccessCheck>();
// After the check, so calls to the internal port don't count as tries.
app.UseRateLimiter();
app.MapBrowser();
app.MapRunner();
app.MapController();
app.MapHealth();
app.MapStatus(settings);
app.MapLogin(settings.Login);
app.MapWebApp();
// Not Run(): after the "await" above, that would block a thread of the pool for good.
await app.RunAsync();
