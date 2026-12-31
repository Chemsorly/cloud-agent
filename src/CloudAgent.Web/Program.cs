using CloudAgent.Web;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.Services.AddSingleton(new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddSingleton<AppVersion>();
builder.Services.AddSingleton<SignIn>();
builder.Services.AddSingleton<Api>();
builder.Services.AddSingleton<Wakeups>();
builder.Services.AddSingleton<UnsentTexts>();
builder.Services.AddSingleton<SessionListFeed>();

await builder.Build().RunAsync();
