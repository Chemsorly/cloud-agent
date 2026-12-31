using CloudAgent.TestHost;
using Testcontainers.PostgreSql;

namespace CloudAgent.System.Tests;

[CollectionDefinition(nameof(SystemFixture))]
public sealed class SystemCollection : ICollectionFixture<SystemFixture>;

/// <summary>Everything together, except Kubernetes: two replicas of the API behind one address, Postgres and browsers.</summary>
public sealed class SystemFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
    private readonly List<Replica> _replicas = [];
    private Balancer? _balancer;

    public Browsers Browsers { get; } = new();
    public string Postgres => _postgres.GetConnectionString();
    public string Address => _balancer!.Address;
    public IReadOnlyList<Replica> Replicas => _replicas;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), Browsers.StartAsync());
        _replicas.AddRange(await Task.WhenAll(Task.Run(() => new Replica(Postgres)), Task.Run(() => new Replica(Postgres))));
        _balancer = new Balancer(() => [.. _replicas.ToArray().Select(r => r.PublicPort)]);
    }

    public Task<TestSession> NewSessionAsync() => TestSession.CreateAsync(Postgres, _replicas[0], _replicas[1]);

    /// <summary>Ends a replica and starts another one, like an update does.</summary>
    public async Task ReplaceAsync(Replica replica)
    {
        var next = await Task.Run(() => new Replica(Postgres));
        _replicas[_replicas.IndexOf(replica)] = next;
        await replica.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_balancer is not null)
            await _balancer.DisposeAsync();
        foreach (var replica in _replicas)
            await replica.DisposeAsync();
        await Browsers.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
