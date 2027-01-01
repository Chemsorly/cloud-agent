using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudAgent.TestHost;

/// <summary>The API as in production, only with a login for tests, unless the settings name a login server.</summary>
public sealed class Replica : WebApplicationFactory<Program>
{
    public const string MasterKey = "master-key-for-tests-with-32-characters";
    public const string ControllerKey = "controller-key-for-tests";

    // Below the range the system takes ports for outgoing connections from.
    private static int _lastPort = Random.Shared.Next(20_000, 30_000);

    private readonly string _postgres;
    private readonly IReadOnlyDictionary<string, string> _settings;

    /// <param name="settings">More settings, or other values.</param>
    public Replica(string postgres, IReadOnlyDictionary<string, string>? settings = null)
    {
        _postgres = postgres;
        _settings = settings ?? new Dictionary<string, string>();
        UseKestrel();
        StartServer();
    }

    public int PublicPort { get; } = FreePort();
    public int InternalPort { get; } = FreePort();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(AppContext.BaseDirectory);
        builder.UseSetting("Postgres", _postgres);
        builder.UseSetting("PublicPort", $"{PublicPort}");
        builder.UseSetting("InternalPort", $"{InternalPort}");
        builder.UseSetting("MasterKey", MasterKey);
        builder.UseSetting("ControllerKey", ControllerKey);
        builder.UseSetting("Agents:0", "claude");
        builder.UseSetting("Limit:Root", "true");
        builder.UseSetting("Logins:claude:CLAUDE_CODE_OAUTH_TOKEN", RunnerProgram.AgentToken);
        builder.UseSetting("Login:Authority", "http://localhost/not-used");
        builder.UseSetting("Login:ClientSecret", "not-used");
        builder.UseSetting("Login:Group", "not-used");
        foreach (var (name, value) in _settings)
            builder.UseSetting(name, value);
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        if (!_settings.ContainsKey("Login:Authority"))
            builder.ConfigureTestServices(services => services
                .AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestLogin>("Test", null));
    }

    /// <param name="user">Null for somebody who isn't signed in.</param>
    public HttpClient Browser(string? user)
    {
        var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{PublicPort}") };
        client.DefaultRequestHeaders.Add(Routes.OwnHeader, "1");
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
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Header = "X-Test-User";

    /// <summary>A setting: the user of all requests without the header.</summary>
    public const string EverybodyIs = "TestUser";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if ((Request.Headers.TryGetValue(Header, out var name) ? name.ToString() : configuration[EverybodyIs])
            is not { Length: > 0 } user)
            return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new Claim("iss", "https://login.test"), new Claim("sub", user)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
