using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class SessionListTests(ApiFixture api)
{
    [Fact]
    public async Task The_seen_mark_only_moves_forward_and_never_past_the_end()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new AgentText("m1", "One")), Event(1, new AgentText("m2", "Two")));

        foreach (var (seq, expected) in new[] { (2L, 2L), (1L, 2L), (99L, 3L) })
        {
            Assert.Equal(HttpStatusCode.NoContent,
                await session.BrowserAsync(HttpMethod.Put, Routes.For(Routes.Seen, session.Id), new Seen(seq)));
            Assert.Equal(expected, (await session.InfoAsync()).SeenSeq);
        }
    }

    [Fact]
    public async Task The_list_says_what_happened_last_in_one_plain_line()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        foreach (var (text, line) in new[]
                 {
                     ("## A *heading* with `code`\nand more", "A heading with code"), ("---\n\n- [a link](https://example.com) here", "a link here"),
                     ("snake_case_name stays", "snake_case_name stays"), (new string('x', 500), new string('x', 140) + "…")
                 })
        {
            await session.SendAsync(Event(1, new AgentText($"{Guid.NewGuid()}", text)));
            Assert.Equal(line, (await session.InfoAsync()).LastLine);
        }
        Assert.NotNull((await session.InfoAsync()).WorkingSince);

        await session.SendAsync(Event(1, new TurnEnded(TurnEnd.LimitReached)));
        var info = await session.InfoAsync();
        Assert.Equal((TurnEnd.LimitReached, null), (info.LastEnd, info.WorkingSince));
    }

    [Fact]
    public async Task What_a_new_pod_does_not_know_yet_leaves_the_limits_alone()
    {
        var session = await api.NewSessionAsync();
        var then = DateTimeOffset.UtcNow.AddHours(-2);
        await session.SendAsync(Event(null, new Account(LoginState.Valid, [new AccountLimit("five_hour", "5 hours", 42)])) with { Time = then });
        await session.SendAsync(Event(null, new Account(LoginState.Unknown, Models: [new AgentOption("opus", "Opus")])));

        await using var stream = await session.Browser.GetStreamAsync(Routes.SessionsStream);
        await using var parts = SseParser.Create(stream).EnumerateAsync().GetAsyncEnumerator();
        Assert.True(await parts.MoveNextAsync());
        var agent = JsonSerializer.Deserialize<SessionListPart>(parts.Current.Data, ContractJson.Options)!.Offer!.Agents.Single(a => a.Id == "claude");
        Assert.Equal((LoginState.Valid, 42d, "opus"),
            (agent.Account!.Login, agent.Account.Limits!.Single().UsedPercent, agent.Account.Models!.Single().Id));
        Assert.Equal(then, agent.LimitsAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task The_live_list_has_only_the_own_sessions()
    {
        var mine = await api.NewSessionAsync();
        await api.NewSessionAsync();
        await using var stream = await mine.Browser.GetStreamAsync(Routes.SessionsStream);
        await using var parts = SseParser.Create(stream).EnumerateAsync().GetAsyncEnumerator();
        async Task<SessionListPart> NextAsync()
        {
            Assert.True(await parts.MoveNextAsync());
            return JsonSerializer.Deserialize<SessionListPart>(parts.Current.Data, ContractJson.Options)!;
        }

        Assert.Equal([mine.Id], (await NextAsync()).Changed.Select(s => s.Id));
        await mine.BeginTurnAsync();
        Assert.Equal([(mine.Id, SessionState.Working)], (await NextAsync()).Changed.Select(s => (s.Id, s.State)));
    }
}
