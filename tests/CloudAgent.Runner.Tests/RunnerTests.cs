using System.Text.Json.Nodes;
using CloudAgent.Contracts;
using static CloudAgent.Runner.Tests.RunnerProcess;

namespace CloudAgent.Runner.Tests;

// Several classes, because classes run at the same time.

public sealed class TurnTests
{
    [Fact]
    public async Task A_prompt_becomes_a_turn()
    {
        await using var runner = await RunnerProcess.StartAsync();
        var prompt = runner.Prompt("tool");

        var log = await runner.TurnsAsync(1);

        Assert.Equal(prompt, log.OfType<TurnStarted>().Single().Prompt);
        Assert.Equal([ToolState.Running, ToolState.Done], log.OfType<ToolCall>().Select(t => t.State));
        // How full the drive is can change at any time.
        Assert.Equal(new TurnEnded(TurnEnd.Done), log.Last(e => e is not DriveUsed));
        Assert.Equal(["small", "big"], log.OfType<Account>().Last().Models!.Select(m => m.Id));
        Assert.Contains("bypassPermissions", File.ReadAllText(Path.Combine(runner.Drive, "home/.claude/settings.json")));
    }

    [Fact]
    public async Task Prompts_run_one_after_the_other()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("count 5 50");
        runner.Prompt("tool");
        runner.Prompt("text");

        var log = await runner.TurnsAsync(3);

        Assert.Equal(["started", "ended", "started", "ended", "started", "ended"],
            log.Select(e => e is TurnStarted ? "started" : e is TurnEnded ? "ended" : null).OfType<string>());
        Assert.Equal(string.Concat(Enumerable.Range(0, 5).Concat(Enumerable.Range(0, 200)).Select(i => $"{i} ")), Text(log));
    }

    [Fact]
    public async Task Work_after_the_end_of_a_turn_arrives()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("late");

        var log = await runner.UntilAsync(r => r.Log.OfType<AgentText>().Any());
        Assert.Equal("one more thing", Text(log));
    }
}

public sealed class AnswerTests
{
    [Fact]
    public async Task A_question_waits_for_its_answer()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("question");
        await runner.UntilAsync(r => r.Log.OfType<Question>().Any());
        var question = runner.Log.OfType<Question>().Single();
        Assert.Equal(("Which one?", AskingState.Open), (question.Text, question.State));

        runner.Put(new InboxItem(0, InboxKind.Answer, Answer: new Answer(question.Id, [new FieldAnswer("choice", ["green"])])));

        Assert.Contains("""{"action":"accept","content":{"choice":"green"}}""", Text(await runner.TurnsAsync(1)));
    }

    [Fact]
    public async Task A_permission_request_can_be_answered_too()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("permission");
        await runner.UntilAsync(r => r.Log.OfType<Permission>().Any());

        runner.Put(new InboxItem(0, InboxKind.Answer,
            Answer: new Answer(runner.Log.OfType<Permission>().Single().Id, [new FieldAnswer("option", ["yes"])])));

        Assert.Contains("\"optionId\":\"yes\"", Text(await runner.TurnsAsync(1)));
    }

    [Fact]
    public async Task The_model_is_set_before_the_next_prompt()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Model = new ModelChoice("big"));
        runner.Prompt("model");
        await runner.TurnsAsync(1);
        runner.Put(new InboxItem(0, InboxKind.Model, Model: new ModelChoice("small", "high")));
        await Task.Delay(200);
        runner.Prompt("model");

        var log = await runner.TurnsAsync(2);
        Assert.Equal(["big low", "small high"], log.OfType<AgentText>().Select(t => t.Text));
        Assert.Contains(new SessionChanged(Model: "small"), log);
    }
}

public sealed class EndOfTurnTests
{
    [Fact]
    public async Task Stop_ends_a_turn_but_not_the_next_one()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("slow");
        await runner.UntilAsync(r => r.Draft.OfType<AgentText>().Any());
        runner.Put(new InboxItem(0, InboxKind.Stop, Turn: 1));
        Assert.Equal(TurnEnd.Cancelled, (await runner.TurnsAsync(1)).OfType<TurnEnded>().Single().Reason);

        runner.Prompt("count 10 50");
        await runner.UntilAsync(r => r.Log.OfType<TurnStarted>().Count() == 2);
        runner.Put(new InboxItem(0, InboxKind.Stop, Turn: 1));
        Assert.Equal(TurnEnd.Done, (await runner.TurnsAsync(2)).OfType<TurnEnded>().Last().Reason);
    }

    [Theory, InlineData("crash", TurnEnd.Failed), InlineData("login", TurnEnd.LoginExpired), InlineData("limit", TurnEnd.LimitReached)]
    public async Task A_failed_turn_says_why_and_the_next_one_works(string what, TurnEnd reason)
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt(what);
        runner.Prompt("tool");

        var ends = (await runner.TurnsAsync(2)).OfType<TurnEnded>().ToList();
        Assert.Equal([reason, TurnEnd.Done], ends.Select(e => e.Reason));
        Assert.NotNull(ends[0].Detail);
    }

    [Fact]
    public async Task A_withdrawn_prompt_never_reaches_the_agent()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Withdrawn.Add(r.Prompt("text").Id));
        await runner.UntilAsync(r => r.Log.OfType<TurnStarted>().Any());
        runner.Prompt("tool");

        Assert.Equal("", Text(await runner.TurnsAsync(1)));
    }
}

public sealed class StubbornAgentTests
{
    [Fact]
    public async Task An_agent_that_does_not_stop_is_started_again()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("stubborn");
        await runner.UntilAsync(r => r.Log.OfType<ToolCall>().Any());
        runner.Put(new InboxItem(0, InboxKind.Stop, Turn: 1));

        var log = await runner.TurnsAsync(1);
        Assert.Equal(ToolState.Cancelled, log.OfType<ToolCall>().Last().State);
        Assert.Equal(TurnEnd.Cancelled, log.OfType<TurnEnded>().Single().Reason);

        runner.Prompt("tool");
        Assert.Equal(TurnEnd.Done, (await runner.TurnsAsync(2)).OfType<TurnEnded>().Last().Reason);
    }
}

public sealed class LostConnectionTests
{
    [Fact]
    public async Task Nothing_is_lost_or_doubled_while_the_api_is_away()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("count 60 50");
        await runner.UntilAsync(r => r.Draft.OfType<AgentText>().Any());

        runner.LoseAnswers(3);
        await Task.Delay(500);
        runner.Away = true;
        await Task.Delay(4000);
        runner.Away = false;

        var log = await runner.TurnsAsync(1);
        Assert.Equal(string.Concat(Enumerable.Range(0, 60).Select(i => $"{i} ")), Text(log));
        Assert.Single(log.OfType<TurnStarted>());
        Assert.Single(log.OfType<TurnEnded>());
    }

    [Fact]
    public async Task A_new_runner_goes_on_with_the_session_and_drops_the_repeated_history()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("tool");
        await runner.TurnsAsync(1);
        await runner.KillAsync();

        runner.StartProcess();
        runner.Prompt("count 3 1");
        var log = await runner.TurnsAsync(2);

        Assert.Equal(2, runner.Starts.Distinct().Count());
        Assert.Equal("0 1 2 ", Text(log));
    }

    [Fact]
    public async Task On_shutdown_the_open_turn_is_closed_and_sent()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("count 1000 20");
        await runner.UntilAsync(r => r.Draft.OfType<AgentText>().Any());

        Assert.Equal(0, await runner.EndAsync());

        Assert.StartsWith("0 1 2", Text(runner.Log));
        Assert.Equal(new TurnEnded(TurnEnd.Interrupted), runner.Log[^1]);
    }
}

public sealed class AccessTests
{
    [Fact]
    public async Task The_key_is_out_of_reach_for_the_agent()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("spy");
        runner.Prompt("secret");

        var spied = Text(await runner.TurnsAsync(1)).Split('\n');
        Assert.Contains("SESSION_ID", spied);
        Assert.DoesNotContain("RUNNER_KEY", spied);
        Assert.Contains("environ: closed", spied);
        Assert.Contains("mem: closed", spied);

        // The agent has its own token, but the chat doesn't show it. Neither does the record of its messages.
        Assert.EndsWith("[hidden]", Text(await runner.TurnsAsync(2)));
        await runner.EndAsync();
        Assert.DoesNotContain(RunnerProcess.AgentToken, File.ReadAllText(Path.Combine(runner.Drive, ".cloud-agent/acp.jsonl")));
    }

    [Fact]
    public async Task The_agent_gets_the_login_of_the_api_and_the_chat_does_not_show_it()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Login = [new Variable("ANTHROPIC_API_KEY", "key-of-somebody")]);
        runner.Prompt("logins");
        runner.Prompt("say My key is key-of-somebody");

        var texts = (await runner.TurnsAsync(2)).OfType<AgentText>().Select(t => t.Text).ToList();
        Assert.Equal("ANTHROPIC_API_KEY=key-of-somebody", string.Concat(texts[0].Reverse()));
        Assert.Equal("My key is [hidden]", texts[1]);
        await runner.EndAsync();
        foreach (var file in Directory.EnumerateFiles(runner.Drive, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("key-of-somebody", File.ReadAllText(file));
    }

    [Fact]
    public async Task With_an_older_api_the_agent_waits_for_its_login()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Login = null);
        runner.Prompt("logins");
        await runner.UntilAsync(r => r.Starts.Count >= 2);
        Assert.Empty(runner.Log);

        runner.Login = [new Variable("ANTHROPIC_API_KEY", "key-of-somebody")];
        Assert.Equal("ANTHROPIC_API_KEY=key-of-somebody", string.Concat(RunnerProcess.Text(await runner.TurnsAsync(1)).Reverse()));
        // For the API it is one start, so nothing counts as interrupted.
        Assert.Single(runner.Starts.Distinct());
    }

    [Fact]
    public async Task Only_the_api_may_call_the_runner()
    {
        await using var runner = await RunnerProcess.StartAsync();
        await runner.UntilAsync(r => r.LookAsync().Result == 204);

        using var stranger = new HttpClient();
        Assert.Equal(401, (int)(await stranger.PostAsync($"{runner.Address}{Routes.Look}", null)).StatusCode);
    }
}

public sealed class SettingsTests
{
    private const string Token = "to\"ken\\of-the-person";
    private const string Header = "Bearer abcdefgh";

    [Fact]
    public async Task The_agent_knows_its_machine_and_gets_servers_and_variables()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Settings = new UserSettings("Short answers.",
        [
            new McpServer("github", McpTransport.Http, "https://example.com/mcp", [new Variable("Authorization", Header)]),
            new McpServer("files", McpTransport.Stdio, "npx -y 'my files' \"\"")
        ], [new Variable("MY_TOKEN", Token), new Variable("HOME", "/elsewhere")]));
        runner.Prompt("setup");
        runner.Prompt("leak");

        var texts = (await runner.TurnsAsync(2)).OfType<AgentText>().Select(t => t.Text).ToList();
        Assert.Equal("""
            [{"type":"http","name":"github","url":"https://example.com/mcp","headers":[{"name":"Authorization","value":"Bearer abcdefgh"}]},
            {"name":"files","command":"npx","args":["-y","my files",""],"env":[]}]
            """.ReplaceLineEndings("") + $" {Token}", string.Concat(texts[0].Reverse()));

        // Neither the chat nor the record on the drive has a value.
        Assert.Contains("\"value\":\"[hidden]\"", texts[1]);
        Assert.EndsWith(" [hidden]", texts[1]);
        await runner.EndAsync();
        var record = File.ReadAllText(Path.Combine(runner.Drive, ".cloud-agent/acp.jsonl"));
        Assert.Contains("mcpServers", record);
        Assert.DoesNotContain(Header, record);

        var rules = Path.Combine(runner.Drive, "home/.claude/rules");
        Assert.Equal("Short answers.", File.ReadAllText(Path.Combine(rules, "cloud-agent-instructions.md")));
        var machine = File.ReadAllText(Path.Combine(rules, "cloud-agent-machine.md"));
        foreach (var fact in new[] { "At most 2 CPUs and 1.5 GB memory", "with 7 GB", "no root", $"{runner.Drive}/workspace", "`MY_TOKEN`", "`github`, `files`", "`/model`" })
            Assert.Contains(fact, machine);
        Assert.DoesNotContain(Token, machine);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(runner.Drive, "workspace")));
    }

    [Fact]
    public async Task A_token_is_hidden_without_its_header_too_and_a_plain_value_is_not()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Settings = new UserSettings("",
        [
            new McpServer("github", McpTransport.Http, "https://example.com/mcp",
                [new Variable("Authorization", Header, PassedAs: "MY_TOKEN"), new Variable("X-Toolsets", "repos,issues", IsPlain: true)],
                Instructions: "Ask before you push.")
        ], [new Variable("MY_TOKEN", Header[7..])]));
        runner.Prompt("leak");

        var text = (await runner.TurnsAsync(1)).OfType<AgentText>().Single().Text;
        Assert.DoesNotContain(Header[7..], text);
        Assert.EndsWith(" [hidden]", text);
        Assert.Contains("repos,issues", text);
    }

    [Fact]
    public async Task What_the_agent_should_know_about_its_servers_is_in_its_system_prompt_also_after_a_restart()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.Settings = new UserSettings("",
        [
            new McpServer("github", McpTransport.Http, "https://example.com/mcp", Instructions: "Ask before you push.\n"),
            new McpServer("files", McpTransport.Stdio, "npx -y files"),
            new McpServer("grafana", McpTransport.Stdio, "uvx grafana", Instructions: "Only for reading.")
        ], []));
        runner.Prompt("system");
        runner.Prompt("crash");
        runner.Prompt("system");

        var texts = (await runner.TurnsAsync(3)).OfType<AgentText>().Select(t => JsonNode.Parse(t.Text)!["systemPrompt"]!["append"]!.GetValue<string>());
        const string expected = "# MCP server `github`\n\nAsk before you push.\n\n# MCP server `grafana`\n\nOnly for reading.";
        Assert.Equal([expected, expected], texts);
    }

    [Fact]
    public async Task OpenCode_gets_one_model_and_reads_the_rules_from_files()
    {
        await using var runner = await RunnerProcess.StartAsync(r =>
        {
            r.Agent = "opencode";
            r.Login = [new("COMMANDCODE_API_KEY", RunnerProcess.AgentToken)];
            r.Settings = new UserSettings("Be brief.",
                [new McpServer("github", McpTransport.Http, "https://example.com/mcp", Instructions: "Ask before you push.")], []);
        });
        runner.Prompt("say hello");
        await runner.TurnsAsync(1);

        var folder = Path.Combine(runner.Drive, "home", ".config", "opencode");
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "opencode.json")))!;
        const string model = "command-code/deepseek/deepseek-v4.1-flash";
        Assert.Equal(model, (string?)settings["model"]);
        Assert.Equal([("title", model), ("summary", model), ("compaction", model)],
            settings["agents"]!.AsObject().Select(a => (a.Key, (string)a.Value!["model"]!)));
        // Without this, it offers everything the key can pay for.
        Assert.Equal([("*", "deny"), ("command-code", "allow")],
            settings["policies"]!.AsArray().Select(p => ((string)p!["resource"]!, (string)p["effect"]!)));
        var rules = settings["instructions"]!.AsArray().Select(f => File.ReadAllText((string)f!)).ToList();
        Assert.Equal(2, rules.Count);
        Assert.StartsWith("# Your machine", rules[0]);
        Assert.EndsWith("# MCP server `github`\n\nAsk before you push.\n", rules[0]);
        Assert.Equal("Be brief.", rules[1]);
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(runner.Drive, "home"), "*", SearchOption.AllDirectories),
            f => File.ReadAllText(f).Contains(RunnerProcess.AgentToken));
    }

    [Fact]
    public async Task OpenCode_gets_the_configuration_of_the_operator_and_its_keys_stay_out_of_the_chat()
    {
        const string configuration = """
            {
              // As in a file of OpenCode.
              "model": "mine/big",
              "providers": { "mine": { "settings": { "apiKey": "key-of-the-provider", "baseURL": "https://llm.example.com" } } },
              "mcp": { "servers": { "x": { "headers": { "X-Auth": "Bearer token-of-a-server" } } } },
            }
            """;
        await using var runner = await RunnerProcess.StartAsync(r =>
            (r.Agent, r.Login) = ("opencode", [new("OPENCODE_CONFIG_CONTENT", configuration)]));
        runner.Prompt("say key-of-the-provider, token-of-a-server, https://llm.example.com");
        var log = await runner.TurnsAsync(1);

        Assert.Equal("[hidden], [hidden], https://llm.example.com", Text(log));
        var settings = await SettingsAsync(runner);
        Assert.Equal(["mine/big", "mine/big", "mine/big"], settings["agents"]!.AsObject().Select(a => (string)a.Value!["model"]!));
        // The rest is left to the configuration, and the keys are not on the drive.
        Assert.Null(settings["model"] ?? settings["providers"] ?? settings["policies"]);
        Assert.DoesNotContain("key-of-the-provider", settings.ToJsonString());
    }

    [Fact]
    public async Task OpenCode_may_use_no_provider_with_a_broken_configuration()
    {
        await using var runner = await RunnerProcess.StartAsync(r =>
            (r.Agent, r.Login) = ("opencode", [new("OPENCODE_CONFIG_CONTENT", "{ not json")]));
        runner.Prompt("say hello");
        await runner.TurnsAsync(1);

        var policy = Assert.Single((await SettingsAsync(runner))["policies"]!.AsArray())!;
        Assert.Equal(("*", "deny"), ((string)policy["resource"]!, (string)policy["effect"]!));
    }

    private static async Task<JsonNode> SettingsAsync(RunnerProcess runner) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runner.Drive, "home", ".config", "opencode", "opencode.json")))!;
}

public sealed class PictureTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static async Task<string> WorkspaceAsync(RunnerProcess runner)
    {
        var workspace = Path.Combine(runner.Drive, "workspace");
        await runner.UntilAsync(r => r.LookAsync().Result == 204 && Directory.Exists(workspace));
        return workspace;
    }

    [Fact]
    public async Task A_picture_of_a_tool_is_stored()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("picture");

        var log = await runner.TurnsAsync(1);
        var call = log.OfType<ToolCall>().Last(c => c.Pictures is { Count: > 0 });
        var picture = Assert.Single(call.Pictures!);
        Assert.Equal(Png, runner.Files[picture.File]);
        Assert.Equal("image/png", runner.PictureTypes[picture.File]);
    }

    [Fact]
    public async Task Pictures_in_a_text_are_stored()
    {
        await using var runner = await RunnerProcess.StartAsync();
        var workspace = await WorkspaceAsync(runner);
        File.WriteAllBytes(Path.Combine(workspace, "my plot.png"), Png);
        var full = Path.Combine(workspace, "plot.png");
        File.WriteAllBytes(full, Png);

        var urls = new[] { "my%20plot.png", full, $"file://{full}" };
        for (var i = 0; i < urls.Length; i++)
        {
            runner.Prompt($"say ![plot]({urls[i]})");
            var log = await runner.TurnsAsync(i + 1);
            var text = log.OfType<AgentText>().Last();
            var picture = Assert.Single(text.Pictures!);
            Assert.Equal(urls[i], picture.Source);
            Assert.Equal(Png, runner.Files[picture.File]);
            Assert.Equal("image/png", runner.PictureTypes[picture.File]);
        }
    }

    [Fact]
    public async Task Pictures_outside_or_unsupported_are_not_stored()
    {
        await using var runner = await RunnerProcess.StartAsync();
        var workspace = await WorkspaceAsync(runner);
        var outside = Path.Combine(runner.Drive, "secret.png");
        File.WriteAllBytes(outside, Png);
        File.WriteAllBytes(Path.Combine(workspace, "plot.svg"), "<svg/>"u8.ToArray());
        File.CreateSymbolicLink(Path.Combine(workspace, "link.png"), outside);

        runner.Prompt($"""
            say ![a](../secret.png) ![b]({outside}) ![c](link.png) ![d](plot.svg) ![e](missing.png) ![f](https://example.com/plot.png)
            """);
        var log = await runner.TurnsAsync(1);

        Assert.Null(Assert.Single(log.OfType<AgentText>()).Pictures);
        Assert.Empty(runner.Files);
    }

    [Fact]
    public async Task A_refused_picture_does_not_end_the_turn()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.RefusePictures = true);
        var workspace = await WorkspaceAsync(runner);
        File.WriteAllBytes(Path.Combine(workspace, "plot.png"), Png);

        runner.Prompt("picture");
        var log = await runner.TurnsAsync(1);
        Assert.Equal(TurnEnd.Done, log.OfType<TurnEnded>().Last().Reason);
        Assert.Null(log.OfType<ToolCall>().Last().Pictures);

        runner.Prompt("say ![plot](plot.png)");
        log = await runner.TurnsAsync(2);
        Assert.Equal(TurnEnd.Done, log.OfType<TurnEnded>().Last().Reason);
        Assert.Null(log.OfType<AgentText>().Last().Pictures);
        Assert.Empty(runner.Files);
    }

    [Fact]
    public async Task A_picture_is_sent_again_after_a_transient_failure()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.FailPictureOnce = true);
        runner.Prompt("picture");

        var log = await runner.TurnsAsync(1);
        var call = log.OfType<ToolCall>().Last(c => c.Pictures is { Count: > 0 });
        var picture = Assert.Single(call.Pictures!);
        Assert.Equal(Png, runner.Files[picture.File]);
        Assert.Equal("image/png", runner.PictureTypes[picture.File]);
    }

    [Fact]
    public async Task A_refused_picture_leaves_the_others_of_a_call()
    {
        await using var runner = await RunnerProcess.StartAsync(r => r.RefusePictureContent = [1, 2, 3]);
        runner.Prompt("pictures");

        var log = await runner.TurnsAsync(1);
        Assert.Equal(TurnEnd.Done, log.OfType<TurnEnded>().Last().Reason);
        var call = log.OfType<ToolCall>().Last();
        var picture = Assert.Single(call.Pictures!);
        Assert.Equal(Png, runner.Files[picture.File]);
        Assert.Single(runner.Files);
    }

    [Fact]
    public async Task Pictures_in_a_text_are_distinct_and_at_most_ten()
    {
        await using var runner = await RunnerProcess.StartAsync();
        var workspace = await WorkspaceAsync(runner);
        for (var i = 0; i < 11; i++)
            File.WriteAllBytes(Path.Combine(workspace, $"{i}.png"), Png);

        runner.Prompt("say ![a](0.png) ![a](0.png)");
        var log = await runner.TurnsAsync(1);
        Assert.Single(Assert.Single(log.OfType<AgentText>()).Pictures!);
        Assert.Single(runner.Files);

        runner.Prompt("say " + string.Join(' ', Enumerable.Range(0, 11).Select(i => $"![p{i}]({i}.png)")));
        log = await runner.TurnsAsync(2);
        Assert.Equal(10, log.OfType<AgentText>().Last().Pictures!.Count);
        Assert.Equal(11, runner.Files.Count);
    }

    [Fact]
    public async Task A_picture_over_the_limit_in_a_text_is_left_out()
    {
        await using var runner = await RunnerProcess.StartAsync();
        var workspace = await WorkspaceAsync(runner);
        using (var file = File.Create(Path.Combine(workspace, "large.png")))
            file.SetLength(Picture.MostBytes + 1);

        runner.Prompt("say ![large](large.png)");
        var log = await runner.TurnsAsync(1);
        Assert.Null(Assert.Single(log.OfType<AgentText>()).Pictures);
        Assert.Empty(runner.Files);
    }

    [Fact]
    public async Task Pictures_in_a_thought_are_left_alone()
    {
        await using var runner = await RunnerProcess.StartAsync();
        var workspace = await WorkspaceAsync(runner);
        File.WriteAllBytes(Path.Combine(workspace, "plot.png"), Png);

        runner.Prompt("thought");
        var log = await runner.TurnsAsync(1);
        Assert.Equal("![plot](plot.png)", Assert.Single(log.OfType<AgentThought>()).Text);
        Assert.Empty(runner.Files);
    }

    [Fact]
    public async Task A_broken_text_does_not_end_the_turn_or_the_runner()
    {
        await using var runner = await RunnerProcess.StartAsync();
        runner.Prompt("say " + new string('>', 10_000) + " x");
        runner.Prompt("tool");

        var log = await runner.TurnsAsync(2);
        Assert.Equal([TurnEnd.Done, TurnEnd.Done], log.OfType<TurnEnded>().Select(e => e.Reason));
    }
}
