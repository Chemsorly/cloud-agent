using System.Net;
using CloudAgent.TestHost;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace CloudAgent.System.Tests;

/// <summary>A real Keycloak. "alice" may use everything, "bob" is in no group. Their passwords are their names.</summary>
public sealed class LoginServer : IAsyncLifetime
{
    private const string Realm = """
        {
          "realm": "test", "enabled": true,
          "groups": [ { "name": "agents" } ],
          "users": [
            { "username": "alice", "enabled": true, "email": "alice@example.com", "firstName": "Alice", "lastName": "A", "groups": [ "agents" ],
              "credentials": [ { "type": "password", "value": "alice" } ] },
            { "username": "bob", "enabled": true, "email": "bob@example.com", "firstName": "Bob", "lastName": "B",
              "credentials": [ { "type": "password", "value": "bob" } ] }
          ],
          "clients": [ {
            "clientId": "cloud-agent", "secret": "secret", "redirectUris": [ "http://localhost*", "https://agents.example.com/signin-oidc" ], "standardFlowEnabled": true,
            "attributes": { "pkce.code.challenge.method": "S256" },
            "protocolMappers": [ {
              "name": "groups", "protocol": "openid-connect", "protocolMapper": "oidc-group-membership-mapper",
              "config": { "claim.name": "groups", "full.path": "false", "id.token.claim": "true" }
            } ]
          } ]
        }
        """;

    private readonly IContainer _container = new ContainerBuilder("quay.io/keycloak/keycloak:26.8.4")
        .WithCommand("start-dev", "--import-realm")
        .WithResourceMapping(global::System.Text.Encoding.UTF8.GetBytes(Realm), FilePath.Of("/opt/keycloak/data/import/test.json"))
        .WithPortBinding(8080, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/realms/test")))
        .Build();

    // Browsers only accept its cookies from https or from localhost.
    private Balancer? _address;

    public Installation System { get; private set; } = null!;

    /// <summary>The settings that name this server.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _address = new Balancer(() => [new DnsEndPoint(_container.Hostname, _container.GetMappedPublicPort(8080))]);
        // It builds its page when somebody first asks for it, and that takes a while.
        using (var http = new HttpClient())
            (await http.GetAsync($"{_address.Address}/realms/test/protocol/openid-connect/auth?client_id=cloud-agent&response_type=code"
                + $"&scope=openid&redirect_uri=http://localhost/&code_challenge_method=S256&code_challenge={new string('x', 43)}")).EnsureSuccessStatusCode();
        Settings = new Dictionary<string, string>
        {
            ["Login:Authority"] = $"{_address.Address}/realms/test",
            ["Login:ClientSecret"] = "secret",
            ["Login:Group"] = "agents",
            ["Login:Lifetime"] = "00:00:25"
        };
        System = await Shared.InstallAsync(withRunners: false, Settings);
    }

    public async Task DisposeAsync()
    {
        await System.DisposeAsync();
        await _address!.DisposeAsync();
        await _container.DisposeAsync();
    }
}
