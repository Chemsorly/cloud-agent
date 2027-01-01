using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Acp;
using static CloudAgent.AcpProbe.Probe;

namespace CloudAgent.AcpProbe;

/// <summary>The scenarios of the protocol test, grouped by the container they run in.</summary>
internal static class Phases
{
    private const string CodeWord = "heliotrope-42";
    private const string LongCommand = "for i in $(seq 1 150); do echo tick $i; sleep 1; done";
    private const string LongCommandPrompt =
        $"Run exactly this shell command in the foreground, not in the background, and wait until it ends: {LongCommand}";
    private const string QuestionPrompt =
        "Use your question tool to ask me which colour I want, with exactly these three options in this order: red, green, blue. "
        + "Don't choose yourself. After my answer, reply with only the colour I chose.";
    private const string PlanPrompt =
        "Use your task list to track exactly these three steps: (1) create notes.txt with alpha, (2) change alpha to beta in notes.txt, "
        + "(3) read notes.txt back. Mark each step in progress when you start it and completed when you finish it. Do not ask questions.";

    public static readonly IReadOnlyDictionary<string, Func<Probe, Task>> All = new Dictionary<string, Func<Probe, Task>>
    {
        ["start"] = async p => await StartAsync(p),
        ["work"] = WorkAsync,
        ["cold"] = ColdAsync,
        ["plan"] = PlanAsync,
        ["hang-command"] = HangInCommandAsync,
        ["after-command"] = p => AfterKillAsync(p, "9-killed-while-working", "command"),
        ["hang-question"] = HangInQuestionAsync,
        ["after-question"] = p => AfterKillAsync(p, "10-killed-while-asking", "question")
    };

    private static Task<AcpAgentInfo> InitializeAsync(Probe p) =>
        p.Client.InitializeAsync("cloud-agent-probe", "0.1").WaitAsync(CallTimeout);

    private static async Task<string?> StartAsync(Probe p)
    {
        string? sessionId = null;
        await p.ScenarioAsync("1-start", async () =>
        {
            var info = await InitializeAsync(p);
            Require(info.CanLoadSession, "The tool can't load sessions.");
            sessionId = await p.NewSessionAsync();
            return $"{info.Name} {info.Version}, images {info.AcceptsImages}";
        });
        return sessionId;
    }

    /// <summary>Scenarios 1 to 7 and 11 in one session.</summary>
    private static async Task WorkAsync(Probe p)
    {
        if (await StartAsync(p) is not { } id)
            return;
        var prompts = new List<string>();
        var firstAnswer = "";
        var begin = p.Mark();

        Task<Turn> TurnAsync(string prompt)
        {
            prompts.Add(prompt);
            return p.TurnAsync(id, prompt);
        }

        await p.ScenarioAsync("2-text", async () =>
        {
            var turn = await TurnAsync(
                $"Remember the code word {CodeWord} for later, but don't mention it now. Without using tools, answer with: "
                + "a Markdown heading, a table with two columns and two rows, and a short C# code block.");
            firstAnswer = turn.Text;
            var pieces = turn.Updates.Count(u => u.Kind == "agent_message_chunk");
            Require(turn.Stop == "end_turn", $"Stopped with {turn.Stop}");
            Require(pieces > 1, "The text came in one piece.");
            Require(turn.Text.Contains('#') && turn.Text.Contains("|") && turn.Text.Contains("```"), "Heading, table or code is missing.");
            return $"{pieces} pieces, {turn.Updates.Count(u => u.Kind == "agent_thought_chunk")} thought pieces";
        });

        await p.ScenarioAsync("3-edit", async () =>
        {
            var turn = await TurnAsync(
                "Create the file notes.txt in the current directory with exactly three lines: alpha, beta, gamma. "
                + "Then, as a second and separate edit with your edit tool, change the line beta to delta.");
            var diffs = Diffs(turn.Updates);
            var file = (await File.ReadAllTextAsync(Path.Combine(p.Workspace, "notes.txt"))).ReplaceLineEndings("\n").Trim();
            Require(file == "alpha\ndelta\ngamma", $"The file contains: {file}");
            Require(diffs.Any(d => d.Old?.Contains("beta") == true && d.New.Contains("delta")), $"No diff from beta to delta among {diffs.Count}.");
            return $"{diffs.Count} diffs, permission requests: {p.User.PermissionRequests}";
        });

        await p.ScenarioAsync("4-command", async () =>
        {
            var turn = await TurnAsync("Run this shell command: id && uname -m");
            var calls = turn.Updates.Where(u => u.Kind is "tool_call" or "tool_call_update").Select(u => u.Content.GetRawText()).ToList();
            Require(calls.Any(c => c.Contains("uname -m")), "The command is not in a tool call.");
            Require(calls.Any(c => c.Contains("uid=1000")), "The output is not in a tool call.");
            Require(p.User.PermissionRequests == 0, $"{p.User.PermissionRequests} permission requests arrived.");
            return "non-root, no permission request";
        });

        await p.ScenarioAsync("5-image", async () =>
        {
            const string question = "Which number does this picture show? Answer with the digits only, without using tools.";
            prompts.Add(question);
            var turn = await p.TurnAsync(id, [AcpContent.Text(question), AcpContent.Image(NumberPicture(), "image/png")]);
            Require(turn.Text.Contains("4729"), $"Answer: {turn.Text}");
            return "read 4729";
        });

        await p.ScenarioAsync("6-question", async () =>
        {
            var turn = await TurnAsync(QuestionPrompt);
            Require(p.User.Questions.Count == 1, $"{p.User.Questions.Count} questions arrived. Answer: {turn.Text}");
            var fields = p.User.Questions[0].GetProperty("requestedSchema").GetProperty("properties").EnumerateObject()
                .Select(f => $"{f.Name}[{string.Join(",", ProbeUser.Choices(f.Value))}]");
            Require(turn.Text.Contains("green", StringComparison.OrdinalIgnoreCase), $"Answer: {turn.Text}");
            return $"fields: {string.Join(" ", fields)}";
        });

        await p.ScenarioAsync("7-cancel", async () =>
        {
            var mark = p.Mark();
            var turn = TurnAsync(LongCommandPrompt);
            await p.ToolCallStartedAsync(mark);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await p.Client.CancelAsync(id);
            var stop = (await turn).Stop;
            var seconds = clock.Elapsed.TotalSeconds;
            Require(stop == "cancelled", $"Stopped with {stop}");
            var next = await TurnAsync("Reply with the single word ready.");
            Require(next.Text.Contains("ready", StringComparison.OrdinalIgnoreCase), $"Next answer: {next.Text}");
            return $"cancelled after {seconds:0.0} s";
        });

        await p.ScenarioAsync("11-usage", () => UsageAsync(p));

        p.Save("work", new SavedSession(id, prompts, firstAnswer, ToolCalls(p.Since(begin))));
    }

    private static async Task<string> UsageAsync(Probe p)
    {
        var context = p.Since(0).LastOrDefault(u => u.Kind == "usage_update")?.Content;
        var text = context is { } c ? $"context {c.GetProperty("used")}/{c.GetProperty("size")}" : "no context usage";
        if (p.Tool.Name != "claude")
            return text;

        var pushed = p.Notifications.LastOrDefault(n => n.Method == "quota/status_update").Parameters;
        var asked = await p.Client.RequestAsync("quota/status", new JsonObject()).WaitAsync(CallTimeout);
        static string Meters(JsonElement status) => status.ValueKind != JsonValueKind.Object ? "nothing" : string.Join(", ",
            status.GetProperty("pools").EnumerateArray()
                .Where(pool => pool.TryGetProperty("meters", out _))
                .SelectMany(pool => pool.GetProperty("meters").EnumerateArray())
                .Select(m => $"{m.GetProperty("meterId")}={(m.TryGetProperty("usedPercent", out var u) ? u.ToString() + "%" : "?")}"));
        text += $"; pushed: {Meters(pushed)}; asked: {Meters(asked)}";
        Require(text.Contains("five_hour=") && text.Contains("seven_day="), $"The 5-hour or 7-day value is missing: {text}");
        return text;
    }

    /// <summary>Records a task in which the agent keeps and updates its task list.</summary>
    private static Task PlanAsync(Probe p) => p.ScenarioAsync("12-plan", async () =>
    {
        await InitializeAsync(p);
        var id = await p.NewSessionAsync();
        var turn = await p.TurnAsync(id, PlanPrompt);
        var plans = turn.Updates.Where(u => u.Kind is "plan" or "plan_update" or "plan_removed").ToList();
        Require(plans.Count >= 2, $"{plans.Count} plan updates arrived: {string.Join(" ", turn.Updates.Select(u => u.Kind).Distinct())}");
        var todoCalls = turn.Updates.Where(u => u.Kind is "tool_call" or "tool_call_update"
            && u.Content.GetRawText().Contains("TodoWrite", StringComparison.OrdinalIgnoreCase))
            .Select(u => u.Kind).Distinct().ToList();
        var last = plans[^1].Content.GetRawText();
        return $"{plans.Count} plan updates, {todoCalls.Count} todo tool updates, last: {last[..Math.Min(200, last.Length)]}";
    });

    /// <summary>Scenario 8, in a new container on the same drive.</summary>
    private static Task ColdAsync(Probe p) => p.ScenarioAsync("8-cold", async () =>
    {
        var saved = p.Restore("work");
        await InitializeAsync(p);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var loaded = await p.Client.LoadSessionAsync(saved.SessionId, p.Workspace).WaitAsync(CallTimeout);
        var seconds = clock.Elapsed.TotalSeconds;

        var history = p.Since(0);
        var asked = TextOf(history, "user_message_chunk");
        var missing = saved.Prompts.Where(prompt => !asked.Contains(prompt)).ToList();
        Require(missing.Count == 0, $"{missing.Count} of {saved.Prompts.Count} prompts are missing, first: {missing.FirstOrDefault()}");
        Require(TextOf(history, "agent_message_chunk").Contains(saved.FirstAnswer.Trim()), "The first answer is not in the history.");
        var calls = ToolCalls(history);
        Require(calls == saved.ToolCalls, $"{calls} of {saved.ToolCalls} tool calls are in the history.");

        if (p.Tool.YoloMode is { } yolo)
        {
            var mode = loaded.GetProperty("modes").GetProperty("currentModeId").GetString();
            Require(mode == yolo, $"The mode is {mode}.");
        }

        var turn = await p.TurnAsync(saved.SessionId,
            "What was the code word I asked you to remember? And run the shell command: cat notes.txt && touch cold.txt. "
            + "Reply with the code word and the second line of the file.");
        Require(turn.Text.Contains(CodeWord) && turn.Text.Contains("delta"), $"Answer: {turn.Text}");
        Require(File.Exists(Path.Combine(p.Workspace, "cold.txt")), "The command did not run.");
        Require(p.User.PermissionRequests == 0, $"{p.User.PermissionRequests} permission requests arrived.");

        var images = history.Count(u => u.Kind == "user_message_chunk" && u.Content.GetProperty("content").GetProperty("type").GetString() == "image");
        return $"loaded in {seconds:0.0} s, {history.Count} updates, {calls} tool calls, {Diffs(history).Count} diffs, {images} images, "
            + $"questions asked again: {p.User.Questions.Count}";
    });

    private static async Task HangInCommandAsync(Probe p)
    {
        await InitializeAsync(p);
        var id = await p.NewSessionAsync();
        p.Save("command", new SavedSession(id, [LongCommandPrompt], "", 1));
        var mark = p.Mark();
        var turn = p.TurnAsync(id, LongCommandPrompt);
        await p.ToolCallStartedAsync(mark);
        Console.WriteLine("READY");
        await turn; // The container is removed while this waits.
    }

    private static async Task HangInQuestionAsync(Probe p)
    {
        await InitializeAsync(p);
        var id = await p.NewSessionAsync();
        p.Save("question", new SavedSession(id, [QuestionPrompt], "", 1));
        p.User.LeaveOpen = () => Console.WriteLine("READY");
        await p.TurnAsync(id, QuestionPrompt);
    }

    /// <summary>Scenarios 9 and 10: what is left of a session whose container was removed in the middle of a turn.</summary>
    private static Task AfterKillAsync(Probe p, string scenario, string saved) => p.ScenarioAsync(scenario, async () =>
    {
        var session = p.Restore(saved);
        await InitializeAsync(p);
        await p.Client.LoadSessionAsync(session.SessionId, p.Workspace).WaitAsync(CallTimeout);
        await Task.Delay(TimeSpan.FromSeconds(5)); // Time for the tool to go on, or to ask again, by itself.

        var history = p.Since(0);
        var kinds = string.Join(" ", history
            .Where(u => u.Kind is "user_message_chunk" or "agent_message_chunk" or "tool_call" or "tool_call_update")
            .Select(u => u.Kind + (u.Content.TryGetProperty("status", out var s) ? $"={s}" : "")));
        Require(TextOf(history, "user_message_chunk").Contains(session.Prompts[0]), $"The prompt is not in the history: {kinds}");
        var askedAgain = p.User.Questions.Count;

        var turn = await p.TurnAsync(session.SessionId,
            "Don't run or ask anything now. In one sentence: what did I ask you to do before this message, and was it finished?");
        Require(turn.Stop == "end_turn" && turn.Text.Length > 0, $"Stopped with {turn.Stop}: {turn.Text}");
        return $"history: {kinds}; asked again: {askedAgain}; says: {turn.Text.ReplaceLineEndings(" ")}";
    });

    private static List<(string? Old, string New)> Diffs(IEnumerable<AcpUpdate> updates) => [.. updates
        .Where(u => u.Kind is "tool_call" or "tool_call_update"
            && u.Content.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
        .SelectMany(u => u.Content.GetProperty("content").EnumerateArray())
        .Where(c => c.GetProperty("type").GetString() == "diff")
        .Select(c => (c.TryGetProperty("oldText", out var old) ? old.GetString() : null, c.GetProperty("newText").GetString() ?? ""))
        .Distinct()];

    private static byte[] NumberPicture()
    {
        using var stream = typeof(Phases).Assembly.GetManifestResourceStream("number.png")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
