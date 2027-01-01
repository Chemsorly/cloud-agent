using CloudAgent.Controller;
using CloudAgent.Controller.Kubernetes;
using k8s;

var builder = Host.CreateApplicationBuilder(args);
var settings = ControllerSettings.From(builder.Configuration);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<IKubernetes>(_ => new Kubernetes(KubernetesClientConfiguration.InClusterConfig()));
builder.Services.AddSingleton<ICluster, KubernetesCluster>();
builder.Services.AddHttpClient<ApiClient>(http => ApiClient.Configure(http, settings.ApiUrl, settings.ControllerKey))
    .RemoveAllLoggers();
builder.Services.AddSingleton(services => new Reconciler(
    services.GetRequiredService<ICluster>(), services.GetRequiredService<ApiClient>(), settings.Limit,
    services.GetRequiredService<ILogger<Reconciler>>()));
builder.Services.AddHostedService<ActiveController>();

await builder.Build().RunAsync();
