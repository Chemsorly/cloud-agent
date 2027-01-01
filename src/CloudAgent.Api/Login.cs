using System.Globalization;
using System.Security.Claims;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CloudAgent.Api;

internal sealed class LoginSettings
{
    /// <summary>For example <c>https://login.example.com/realms/home</c>.</summary>
    public string Authority { get; init; } = "";

    public string ClientId { get; init; } = "cloud-agent";
    public string ClientSecret { get; init; } = "";

    /// <summary>Whoever is in it may use everything. There are no roles.</summary>
    public string Group { get; init; } = "";

    /// <summary>The claim of the ID token with the groups.</summary>
    public string GroupClaim { get; init; } = "groups";

    /// <summary>Counts from the last use.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Counts from signing in, however often it is used. Only then the login server is asked again, and with it the group.
    /// </summary>
    public TimeSpan MaxLifetime { get; init; } = TimeSpan.FromDays(30);
}

/// <summary>Signing in with OpenID Connect. After that only our own cookie counts; no token of the login server is kept.</summary>
internal static class Login
{
    private const string Again = "again";

    /// <summary>In the cookie: when somebody signed in. It stays the same when the cookie is renewed.</summary>
    private const string Began = "began";

    public static void AddLogin(this IServiceCollection services, LoginSettings settings)
    {
        // Every replica has the same key, so each accepts the cookies of the others.
        services.AddSingleton<IDataProtectionProvider, Protection>();
        services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(cookie =>
            {
                cookie.Cookie.Name = "__Host-cloud-agent";
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                cookie.Cookie.SameSite = SameSiteMode.Strict;
                cookie.ExpireTimeSpan = settings.Lifetime;
                cookie.SlidingExpiration = true;
                cookie.Events.OnValidatePrincipal = context =>
                {
                    // Also one from before this was in the cookie.
                    if (!(BeganAt(context.Properties) + settings.MaxLifetime > DateTimeOffset.UtcNow))
                        context.RejectPrincipal();
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(oidc =>
            {
                oidc.Authority = settings.Authority;
                oidc.RequireHttpsMetadata = settings.Authority.StartsWith("https:");
                oidc.ClientId = settings.ClientId;
                oidc.ClientSecret = settings.ClientSecret;
                oidc.ResponseType = OpenIdConnectResponseType.Code;
                oidc.ResponseMode = OpenIdConnectResponseMode.Query;
                // Not used, and any other site could sign people out with it.
                oidc.RemoteSignOutPath = default;
                oidc.CorrelationCookie.SameSite = SameSiteMode.Lax;
                oidc.NonceCookie.SameSite = SameSiteMode.Lax;
                oidc.MapInboundClaims = false;
                oidc.ClaimActions.Clear();
                oidc.Scope.Clear();
                oidc.Scope.Add("openid");
                oidc.Scope.Add("profile");
                oidc.Events = new OpenIdConnectEvents
                {
                    OnRedirectToIdentityProvider = context =>
                    {
                        if (context.Properties.Items.ContainsKey(Again))
                            context.ProtocolMessage.Prompt = OpenIdConnectPrompt.Login;
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = context =>
                    {
                        var user = context.Principal!;
                        if (!user.HasClaim(settings.GroupClaim, settings.Group))
                        {
                            context.Response.Redirect("/no-access");
                            context.HandleResponse();
                            return Task.CompletedTask;
                        }
                        context.Properties!.Items[Began] = $"{DateTimeOffset.UtcNow:O}";
                        // The cookie travels with every request, so it has only what is needed.
                        var claims = new List<Claim> { new("iss", user.FindFirstValue("iss")!), new("sub", user.FindFirstValue("sub")!) };
                        if (user.FindFirstValue("name") is { } name)
                            claims.Add(new Claim("name", Cut(name)));
                        if (user.FindFirstValue("preferred_username") is { } userName)
                            claims.Add(new Claim("preferred_username", Cut(userName)));
                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                        return Task.CompletedTask;
                    },
                    // Cancelled, took too long, or the back button. The page offers another try.
                    OnRemoteFailure = context =>
                    {
                        Fail(context.HttpContext, context.Failure);
                        context.HandleResponse();
                        return Task.CompletedTask;
                    }
                };
            });
    }

    /// <summary>
    /// The login server only ever sends the browser back with a GET. The library would also read a large form, from anybody.
    /// </summary>
    public static void UseLogin(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            if (context.Request.Path != "/signin-oidc" || HttpMethods.IsGet(context.Request.Method))
                return next(context);
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return Task.CompletedTask;
        });
        app.UseAuthentication();
    }

    /// <summary>Calls get a plain 401. Only this address leads to the login server.</summary>
    public static void MapLogin(this WebApplication app)
    {
        app.MapPost(Routes.SignOut, (HttpContext context) => context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme))
            .WithMetadata(new CallerMetadata(Caller.Browser));
        app.MapGet(Routes.Me, (HttpContext context) =>
        {
            var user = context.User;
            var issuer = user.FindFirstValue("iss")!;
            return new Me(
                user.FindFirstValue("name"),
                user.FindFirstValue("preferred_username"),
                Uri.TryCreate(issuer, UriKind.Absolute, out var address) ? address.Host : issuer,
                user.FindFirstValue("sub")!,
                context.LoginEnd());
        }).WithMetadata(new CallerMetadata(Caller.Browser));
        app.MapGet(Routes.Login, async (HttpContext context, string? to, bool? again) =>
        {
            var properties = new AuthenticationProperties
            {
                RedirectUri = IsOwnPath(to) ? to : "/",
                IsPersistent = true
            };
            if (again == true)
                properties.Items[Again] = "";
            try
            {
                await context.ChallengeAsync(properties);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OpenIdConnectProtocolException)
            {
                // The login server doesn't answer, or refuses us.
                Fail(context, ex);
            }
        }).WithMetadata(new CallerMetadata(Caller.Anyone));
    }

    /// <summary>When the login of this request ends, if nobody uses it any more. Null when it isn't known.</summary>
    public static DateTimeOffset? LoginEnd(this HttpContext context)
    {
        var login = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties;
        var latest = BeganAt(login) + context.RequestServices.GetRequiredService<ApiSettings>().Login.MaxLifetime;
        return login?.ExpiresUtc is { } expires && !(latest < expires) ? expires : latest;
    }

    public static CancellationTokenSource EndsWithLogin(this HttpContext context, CancellationToken ct)
    {
        var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (context.LoginEnd() is { } time)
            end.CancelAfter(time > DateTimeOffset.UtcNow ? time - DateTimeOffset.UtcNow : TimeSpan.Zero);
        return end;
    }

    private static DateTimeOffset? BeganAt(AuthenticationProperties? login) =>
        login?.Items.TryGetValue(Began, out var text) == true && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, out var time)
            ? time
            : null;

    internal static string Cut(string value) =>
        value.Length <= 100 ? value : value[..(char.IsHighSurrogate(value[99]) ? 99 : 100)];

    private static void Fail(HttpContext context, Exception? reason)
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Login))
            .LogWarning(reason, "Signing in failed");
        context.Response.Redirect("/no-access?failed=true");
    }

    /// <summary>A link must not lead from our login to another site. Browsers read a backslash as a slash.</summary>
    private static bool IsOwnPath(string? path) =>
        path is ['/', ..] && !path.StartsWith("//") && !path.StartsWith("/\\") && !path.Any(char.IsControl);
}
