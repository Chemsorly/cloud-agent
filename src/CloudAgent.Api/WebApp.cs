using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.StaticAssets;

namespace CloudAgent.Api;

/// <summary>Serves the web app, which is built together with the API.</summary>
internal static partial class WebApp
{
    private static readonly string Version =
        typeof(WebApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public static void UseVersionHeader(this WebApplication app) => app.Use((context, next) =>
    {
        context.Response.Headers[Routes.VersionHeader] = Version;
        return next(context);
    });

    /// <summary>
    /// Files have a hash of their content in their name and may be kept forever. Only the page itself is asked for every time, so
    /// a new version arrives with the next reload.
    /// </summary>
    public static void MapWebApp(this WebApplication app)
    {
        var anyone = new CallerMetadata(Caller.Anyone);
        app.MapStaticAssets().Add(endpoint => endpoint.Metadata.Add(anyone));

        var page = new Lazy<string>(() => ReadPage(app));
        app.MapFallback((HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Content(page.Value, "text/html; charset=utf-8");
        }).WithMetadata(anyone, new HttpMethodMetadata([HttpMethods.Get, HttpMethods.Head]));
    }

    /// <summary>The page with the hashed names. The build does this too, but not for a web app that is part of an API.</summary>
    private static string ReadPage(WebApplication app)
    {
        var names = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<StaticAssetDescriptor>()).OfType<StaticAssetDescriptor>()
            .Select(file => (file.Route, Name: file.Properties.FirstOrDefault(p => p.Name == "label")?.Value))
            .Where(file => file.Name is not null)
            .DistinctBy(file => file.Name)
            .ToDictionary(file => file.Name!, file => file.Route);

        using var reader = new StreamReader(app.Environment.WebRootFileProvider.GetFileInfo("index.html").CreateReadStream());
        var html = Address().Replace(reader.ReadToEnd(), match =>
            names.TryGetValue(match.Groups["name"].Value, out var hashed) ? $"{match.Groups["attribute"]}=\"{hashed}\"" : match.Value);
        // For the scripts that are loaded by other scripts.
        var imports = names.Where(n => n.Key.EndsWith(".js")).ToDictionary(n => $"./{n.Key}", n => $"./{n.Value}");
        return html.Replace("<script type=\"importmap\"></script>",
            $"<script type=\"importmap\">{JsonSerializer.Serialize(new { imports })}</script>");
    }

    [GeneratedRegex("(?<attribute>src|href)=\"(?<name>[^\"]+)\"")]
    private static partial Regex Address();
}
