using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>Keeps its name, so that other sites, such as a start page with links to all apps, can show it.</summary>
    private const string Icon = "favicon.svg";

    /// <summary>The address the browser sees, for the way back from the login.</summary>
    public static void UsePublicAddress(this WebApplication app, ApiSettings settings)
    {
        if (settings.PublicAddress is not { } address)
            return;
        // Without the port when it is the usual one: login servers compare the address letter by letter.
        var host = new HostString(address.Authority);
        app.Use((context, next) =>
        {
            context.Request.Scheme = address.Scheme;
            context.Request.Host = host;
            return next(context);
        });
    }

    /// <summary>
    /// For all answers. Whatever an agent has written: opened as a page of its own, it can't load or run anything here.
    /// </summary>
    public static void UseHeaders(this WebApplication app, LoginSettings login) => app.Use((context, next) =>
    {
        var headers = context.Response.Headers;
        headers[Routes.VersionHeader] = Version;
        headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; sandbox";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = context.Request.Path == $"/{Icon}" ? "cross-origin" : "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            headers.CacheControl = "no-store";
            if (login.IsLocal)
                headers[Routes.LocalLoginHeader] = "true";
        }
        if (context.Request.IsHttps)
            headers.StrictTransportSecurity = "max-age=31536000";
        return next(context);
    });

    /// <summary>
    /// Files have a hash of their content in their name and may be kept forever. Only the page itself and the icon are asked for
    /// every time, so a new version arrives with the next reload.
    /// </summary>
    public static void MapWebApp(this WebApplication app)
    {
        var anyone = new CallerMetadata(Caller.Anyone);
        app.MapStaticAssets().Add(endpoint => endpoint.Metadata.Add(anyone));

        var page = new Lazy<Page>(() => ReadPage(app));
        app.MapFallback((HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.ContentSecurityPolicy = page.Value.Policy;
            return Results.Content(page.Value.Html, "text/html; charset=utf-8");
        }).WithMetadata(anyone, new HttpMethodMetadata([HttpMethods.Get, HttpMethods.Head]));
    }

    /// <summary>The page with the hashed names. The build does this too, but not for a web app that is part of an API.</summary>
    private static Page ReadPage(WebApplication app)
    {
        var names = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<StaticAssetDescriptor>()).OfType<StaticAssetDescriptor>()
            .Select(file => (file.Route, Name: file.Properties.FirstOrDefault(p => p.Name == "label")?.Value))
            .Where(file => file.Name is not (null or Icon))
            .DistinctBy(file => file.Name)
            .ToDictionary(file => file.Name!, file => file.Route);

        using var reader = new StreamReader(app.Environment.WebRootFileProvider.GetFileInfo("index.html").CreateReadStream());
        var html = Address().Replace(reader.ReadToEnd(), match =>
            names.TryGetValue(match.Groups["name"].Value, out var hashed) ? $"{match.Groups["attribute"]}=\"{hashed}\"" : match.Value);
        // For the scripts that are loaded by other scripts.
        var imports = names.Where(n => n.Key.EndsWith(".js")).ToDictionary(n => $"./{n.Key}", n => $"./{n.Value}");
        var map = JsonSerializer.Serialize(new { imports });
        return new Page(
            html.Replace("<script type=\"importmap\"></script>", $"<script type=\"importmap\">{map}</script>"),
            // The map can only be written into the page, so its hash allows exactly this one.
            $"default-src 'none'; script-src 'self' 'wasm-unsafe-eval' 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(map)))}'; "
            + "style-src 'self'; font-src 'self'; img-src 'self' blob: data:; connect-src 'self'; manifest-src 'self'; "
            + "base-uri 'self'; form-action 'self'; frame-ancestors 'none'");
    }

    private sealed record Page(string Html, string Policy);

    [GeneratedRegex("(?<attribute>src|href)=\"(?<name>[^\"]+)\"")]
    private static partial Regex Address();
}
