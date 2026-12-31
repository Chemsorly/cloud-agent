using System.Diagnostics;
using CloudAgent.Contracts;
using CloudAgent.TestHost;

namespace CloudAgent.System.Tests;

/// <summary>What the tests with real runners do again and again.</summary>
internal static class Steps
{
    // On a small machine a start of many runners at once takes long. Being slow is no mistake here, only waiting in vain is.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static async Task<Prompt> PromptAsync(this TestSession session, string text)
    {
        var prompt = new Prompt(Guid.NewGuid(), text);
        Assert.Equal(global::System.Net.HttpStatusCode.NoContent,
            await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Prompts, session.Id), prompt));
        return prompt;
    }

    public static async Task<List<EventData>> UntilAsync(
        this Installation system, TestSession session, Func<List<EventData>, bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var log = (await session.LogAsync()).Select(e => e.Read()!).ToList();
            if (condition(log))
                return log;
            if (clock.Elapsed > Timeout)
                Assert.Fail($"""
                             Waited in vain. {await session.InfoAsync()}
                             {string.Join('\n', log)}
                             Output of all runners:
                             {string.Join('\n', system.Cluster.Output.TakeLast(60))}
                             """);
            await Task.Delay(50);
        }
    }

    /// <summary>Waits for the end of the turn of this prompt.</summary>
    public static Task<List<EventData>> EndOfAsync(this Installation system, TestSession session, Prompt prompt) =>
        system.UntilAsync(session, log => Turn(log, prompt).OfType<TurnEnded>().Any());

    public static async Task UntilStateAsync(this Installation system, TestSession session, SessionState state)
    {
        var clock = Stopwatch.StartNew();
        while ((await session.InfoAsync()).State != state)
        {
            if (clock.Elapsed > Timeout)
                Assert.Fail($"Not {state}: {await session.InfoAsync()}\n{string.Join('\n', system.Cluster.Output.TakeLast(60))}");
            await Task.Delay(30);
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < Timeout, "Waited in vain.");
            await Task.Delay(30);
        }
    }

    /// <summary>Waits until the agent has written this much of an answer that isn't complete yet.</summary>
    public static async Task UntilWrittenAsync(this Installation system, TestSession session, string text)
    {
        var clock = Stopwatch.StartNew();
        while (!Text(await session.DraftAsync()).StartsWith(text))
        {
            if (clock.Elapsed > Timeout)
                Assert.Fail($"Not written: {text}\n{string.Join('\n', system.Cluster.Output.TakeLast(60))}");
            await Task.Delay(30);
        }
    }

    /// <summary>What belongs to a prompt, up to the next one.</summary>
    public static List<EventData> Turn(IEnumerable<EventData> log, Prompt prompt) =>
    [
        .. log.SkipWhile(e => e is not TurnStarted started || started.Prompt.Id != prompt.Id).Skip(1)
            .TakeWhile(e => e is not TurnStarted)
    ];

    public static string Text(IEnumerable<EventData> log) => string.Concat(log.OfType<AgentText>().Select(t => t.Text));

    /// <summary>What "count n" says.</summary>
    public static string Numbers(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"{i} "));
}
