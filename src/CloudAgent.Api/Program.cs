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
builder.Services.AddSingleton<SessionStream>();
builder.Services.AddSingleton<SessionListStream>();
builder.Services.AddSingleton<RunnerStore>();
builder.Services.AddSingleton<ControllerStore>();
builder.Services.AddSingleton<SessionNews>();
builder.Services.AddHostedService(services => services.GetRequiredService<SessionNews>());
builder.Services.AddHttpClient<RunnerCaller>(http => http.Timeout = TimeSpan.FromSeconds(3)).RemoveAllLoggers();

var app = builder.Build();
await Database.UpdateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UseVersionHeader();
app.UseMiddleware<AccessCheck>();
app.MapBrowser();
app.MapRunner();
app.MapController();
app.MapHealth();
app.MapWebApp();
app.Run();
