using System.Net.Http.Json;
using CloudAgent.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudAgent.Controller.Tests;

public sealed class ReconcilerTests : HttpMessageHandler, ICluster
{
    private static readonly Machine Small = new(0.25m, 2, 1024, 4096, 5, Root: false);
    private static readonly Machine Limit = new(4, 4, 8192, 8192, 20, Root: false);

    private readonly Reconciler _reconciler;
    private readonly Guid _session = Guid.NewGuid();
    private readonly List<ClusterSession> _there = [];
    private readonly List<string> _calls = [];
    private WantedSession? _wanted;
    private ControllerReport? _report;
    private Exception? _failure;

    public ReconcilerTests()
    {
        var http = new HttpClient(this);
        ApiClient.Configure(http, new Uri("http://api"), "key");
        _reconciler = new Reconciler(this, new ApiClient(http), Limit, NullLogger<Reconciler>.Instance);
    }

    private async Task<IReadOnlyList<string>> RunAsync(WantedState? wanted, PodState? pod, Machine? machine = null, PodProblem? problem = null)
    {
        _calls.Clear();
        _there.Clear();
        if (pod is { } state)
            _there.Add(new ClusterSession(new SeenSession(_session, state, HasDrive: true, Problem: problem), Small));
        _wanted = wanted is { } want ? new WantedSession(_session, want, "claude", machine ?? Small, "key", _session) : null;
        await _reconciler.RunOnceAsync(default);
        return _calls;
    }

    [Theory]
    [InlineData(WantedState.Awake, null, "create")]
    [InlineData(WantedState.Awake, PodState.None, "create")]
    [InlineData(WantedState.Awake, PodState.Starting, null)]
    [InlineData(WantedState.Awake, PodState.Ready, null)]
    [InlineData(WantedState.Awake, PodState.CantStart, null)]
    [InlineData(WantedState.Awake, PodState.Stopping, null)]
    [InlineData(WantedState.Asleep, null, null)]
    [InlineData(WantedState.Asleep, PodState.None, null)]
    [InlineData(WantedState.Asleep, PodState.Starting, "delete pod")]
    [InlineData(WantedState.Asleep, PodState.Ready, "delete pod")]
    [InlineData(WantedState.Asleep, PodState.CantStart, "delete pod")]
    [InlineData(WantedState.Asleep, PodState.Stopping, null)]
    [InlineData(WantedState.Deleted, PodState.Ready, "delete pod")]
    [InlineData(WantedState.Deleted, PodState.Stopping, null)]
    [InlineData(WantedState.Deleted, PodState.None, "delete drive")]
    [InlineData(WantedState.Deleted, null, null)]
    [InlineData(WantedState.Unknown, PodState.Ready, null)]
    [InlineData(null, PodState.Ready, null)]
    [InlineData(null, PodState.None, null)]
    public async Task Makes_the_cluster_match(WantedState? wanted, PodState? pod, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], await RunAsync(wanted, pod));

    [Fact]
    public async Task Without_a_word_about_the_storage_nothing_is_started()
    {
        _there.Clear();
        _wanted = new WantedSession(_session, WantedState.Awake, "claude", Small, "key");
        await _reconciler.RunOnceAsync(default);
        Assert.Empty(_calls);
        Assert.True(_report!.TakesStorage);
    }

    [Fact]
    public async Task A_pod_without_room_is_replaced_when_the_session_got_other_values()
    {
        Assert.Equal(["delete pod"], await RunAsync(WantedState.Awake, PodState.CantStart, Small with { MemoryRequestMi = 512 }));
        Assert.Empty(await RunAsync(WantedState.Awake, PodState.Ready, Small with { MemoryRequestMi = 512 }));
        // Its node may come back. The processor is known after the first start, so a difference is normal.
        Assert.Empty(await RunAsync(WantedState.Awake, PodState.CantStart, Small with { Architecture = "amd64" }, PodProblem.Node));
    }

    [Fact]
    public async Task More_than_allowed_is_refused_and_reported()
    {
        foreach (var machine in new[]
                 {
                     Small with { CpuLimit = 5 }, Small with { MemoryLimitMi = 9000 }, Small with { DriveGi = 21 },
                     Small with { Root = true }, Small with { CpuRequest = 3 }, Small with { MemoryRequestMi = 5000 }
                 })
            Assert.Empty(await RunAsync(WantedState.Awake, null, machine));

        await RunAsync(WantedState.Awake, null);
        var seen = Assert.Single(_report!.Sessions);
        Assert.Equal((_session, PodState.CantStart, PodProblem.Other), (seen.SessionId, seen.Pod, seen.Problem));
        Assert.Contains("memory", seen.Detail);

        await RunAsync(WantedState.Awake, PodState.Ready);
        await RunAsync(WantedState.Awake, PodState.Ready);
        Assert.Equal(PodState.Ready, Assert.Single(_report!.Sessions).Pod);
    }

    [Fact]
    public async Task A_failure_of_the_cluster_is_reported_and_tried_again()
    {
        _failure = new InvalidOperationException("quota exceeded");
        Assert.Equal(["create"], await RunAsync(WantedState.Awake, null));
        Assert.Equal(["create"], await RunAsync(WantedState.Awake, null));
        Assert.Equal("quota exceeded", Assert.Single(_report!.Sessions).Detail);

        _failure = null;
        await RunAsync(WantedState.Awake, null);
        await RunAsync(WantedState.Awake, null);
        Assert.Empty(_report!.Sessions);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal("Bearer key", $"{request.Headers.Authorization}");
        _report = await request.Content!.ReadFromJsonAsync<ControllerReport>(ContractJson.Options, ct);
        return new HttpResponseMessage
        {
            Content = JsonContent.Create(new ControllerPlan(_wanted is null ? [] : [_wanted]), options: ContractJson.Options)
        };
    }

    Task<IReadOnlyList<ClusterSession>> ICluster.ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ClusterSession>>([.. _there]);

    Task ICluster.CreatePodAsync(WantedSession session, CancellationToken ct) => Call("create");
    Task ICluster.DeletePodAsync(Guid session, CancellationToken ct) => Call("delete pod");
    Task ICluster.DeleteDriveAsync(Guid session, CancellationToken ct) => Call("delete drive");

    private Task Call(string what)
    {
        _calls.Add(what);
        return _failure is null ? Task.CompletedTask : Task.FromException(_failure);
    }
}
