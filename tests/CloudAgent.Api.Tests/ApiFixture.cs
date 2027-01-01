using CloudAgent.TestHost;
using Testcontainers.PostgreSql;

namespace CloudAgent.Api.Tests;

[CollectionDefinition(nameof(ApiFixture))]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>;

/// <summary>Two replicas of the API on real ports, with one Postgres. Tests use sessions of their own, so they share it.</summary>
public sealed class ApiFixture : IAsyncLifetime
{
    // The oldest version that docs/install.md names, so it stays tested.
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();

    public string Postgres => _postgres.GetConnectionString();
    public Replica[] Replicas { get; private set; } = [];

    /// <summary>Its browser and its runner talk to different replicas.</summary>
    public Task<TestSession> NewSessionAsync(bool start = true) =>
        TestSession.CreateAsync(Postgres, Replicas[0], Replicas[1], start);

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        // At the same time, as in a cluster: only one of them may create the tables.
        Replicas = await Task.WhenAll(Task.Run(() => new Replica(Postgres)), Task.Run(() => new Replica(Postgres)));
    }

    public async Task DisposeAsync()
    {
        foreach (var replica in Replicas)
            await replica.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
