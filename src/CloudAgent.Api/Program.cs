using CloudAgent.Api;
using CloudAgent.Contracts;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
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
builder.Services.AddSingleton<SettingsStore>();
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

var app = builder.Build();
await Database.UpdateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UsePublicAddress(settings);
app.UseHeaders();
app.UseAuthentication();
app.UseMiddleware<AccessCheck>();
app.MapBrowser();
app.MapRunner();
app.MapController();
app.MapHealth();
app.MapLogin();
app.MapWebApp();
app.Run();
