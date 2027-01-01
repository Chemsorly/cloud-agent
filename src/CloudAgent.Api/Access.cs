using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CloudAgent.Contracts;

namespace CloudAgent.Api;

/// <summary>Who may call an endpoint. Each kind of caller has its port and its proof.</summary>
internal enum Caller
{
    /// <summary>Public port, no proof: the files of the web app, which are the same for everybody, and signing in.</summary>
    Anyone,
    /// <summary>Public port, signed in.</summary>
    Browser,
    /// <summary>Internal port, with the key of the session in the address.</summary>
    Runner,
    /// <summary>Internal port, with the key of the Controller.</summary>
    Controller,
    /// <summary>Public port, with the status key in a header.</summary>
    Dashboard
}

/// <summary>The person a session belongs to: issuer and subject of the login.</summary>
internal sealed record Owner(string Id)
{
    public static Owner? From(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && user.FindFirstValue("iss") is { } issuer && user.FindFirstValue("sub") is { } subject
            ? new Owner($"{issuer} {subject}")
            : null;

    /// <summary>Lets endpoints take the owner as a parameter. <see cref="AccessCheck"/> has made sure there is one.</summary>
    public static ValueTask<Owner?> BindAsync(HttpContext context) => ValueTask.FromResult(From(context.User));
}

internal sealed class SessionKeys(ApiSettings settings)
{
    public string For(Guid session) => Convert.ToHexStringLower(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.MasterKey), Encoding.UTF8.GetBytes($"session {session:D}")));
}

/// <summary>Runs before an endpoint reads anything of the request.</summary>
internal sealed class AccessCheck(RequestDelegate next, ApiSettings settings, SessionKeys keys)
{
    public Task InvokeAsync(HttpContext context)
    {
        var caller = context.GetEndpoint()?.Metadata.GetMetadata<CallerMetadata>()?.Caller ?? Caller.Browser;

        // The real port of the connection. The Host header could claim anything.
        var isInternal = context.Connection.LocalPort == settings.InternalPort;
        if (isInternal != (caller is Caller.Runner or Caller.Controller))
            return Refuse(context, StatusCodes.Status404NotFound);

        var allowed = caller switch
        {
            Caller.Anyone => IsOwnPage(context.Request),
            Caller.Browser => context.GetEndpoint() is null || Owner.From(context.User) is not null && IsOwnPage(context.Request),
            Caller.Runner => Guid.TryParse(context.GetRouteValue("session") as string, out var session)
                             && HasKey(context, keys.For(session)),
            Caller.Controller => HasKey(context, settings.ControllerKey),
            Caller.Dashboard => HasStatusKey(context),
            _ => false
        };
        return allowed ? next(context) : Refuse(context, StatusCodes.Status401Unauthorized);
    }

    /// <summary>The cookie alone is not enough to change something: a browser may send it for another site. Nor may one sign somebody in.</summary>
    private static bool IsOwnPage(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || request.Headers.ContainsKey(Routes.OwnHeader);

    private static bool HasKey(HttpContext context, string key) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()), Encoding.UTF8.GetBytes($"Bearer {key}"));

    // An empty setting would be equal to a missing header.
    private bool HasStatusKey(HttpContext context) => settings.StatusKey.Length > 0 && CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(context.Request.Headers[Routes.StatusKeyHeader].ToString()), Encoding.UTF8.GetBytes(settings.StatusKey));

    private static Task Refuse(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }
}

internal sealed record CallerMetadata(Caller Caller);
