using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class StorageTests(ApiFixture api)
{
    private Task<TestSession> NewOnAsync(TestSession first) =>
        CreateAsync(api.Postgres, api.Replicas[0], api.Replicas[1], start: false, user: first.User, storage: first.Id);

    /// <summary>One report of the Controller, and what the API wants then.</summary>
    private async Task<Dictionary<Guid, WantedSession>> ReportFromAsync(bool? takesStorage, params (Guid Id, PodState Pod)[] seen)
    {
        using var controller = api.Replicas[0].Internal(Replica.ControllerKey);
        var answer = await controller.PostAsJsonAsync(Routes.Controller,
            new ControllerReport([.. seen.Select(s => new SeenSession(s.Id, s.Pod, HasDrive: true, "http://localhost:1"))], takesStorage), ContractJson.Options);
        return (await answer.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ControllerPlan>(ContractJson.Options))!
            .Sessions.ToDictionary(s => s.SessionId);
    }

    private Task<Dictionary<Guid, WantedSession>> ReportAsync(params (Guid Id, PodState Pod)[] seen) => ReportFromAsync(true, seen);

    /// <summary>A session with nothing left to do.</summary>
    private async Task<TestSession> DoneAsync()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new TurnEnded(TurnEnd.Done)));
        return session;
    }

    private static Task IdleAsync(TestSession session) =>
        session.SqlAsync("update sessions set last_activity = now() - interval '2 minutes' where id = $1");

    private static Task<HttpStatusCode> DeleteAsync(TestSession session, bool withFiles) =>
        session.BrowserAsync(HttpMethod.Delete, Routes.For(Routes.Session, session.Id) + (withFiles ? "?files=true" : ""));

    private static async Task<HttpStatusCode> StartAsync(TestSession session) => (await session.Runner.PostAsJsonAsync(
        Routes.For(Routes.RunnerStart, session.Id), new RunnerStart(Guid.NewGuid(), "test"), ContractJson.Options)).StatusCode;

    [Fact]
    public async Task Only_one_session_at_a_time_works_with_the_same_files()
    {
        var first = await api.NewSessionAsync();
        await first.BeginTurnAsync();
        var next = await NewOnAsync(first);
        var info = await next.InfoAsync();
        Assert.Equal((first.Id, first.Id, SessionState.Starting), (info.Storage, info.WaitsFor, info.State));

        // The turn that runs is never cut off, however long it says nothing.
        await IdleAsync(first);
        var plan = await ReportAsync((first.Id, PodState.Ready));
        Assert.Equal((WantedState.Awake, WantedState.Asleep), (plan[first.Id].State, plan[next.Id].State));
        // Also when a Controller that is being replaced has started it.
        Assert.Equal(HttpStatusCode.Conflict, await StartAsync(next));

        await first.SendAsync(Event(1, new TurnEnded(TurnEnd.Done)));
        plan = await ReportAsync((first.Id, PodState.Ready));
        Assert.Equal(WantedState.Awake, plan[first.Id].State);
        await IdleAsync(first);
        // It is passed on at once, but the old pod has to be gone.
        foreach (var pod in new[] { PodState.Ready, PodState.Stopping })
        {
            plan = await ReportAsync((first.Id, pod));
            Assert.Equal((WantedState.Asleep, WantedState.Asleep), (plan[first.Id].State, plan[next.Id].State));
        }
        Assert.Null((await next.InfoAsync()).WaitsFor);
        plan = await ReportAsync((first.Id, PodState.None));
        Assert.Equal((WantedState.Asleep, WantedState.Awake), (plan[first.Id].State, plan[next.Id].State));
        Assert.Equal(first.Id, plan[next.Id].Storage);

        // Now the first one has to wait.
        await next.StartRunnerAsync();
        await first.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Prompts, first.Id), new Prompt(Guid.NewGuid(), "And?"));
        Assert.Equal(next.Id, (await first.InfoAsync()).WaitsFor);
        Assert.Equal(HttpStatusCode.Conflict, await StartAsync(first));
        plan = await ReportAsync((first.Id, PodState.None), (next.Id, PodState.Ready));
        Assert.Equal((WantedState.Asleep, WantedState.Awake), (plan[first.Id].State, plan[next.Id].State));
    }

    [Fact]
    public async Task The_one_that_has_waited_longest_is_next()
    {
        var first = await DoneAsync();
        var second = await NewOnAsync(first);
        var third = await NewOnAsync(first);
        await IdleAsync(first);
        await ReportAsync();
        Assert.Null((await second.InfoAsync()).WaitsFor);
        Assert.Equal(second.Id, (await third.InfoAsync()).WaitsFor);

        // A prompt that waits is done first.
        await IdleAsync(second);
        await ReportAsync();
        Assert.Equal(second.Id, (await third.InfoAsync()).WaitsFor);
        // One that can't start is deleted, and the files stay for the next.
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(second, withFiles: true));
        var plan = await ReportAsync();
        Assert.Equal(WantedState.Awake, plan[third.Id].State);
    }

    [Fact]
    public async Task An_older_controller_starts_no_session_on_the_drive_of_another()
    {
        var first = await DoneAsync();
        var next = await NewOnAsync(first);
        await IdleAsync(first);
        await ReportFromAsync(null);
        Assert.Equal(WantedState.Unknown, (await ReportFromAsync(null))[next.Id].State);
        Assert.Equal(WantedState.Awake, (await ReportFromAsync(true))[next.Id].State);
    }

    [Fact]
    public async Task The_drive_outlives_the_session_it_was_made_for()
    {
        var first = await api.NewSessionAsync();
        var next = await NewOnAsync(first);
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(first, withFiles: true));
        Assert.Single(await next.StoragesAsync());
        var plan = await ReportAsync((first.Id, PodState.Ready));
        Assert.Equal((WantedState.Asleep, WantedState.Asleep), (plan[first.Id].State, plan[next.Id].State));
        await first.SqlAsync("update sessions set deleted_at = now() - interval '1 minute' where id = $1");
        // Its pod is still there.
        Assert.Contains(first.Id, (await ReportAsync((first.Id, PodState.Stopping))).Keys);
        plan = await ReportAsync((first.Id, PodState.None));
        Assert.DoesNotContain(first.Id, plan.Keys);
        Assert.Equal(WantedState.Awake, plan[next.Id].State);

        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(next, withFiles: true));
        Assert.Empty(await next.StoragesAsync());
        plan = await ReportAsync((first.Id, PodState.None), (next.Id, PodState.Ready));
        Assert.DoesNotContain(first.Id, plan.Keys);
        Assert.Equal(WantedState.Asleep, plan[next.Id].State);
        await next.SqlAsync("update sessions set deleted_at = now() - interval '1 minute' where id = $1");
        Assert.Equal(WantedState.Deleted, (await ReportAsync((first.Id, PodState.None)))[first.Id].State);
        await first.SqlAsync("update storages set deleted_at = now() - interval '1 minute' where id = $1");
        Assert.Equal(WantedState.Deleted, (await ReportAsync((first.Id, PodState.None)))[first.Id].State);
        Assert.DoesNotContain(first.Id, (await ReportAsync()).Keys);
    }

    [Fact]
    public async Task Files_stay_when_their_session_is_deleted_until_they_are_deleted_too()
    {
        var first = await CreateAsync(api.Postgres, api.Replicas[0], api.Replicas[1], prompt: "Sort the invoices");
        var address = Routes.For(Routes.Storage, first.Id);
        Assert.Equal("Sort the invoices", (await first.StoragesAsync()).Single().Name);
        Assert.Equal(HttpStatusCode.Conflict, await first.BrowserAsync(HttpMethod.Delete, address));

        await first.SendAsync(Event(null, new DriveUsed(42)));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(first, withFiles: false));
        await first.SqlAsync("update sessions set deleted_at = now() - interval '1 minute' where id = $1");
        Assert.DoesNotContain(first.Id, (await ReportAsync((first.Id, PodState.None))).Keys);
        var kept = (await first.StoragesAsync()).Single();
        Assert.Equal(("Sort the invoices", 42, 5), (kept.Name, kept.Used, kept.SizeGi));
        Assert.Equal(HttpStatusCode.NoContent,
            await first.BrowserAsync(HttpMethod.Put, Routes.For(Routes.StorageName, first.Id), new NewName("Invoices")));
        Assert.Equal("Invoices", (await first.StoragesAsync()).Single().Name);

        var next = await NewOnAsync(first);
        Assert.Equal(WantedState.Awake, (await ReportAsync())[next.Id].State);
        Assert.Equal(HttpStatusCode.Conflict, await first.BrowserAsync(HttpMethod.Delete, address));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(next, withFiles: false));
        Assert.Equal(HttpStatusCode.NoContent, await first.BrowserAsync(HttpMethod.Delete, address));
        Assert.Equal(HttpStatusCode.NotFound, await first.BrowserAsync(HttpMethod.Delete, address));
        Assert.Empty(await first.StoragesAsync());

        var late = await first.Browser.PostAsJsonAsync(Routes.Sessions,
            new NewSession(Guid.NewGuid(), "claude", new Prompt(Guid.NewGuid(), "Hi"), Storage: first.Id), ContractJson.Options);
        Assert.Equal((HttpStatusCode.BadRequest, "This workspace is not there any more."), (late.StatusCode, await late.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Files_of_somebody_else_do_not_exist()
    {
        var mine = await api.NewSessionAsync();
        await DeleteAsync(mine, withFiles: false);
        await mine.SqlAsync("delete from sessions where id = $1");
        var other = await api.NewSessionAsync();

        Task<HttpResponseMessage> TryAsync(Guid id, Guid? storage) => other.Browser.PostAsJsonAsync(Routes.Sessions,
            new NewSession(id, "claude", new Prompt(Guid.NewGuid(), "Hi"), Storage: storage), ContractJson.Options);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryAsync(Guid.NewGuid(), mine.Id)).StatusCode);
        // A session with the id of the files, which are then its own.
        Assert.Equal(HttpStatusCode.Conflict, (await TryAsync(mine.Id, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await other.BrowserAsync(HttpMethod.Delete, Routes.For(Routes.Storage, mine.Id)));
        Assert.Equal(HttpStatusCode.NotFound, await other.BrowserAsync(HttpMethod.Put, Routes.For(Routes.StorageName, mine.Id), new NewName("x")));
        Assert.DoesNotContain(mine.Id, (await other.StoragesAsync()).Select(s => s.Id));

        // The id of somebody's session that works with older files. It must not become a storage, which could then be deleted.
        var first = await api.NewSessionAsync();
        var next = await NewOnAsync(first);
        Assert.Equal(HttpStatusCode.Conflict, (await TryAsync(next.Id, null)).StatusCode);
        Assert.DoesNotContain(next.Id, (await other.StoragesAsync()).Select(s => s.Id));
    }

    [Fact]
    public async Task Shared_storage_has_to_be_allowed()
    {
        var session = await api.NewSessionAsync();
        var answer = await session.Browser.PostAsJsonAsync(Routes.Sessions,
            new NewSession(Guid.NewGuid(), "claude", new Prompt(Guid.NewGuid(), "Hi"), SharedStorage: true), ContractJson.Options);
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Contains("several sessions", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Size_and_sudo_are_the_same_for_all_sessions_with_the_same_files()
    {
        var first = await api.NewSessionAsync();
        var machine = (await first.InfoAsync()).Machine;
        async Task<(HttpStatusCode, string)> NewAsync(Machine wanted)
        {
            var answer = await first.Browser.PostAsJsonAsync(Routes.Sessions,
                new NewSession(Guid.NewGuid(), "claude", new Prompt(Guid.NewGuid(), "Hi"), Machine: wanted, Storage: first.Id), ContractJson.Options);
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        Assert.Equal((HttpStatusCode.BadRequest, "The drive can only grow."), await NewAsync(machine with { DriveGi = 4 }));
        Assert.Equal(HttpStatusCode.OK, (await NewAsync(machine with { DriveGi = 10, Root = true })).Item1);
        Assert.Equal(machine with { DriveGi = 10, Root = true }, (await first.InfoAsync()).Machine);
        Assert.StartsWith("Sudo can't", (await NewAsync(machine with { DriveGi = 10 })).Item2);
        // Without a choice it takes what is there.
        var next = await NewOnAsync(first);
        Assert.Equal((10, true), ((await next.InfoAsync()).Machine.DriveGi, (await next.InfoAsync()).Machine.Root));
    }
}
