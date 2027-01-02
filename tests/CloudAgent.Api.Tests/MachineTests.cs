using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class MachineTests(ApiFixture api)
{
    private static readonly Machine Default = new(0.25m, 2, 1024, 4096, 5, Root: false);

    private static async Task<string?> ChangeAsync(TestSession session, Machine machine)
    {
        var answer = await session.Browser.PutAsJsonAsync(Routes.For(Routes.Machine, session.Id), machine, ContractJson.Options);
        return answer.StatusCode == HttpStatusCode.NoContent ? null : await answer.Content.ReadAsStringAsync();
    }

    /// <summary>One report of the Controller, and what the API wants for this session.</summary>
    private async Task<WantedSession?> ReportAsync(TestSession session, PodState pod, bool hasDrive = true)
    {
        using var controller = api.Replicas[0].Internal(Replica.ControllerKey);
        var report = new ControllerReport(pod == PodState.None && !hasDrive ? [] : [new SeenSession(session.Id, pod, hasDrive, "http://localhost:1")]);
        var answer = await controller.PostAsJsonAsync(Routes.Controller, report, ContractJson.Options);
        return (await answer.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ControllerPlan>(ContractJson.Options))!
            .Sessions.SingleOrDefault(s => s.SessionId == session.Id);
    }

    [Fact]
    public async Task Too_much_is_refused_for_new_sessions_and_for_old_ones()
    {
        var session = await api.NewSessionAsync();
        var tooMuch = new[]
        {
            Default with { CpuLimit = 5 }, Default with { MemoryLimitMi = 9000 }, Default with { DriveGi = 21 },
            Default with { CpuRequest = 0 }, Default with { MemoryRequestMi = 5000 }, Default with { Architecture = "z80" }
        };
        foreach (var machine in tooMuch)
        {
            Assert.NotNull(await ChangeAsync(session, machine));
            var answer = await session.Browser.PostAsJsonAsync(Routes.Sessions,
                new NewSession(Guid.NewGuid(), "claude", new Prompt(Guid.NewGuid(), "Hi"), Machine: machine), ContractJson.Options);
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await session.Browser.PostAsJsonAsync(Routes.Sessions,
            new NewSession(Guid.NewGuid(), "unknown", new Prompt(Guid.NewGuid(), "Hi")), ContractJson.Options)).StatusCode);
    }

    [Fact]
    public async Task What_the_drive_holds_can_not_be_taken_back()
    {
        var session = await api.NewSessionAsync();
        // The runner of the tests says "amd64" when asked, but a first start without a word leaves it open.
        var bigger = (await session.InfoAsync()).Machine with { DriveGi = 10, Root = true };
        Assert.Null(await ChangeAsync(session, bigger));
        Assert.Equal("The drive can only grow.", await ChangeAsync(session, bigger with { DriveGi = 5 }));
        Assert.StartsWith("Sudo can't", await ChangeAsync(session, bigger with { Root = false }));
        Assert.StartsWith("The processor can't", await ChangeAsync(session, bigger with { Architecture = "arm64" }));
        Assert.Equal(bigger, (await session.InfoAsync()).Machine);
    }

    [Fact]
    public async Task An_awake_session_gets_its_new_machine_at_once()
    {
        var session = await api.NewSessionAsync();
        await ReportAsync(session, PodState.Ready);
        Assert.Null(await ChangeAsync(session, Default with { MemoryLimitMi = 8192 }));
        Assert.Equal(SessionState.Starting, (await session.InfoAsync()).State);

        // A message in this moment must not run on the old machine.
        Assert.Equal(HttpStatusCode.Conflict, (await session.PostAsync(session.Batch(Event(1, new TurnStarted(session.FirstPrompt))))).StatusCode);
        Assert.Equal(WantedState.Asleep, (await ReportAsync(session, PodState.Ready))!.State);
        Assert.Equal(WantedState.Asleep, (await ReportAsync(session, PodState.Stopping))!.State);
        var wanted = (await ReportAsync(session, PodState.None))!;
        Assert.Equal((WantedState.Awake, 8192), (wanted.State, wanted.Machine.MemoryLimitMi));
        await session.StartRunnerAsync();
        Assert.Equal(SessionState.Ready, (await session.InfoAsync()).State);
    }

    [Fact]
    public async Task A_running_turn_ends_before_the_machine_changes()
    {
        var session = await api.NewSessionAsync();
        await ReportAsync(session, PodState.Ready);
        await session.BeginTurnAsync();
        Assert.Null(await ChangeAsync(session, Default with { MemoryLimitMi = 8192 }));
        Assert.Equal(WantedState.Awake, (await ReportAsync(session, PodState.Ready))!.State);

        await session.SendAsync(Event(1, new TurnEnded(TurnEnd.Done)));
        Assert.Equal(WantedState.Asleep, (await ReportAsync(session, PodState.Ready))!.State);
        Assert.Equal(WantedState.Awake, (await ReportAsync(session, PodState.None))!.State);
    }

    [Fact]
    public async Task A_chosen_name_stays()
    {
        var session = await api.NewSessionAsync();
        await session.SendAsync(Event(null, new SessionChanged(Title: "From the agent")));
        Assert.Equal("From the agent", (await session.InfoAsync()).Name);

        await session.BrowserAsync(HttpMethod.Put, Routes.For(Routes.Name, session.Id), new NewName("Mine"));
        await session.SendAsync(Event(null, new SessionChanged(Title: "Something else")));
        Assert.Equal("Mine", (await session.InfoAsync()).Name);
    }

    [Fact]
    public async Task A_deleted_session_is_gone_at_once_and_its_row_after_pod_and_drive()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        await ReportAsync(session, PodState.Ready);
        Assert.Equal(HttpStatusCode.NoContent, await session.BrowserAsync(HttpMethod.Delete, Routes.For(Routes.Session, session.Id) + "?files=true"));

        Assert.Empty((await session.Browser.GetFromJsonAsync<SessionList>(Routes.Sessions, ContractJson.Options))!.Sessions);
        foreach (var address in new[] { Routes.Stream, Routes.Seen, Routes.Session, Routes.Name })
            Assert.Equal(HttpStatusCode.NotFound, await session.BrowserAsync(
                address == Routes.Stream ? HttpMethod.Get : address == Routes.Session ? HttpMethod.Delete : HttpMethod.Put,
                Routes.For(address, session.Id), address == Routes.Seen ? new Seen(1) : address == Routes.Name ? new NewName("x") : null));
        Assert.Equal(HttpStatusCode.Conflict, (await session.PostAsync(session.Batch())).StatusCode);

        Assert.Equal(WantedState.Deleted, (await ReportAsync(session, PodState.Ready))!.State);
        Assert.Equal(WantedState.Deleted, (await ReportAsync(session, PodState.None))!.State);
        // Not yet: a Controller that is being replaced may have been about to create the pod.
        Assert.Equal(WantedState.Deleted, (await ReportAsync(session, PodState.None, hasDrive: false))!.State);
        await session.SqlAsync("update sessions set deleted_at = now() - interval '1 minute' where id = $1");
        await session.SqlAsync("update storages set deleted_at = now() - interval '1 minute' where id = $1");
        Assert.Equal(WantedState.Deleted, (await ReportAsync(session, PodState.None))!.State);
        Assert.Null(await ReportAsync(session, PodState.None, hasDrive: false));
        Assert.Empty(await session.LogAsync());
    }
}
