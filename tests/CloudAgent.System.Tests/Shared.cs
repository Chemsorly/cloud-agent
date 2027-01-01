using CloudAgent.TestHost;
using Testcontainers.PostgreSql;

namespace CloudAgent.System.Tests;

/// <summary>
/// What takes long to start: a Postgres server and the browsers. One for all tests, which otherwise run beside each other. The
/// containers are removed when the test run ends.
/// </summary>
internal static class Shared
{
    private static readonly Lazy<Task<string>> LazyPostgres = new(async () =>
    {
        var container = new PostgreSqlBuilder("postgres:19-alpine").WithCommand("-c", "max_connections=400").Build();
        await container.StartAsync();
        return container.GetConnectionString();
    });

    private static readonly Lazy<Task<Browsers>> LazyBrowsers = new(async () =>
    {
        var browsers = new Browsers();
        await browsers.StartAsync();
        return browsers;
    });

    public static Task<Browsers> Browsers => LazyBrowsers.Value;

    public static async Task<Installation> InstallAsync(bool withRunners, IReadOnlyDictionary<string, string>? settings = null) =>
        await Installation.StartAsync(await LazyPostgres.Value, withRunners, settings);
}

/// <summary>For tests that need so much of the machine that others beside them would get too slow.</summary>
[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;

/// <summary>An installation for all tests of a class.</summary>
public abstract class Fixture(bool withRunners, IReadOnlyDictionary<string, string>? settings = null) : IAsyncLifetime
{
    public Installation System { get; private set; } = null!;

    public async Task InitializeAsync() => System = await Shared.InstallAsync(withRunners, settings);

    public async Task DisposeAsync() => await System.DisposeAsync();
}

/// <summary>The tests play the runner.</summary>
public sealed class WithoutRunners() : Fixture(withRunners: false);

/// <summary>Everything is real, except the cluster and the agent.</summary>
public sealed class Complete() : Fixture(withRunners: true);

/// <summary>Sessions fall asleep after two seconds.</summary>
public sealed class Sleepy() : Fixture(withRunners: true, new Dictionary<string, string> { ["IdleTime"] = "00:00:02" });
