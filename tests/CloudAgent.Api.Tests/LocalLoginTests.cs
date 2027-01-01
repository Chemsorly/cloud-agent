using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CloudAgent.Api.Tests;

/// <summary>Without a login server: the local account with its password.</summary>
[Collection(nameof(ApiFixture))]
public sealed class LocalLoginTests(ApiFixture api)
{
    private const string Right = "right-password-for-tests";
    private const string Wrong = "wrong-password-for-tests";

    private Task<Replica> StartAsync(string password = Right) => Task.Run(() => new Replica(
        api.Postgres, new Dictionary<string, string> { ["Login:Authority"] = "", ["Login:AdminPassword"] = password }));

    /// <param name="forwardedFor">What the ingress sends: what the caller claims, and at the end the address it really saw.</param>
    private static async Task<HttpResponseMessage> SignInAsync(Replica replica, string? password, string? forwardedFor = null)
    {
        using var client = replica.Browser(null);
        if (forwardedFor is not null)
            client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return await client.PostAsJsonAsync(Routes.SignIn, new { password });
    }

    private static string CookieOf(HttpResponseMessage answer) => answer.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

    private static async Task<HttpResponseMessage> GetAsync(Replica replica, string route, string cookie)
    {
        using var client = replica.Browser(null);
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return await client.GetAsync(route);
    }

    [Fact]
    public async Task The_right_password_signs_in_on_every_replica()
    {
        await using var first = await StartAsync();
        await using var second = await StartAsync();

        var answer = await SignInAsync(first, Right);
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        var cookie = answer.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith("__Host-cloud-agent=", cookie);
        Assert.Contains("secure; samesite=strict; httponly", cookie);

        foreach (var replica in new[] { first, second })
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(replica, Routes.Sessions, CookieOf(answer))).StatusCode);
            var me = await (await GetAsync(replica, Routes.Me, CookieOf(answer))).Content.ReadFromJsonAsync<Me>(ContractJson.Options);
            Assert.Equal((null, "admin", "local", "admin"), (me!.Name, me.UserName, me.SignedInWith, me.Subject));
            Assert.InRange(me.Until!.Value, DateTimeOffset.UtcNow.AddDays(6.9), DateTimeOffset.UtcNow.AddDays(7));
        }
    }

    [Theory, InlineData(Wrong), InlineData(""), InlineData(null)]
    public async Task A_wrong_password_is_refused_and_logged_without_it(string? password)
    {
        await using var replica = await StartAsync();
        using var log = new KeptLog();
        replica.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);

        var answer = await SignInAsync(replica, password, "203.0.113.7");

        Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
        Assert.False(answer.Headers.Contains("Set-Cookie"));
        Assert.Contains("203.0.113.7", Assert.Single(log.Lines));
        Assert.DoesNotContain(log.Lines, line => line.Contains(Wrong) || line.Contains(Right));
        Assert.Equal("", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Another_site_can_not_sign_anybody_in()
    {
        await using var replica = await StartAsync();
        using var client = replica.Browser(null);
        client.DefaultRequestHeaders.Remove(Routes.OwnHeader);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Routes.SignIn, new { password = Right })).StatusCode);
    }

    [Fact]
    public async Task Too_many_tries_lock_out_one_address_and_no_other()
    {
        await using var replica = await StartAsync();
        // What a caller makes up comes first, and doesn't help.
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(replica, Wrong, $"198.51.100.{i}, 203.0.113.7")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(replica, Right, "198.51.100.9, 203.0.113.7")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SignInAsync(replica, Right, "203.0.113.7, 203.0.113.8")).StatusCode);
        // Without an ingress, or with nonsense from it, the connection counts.
        Assert.Equal(HttpStatusCode.NoContent, (await SignInAsync(replica, Right)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SignInAsync(replica, Right, "203.0.113.7, nonsense")).StatusCode);
    }

    /// <summary>A session could otherwise lock out a person by claiming their address.</summary>
    [Fact]
    public async Task Calls_to_the_internal_port_are_no_tries()
    {
        await using var replica = await StartAsync();
        using var runner = replica.Internal(null);
        runner.DefaultRequestHeaders.Add(Routes.OwnHeader, "1");
        runner.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7");
        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await runner.PostAsJsonAsync(Routes.SignIn, new { password = Right })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SignInAsync(replica, Right, "203.0.113.7")).StatusCode);
    }

    [Fact]
    public async Task A_new_password_or_a_login_server_ends_the_logins_from_before()
    {
        await using var before = await StartAsync();
        await using var after = await StartAsync("another-password-for-tests");
        await using var withServer = await Task.Run(() => new Replica(
            api.Postgres, new Dictionary<string, string> { ["Login:Authority"] = "http://localhost/not-used", ["Login:AdminPassword"] = Right }));

        var cookie = CookieOf(await SignInAsync(before, Right));

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(before, Routes.Me, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(after, Routes.Me, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(withServer, Routes.Me, cookie)).StatusCode);
    }

    [Fact]
    public async Task With_a_login_server_there_is_no_call_for_the_password()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SignInAsync(api.Replicas[0], Right)).StatusCode);
    }

    [Fact]
    public async Task A_stranger_learns_which_way_in_there_is_and_nothing_else()
    {
        await using var replica = await StartAsync();
        using var local = replica.Browser(null);
        var answer = await local.GetAsync(Routes.Sessions);
        Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
        Assert.True(answer.Headers.Contains(Routes.LocalLoginHeader));
        Assert.Equal("", await answer.Content.ReadAsStringAsync());

        using var other = api.Replicas[0].Browser(null);
        Assert.False((await other.GetAsync(Routes.Sessions)).Headers.Contains(Routes.LocalLoginHeader));
    }

    [Fact]
    public async Task The_address_that_leads_to_a_login_server_leads_to_the_page()
    {
        await using var replica = await StartAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var answer = await client.GetAsync($"http://localhost:{replica.PublicPort}{Routes.Login}");
        Assert.Equal((HttpStatusCode.Redirect, "/"), (answer.StatusCode, answer.Headers.Location?.ToString()));
    }

    [Theory]
    [InlineData("", "", "", "Login:Authority or Login:AdminPassword")]
    [InlineData("https://login.example.com", "", "agents", "Login:ClientSecret")]
    [InlineData("https://login.example.com", "secret", "", "Login:Group")]
    public void It_does_not_start_without_a_way_to_sign_in(string authority, string secret, string group, string missing)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Postgres"] = "Host=localhost", ["MasterKey"] = Replica.MasterKey, ["ControllerKey"] = Replica.ControllerKey, ["Agents:0"] = "claude",
            ["Login:Authority"] = authority, ["Login:ClientSecret"] = secret, ["Login:Group"] = group
        }).Build();
        Assert.Equal($"The setting {missing} is missing.",
            Assert.Throws<InvalidOperationException>(() => ApiSettings.From(configuration)).Message);
    }

    private sealed class KeptLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
