using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudAgent.TestHost;

/// <summary>The API as in production, only with a login for tests.</summary>
public sealed class Replica : WebApplicationFactory<Program>
{
    public const string MasterKey = "master-key-for-tests";
    public const string ControllerKey = "controller-key-for-tests";

    // Below the range the system takes ports for outgoing connections from.
    private static int _lastPort = Random.Shared.Next(20_000, 30_000);

    private readonly string _postgres;

    public Replica(string postgres)
    {
        _postgres = postgres;
        UseKestrel();
        StartServer();
    }

    public int PublicPort { get; } = FreePort();
    public int InternalPort { get; } = FreePort();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Postgres", _postgres);
        builder.UseSetting("PublicPort", $"{PublicPort}");
        builder.UseSetting("InternalPort", $"{InternalPort}");
        builder.UseSetting("MasterKey", MasterKey);
        builder.UseSetting("ControllerKey", ControllerKey);
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        builder.ConfigureTestServices(services => services
            .AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestLogin>("Test", null));
    }

    /// <param name="user">Null for somebody who isn't signed in.</param>
    public HttpClient Browser(string? user)
    {
        var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{PublicPort}") };
        if (user is not null)
            client.DefaultRequestHeaders.Add(TestLogin.Header, user);
        return client;
    }

    /// <summary>For a runner or the Controller.</summary>
    public HttpClient Internal(string? key) => new()
    {
        BaseAddress = new Uri($"http://localhost:{InternalPort}"),
        DefaultRequestHeaders = { Authorization = key is null ? null : new AuthenticationHeaderValue("Bearer", key) }
    };

    private static int FreePort() => Interlocked.Increment(ref _lastPort);
}

/// <summary>Stands in for the login: whoever the header names is signed in.</summary>
public sealed class TestLogin(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Header = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers[Header].ToString() is not { Length: > 0 } user)
            return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new Claim("iss", "https://login.test"), new Claim("sub", user)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
