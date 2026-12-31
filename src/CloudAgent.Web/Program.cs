using CloudAgent.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddSingleton(new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddSingleton<AppVersion>();
builder.Services.AddSingleton<Api>();
builder.Services.AddSingleton<Wakeups>();

await builder.Build().RunAsync();
