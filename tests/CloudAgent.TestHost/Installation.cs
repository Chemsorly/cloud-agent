using System.Net;
using CloudAgent.Contracts;
using CloudAgent.Controller;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace CloudAgent.TestHost;

/// <summary>
/// Everything together, except Kubernetes: two replicas of the API behind one address, with a database of its own. On request
/// also the Controller with real runners.
/// </summary>
public sealed class Installation : IAsyncDisposable
{
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(100);

    private readonly CancellationTokenSource _end = new();
    private readonly IReadOnlyDictionary<string, string> _settings;
    private readonly List<Replica> _replicas = [];
    private readonly Balancer _browsers;
    private readonly Balancer _runners;
    private Task _controller = Task.CompletedTask;

    private Installation(string postgres, IReadOnlyDictionary<string, string> settings, int? port)
    {
        (Postgres, _settings) = (postgres, settings);
        _browsers = new Balancer(() => [.. _replicas.ToArray().Select(r => new DnsEndPoint("127.0.0.1", r.PublicPort))], port);
        _runners = new Balancer(() => [.. _replicas.ToArray().Select(r => new DnsEndPoint("127.0.0.1", r.InternalPort))]);
        Cluster = new LocalCluster(() => _runners.Address);
    }

    public string Postgres { get; }
    public string Address => _browsers.Address;
    public IReadOnlyList<Replica> Replicas => _replicas;
    public LocalCluster Cluster { get; }

    /// <param name="server">Connection string of a Postgres server.</param>
    /// <param name="withRunners">Without, a test plays the runner itself.</param>
    /// <param name="port">For browsers. Null for a free one.</param>
    public static async Task<Installation> StartAsync(
        string server, bool withRunners, IReadOnlyDictionary<string, string>? settings = null, int? port = null)
    {
        var name = $"test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(server))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"create database {name}", connection);
            await command.ExecuteNonQueryAsync();
        }
        var installation = new Installation(
            new NpgsqlConnectionStringBuilder(server) { Database = name }.ToString(), settings ?? new Dictionary<string, string>(),
            port);
        // At the same time, as in a cluster: only one of them may create the tables.
        installation._replicas.AddRange(await Task.WhenAll(installation.NewReplicaAsync(), installation.NewReplicaAsync()));
        if (withRunners)
            installation._controller = installation.RunControllerAsync();
        return installation;
    }

    /// <param name="prompt">With real runners: the first word picks what the scripted agent does.</param>
    /// <param name="user">Null for somebody new.</param>
    /// <param name="storage">The files of an older session. That one may still have them, so nothing is started.</param>
    public Task<TestSession> NewSessionAsync(string prompt = "Hello", string? user = null, Guid? storage = null, bool isShared = false) => TestSession.CreateAsync(
        Postgres, _replicas[0], _replicas[1], start: storage is null && _controller == Task.CompletedTask, prompt, user, storage: storage, isShared: isShared);

    /// <summary>Ends a replica and starts another one, like an update does.</summary>
    public async Task ReplaceAsync(Replica replica)
    {
        var next = await NewReplicaAsync();
        _replicas[_replicas.IndexOf(replica)] = next;
        await replica.DisposeAsync();
    }

    /// <summary>For a test that has waited in vain: is a thread missing, or does somebody hold a lock?</summary>
    public async Task<string> DescribeAsync()
    {
        await using var connection = new NpgsqlConnection(Postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            select concat_ws(' | ', pid, state, wait_event_type, wait_event, now() - xact_start, pg_blocking_pids(pid)::text, left(query, 90))
            from pg_stat_activity where datname = current_database() and state <> 'idle' and pid <> pg_backend_pid()
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var queries = new List<string>();
        while (await reader.ReadAsync())
            queries.Add(reader.GetString(0));
        return $"""
                {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} waiting for one. Queries:
                {string.Join('\n', queries)}
                Output of all runners:
                {string.Join('\n', Cluster.Output.TakeLast(60))}
                """;
    }

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        await _controller.ContinueWith(_ => { }, TaskScheduler.Default);
        await Cluster.DisposeAsync();
        await _browsers.DisposeAsync();
        await _runners.DisposeAsync();
        foreach (var replica in _replicas)
            await replica.DisposeAsync();
    }

    /// <summary>On a thread of its own: the start blocks it, and a small machine has only two in its pool, for everything here.</summary>
    private Task<Replica> NewReplicaAsync() => Task.Factory.StartNew(
        () => new Replica(Postgres, _settings), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private async Task RunControllerAsync()
    {
        using var http = new HttpClient();
        ApiClient.Configure(http, new Uri(_runners.Address), Replica.ControllerKey);
        var limit = new Machine(4, 4, 8192, 8192, 20, Root: true);
        await new Reconciler(Cluster, new ApiClient(http), limit, NullLogger<Reconciler>.Instance).RunAsync(Pace, _end.Token);
    }
}
