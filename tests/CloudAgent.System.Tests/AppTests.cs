using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static CloudAgent.TestHost.TestSession;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>The list, the header, and everything somebody can do in a chat.</summary>
public sealed class AppTests(WithoutRunners fixture) : PageTests, IClassFixture<WithoutRunners>
{
    private readonly Installation _system = fixture.System;

    private async Task<IPage> OpenAsync(string user, string path = "", bool phone = false, ColorScheme colors = ColorScheme.Light) =>
        await OpenPageAsync($"{_system.Address}/{path}", user, phone: phone, colors: colors);

    private static Question Ask(string id) => new(id, "Should I make the test file smaller too?",
        [new AskingField("size", "", [new Choice("50", "Yes, 50 MB"), new Choice("200", "No, keep it")], false, true)], AskingState.Open);

    private static ILocator Rows(IPage page, string group) =>
        page.Locator(".list section").Filter(new() { HasText = group }).GetByRole(AriaRole.Link);

    [Fact]
    public async Task The_list_shows_live_what_needs_somebody()
    {
        var user = $"user-{Guid.NewGuid():N}";
        var asking = await _system.NewSessionAsync("Fix the upload test", user);
        var working = await _system.NewSessionAsync("Compare backups", user);
        var page = await OpenAsync(user);
        await Expect(page.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);

        await asking.BeginTurnAsync();
        await working.BeginTurnAsync();
        await Expect(Rows(page, "Working")).ToHaveCountAsync(2);
        await working.SendAsync(working.Batch() with
        {
            Draft = [new Entry(1, "text", new AgentText("m1", "## The *prices*\nare there").ToJson())]
        });
        await asking.SendAsync(Event(1, Ask("q1")));

        await Expect(Rows(page, "Needs you")).ToContainTextAsync(["Fix the upload test"]);
        await Expect(Rows(page, "Needs you")).ToContainTextAsync(["Should I make the test file smaller too?"]);
        await Expect(Rows(page, "Working")).ToContainTextAsync(["Compare backups"]);
        await Expect(Rows(page, "Working")).ToContainTextAsync(["The prices"]);
    }

    [Fact]
    public async Task The_title_says_how_many_sessions_need_you()
    {
        var session = await _system.NewSessionAsync("Fix the upload test");
        var page = await OpenAsync(session.User);
        await Expect(page.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(1);
        await Expect(page).ToHaveTitleAsync("Cloud Agent");

        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, Ask("q1")));
        await Expect(Rows(page, "Needs you")).ToContainTextAsync(["Should I make the test file smaller too?"]);
        await Expect(page).ToHaveTitleAsync("(1) Cloud Agent");

        // Asleep with an open question still needs somebody.
        await session.SqlAsync("update sessions set awake = false, runner_start = null where id = $1");
        await session.SqlAsync("select pg_notify('session', $1::text)");
        await Expect(page.Locator(".list .dot")).ToHaveAttributeAsync("aria-label", "Asleep");
        await Expect(page).ToHaveTitleAsync("(1) Cloud Agent");

        // Answering and reading it takes the brackets away again.
        await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Answers, session.Id),
            new Answer("q1", [new FieldAnswer("size", ["50"])]));
        await session.BrowserAsync(HttpMethod.Put, Routes.For(Routes.Seen, session.Id), new Seen((await session.InfoAsync()).LastSeq));
        await Expect(Rows(page, "Needs you")).ToHaveCountAsync(0);
        await Expect(page).ToHaveTitleAsync("Cloud Agent");

        // The session on the screen doesn't count only because it has unread news.
        var shown = await _system.NewSessionAsync("Compare backups", session.User);
        await shown.BeginTurnAsync();
        await shown.SendAsync(Event(1, new AgentText("m1", "Done")), Event(1, new TurnEnded(TurnEnd.Done)));
        await Expect(Rows(page, "Needs you")).ToContainTextAsync(["Compare backups"]);
        await Expect(page).ToHaveTitleAsync("(1) Cloud Agent");

        await page.RouteAsync($"**/api/sessions/{shown.Id}/seen", route => route.FulfillAsync(new() { Status = 500 }));
        await page.GotoAsync($"{_system.Address}/s/{shown.Id}");
        await Expect(Rows(page, "Earlier")).ToContainTextAsync(["Compare backups"]);
        var unread = await shown.InfoAsync();
        Assert.True(unread.LastSeq > unread.SeenSeq);
        await Expect(page).ToHaveTitleAsync("Compare backups");
    }

    [Fact]
    public async Task What_was_read_on_one_device_is_not_new_on_another()
    {
        var session = await _system.NewSessionAsync("Compare backups");
        var second = await OpenAsync(session.User);
        await Expect(Rows(second, "Compare backups")).ToHaveCountAsync(1);

        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new AgentText("m1", "One")), Event(1, new TurnEnded(TurnEnd.Done)));
        await Expect(Rows(second, "Needs you")).ToHaveCountAsync(1);
        await Expect(second.Locator(".row.new")).ToHaveCountAsync(1);

        var first = await OpenAsync(session.User, $"s/{session.Id}");
        await Expect(first.Locator(".say")).ToHaveTextAsync("One");
        await Expect(first.Locator(".since")).ToHaveCountAsync(0);
        await Expect(Rows(second, "Earlier")).ToHaveCountAsync(1);
        await Expect(second.Locator(".row.new")).ToHaveCountAsync(0);
        await first.Context.CloseAsync();

        // While nobody looks. The chat then opens where somebody stopped.
        await session.SendAsync(Event(2, new TurnStarted(await session.PromptAsync("More"))), Event(2, new AgentText("m2", "Two")));
        await second.Locator(".row").ClickAsync();
        await Expect(second.Locator(".say")).ToHaveTextAsync(["One", "Two"]);
        await Expect(second.Locator(".since")).ToHaveCountAsync(1);
        Assert.True(await second.EvaluateAsync<bool>(
            "() => !!(document.querySelector('.since').compareDocumentPosition(document.querySelectorAll('.me')[1]) & 4)"));
    }

    [Fact]
    public async Task A_question_is_answered_on_one_device_and_closed_on_all()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, Ask("q1")));
        var first = await OpenAsync(session.User, $"s/{session.Id}");
        var second = await OpenAsync(session.User, $"s/{session.Id}", phone: true);
        foreach (var page in new[] { first, second })
            await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Waiting for you");

        await Expect(first.GetByText("Send answer")).ToBeDisabledAsync();
        await first.GetByText("Yes, 50 MB").ClickAsync();
        await first.GetByText("Send answer").ClickAsync();
        foreach (var page in new[] { first, second })
        {
            await Expect(page.Locator(".asked")).ToContainTextAsync("Yes, 50 MB");
            await Expect(page.Locator(".askcard")).ToHaveCountAsync(0);
        }
        Assert.Equal(["50"], (await session.InboxAsync()).Single().Answer!.Fields!.Single().Values);
    }

    [Fact]
    public async Task A_message_can_be_withdrawn_and_a_turn_stopped()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await page.GetByLabel("Message").FillAsync("Not that");
        await page.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(page.Locator(".me.wait")).ToHaveCountAsync(1);
        await Expect(page.GetByLabel("Message")).ToHaveValueAsync("");

        await page.GetByText("Withdraw").ClickAsync();
        await Expect(page.Locator(".me.wait")).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Button, new() { Name = "Stop" }).ClickAsync();
        await Steps.UntilAsync(async () => (await session.InboxAsync()).Any(i => i.Kind == InboxKind.Stop));
        await session.SendAsync(Event(1, new TurnEnded(TurnEnd.Cancelled)));
        await Expect(page.Locator(".ended")).ToHaveTextAsync("Stopped");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Stop" })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_chat_that_was_left_asks_for_nothing_any_more()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync([.. Enumerable.Range(1, 700).Select(i => Event(1, new AgentText($"m{i}", $"Text {i}")))]);
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await Expect(page.Locator(".say").Last).ToBeInViewportAsync();
        var problems = new List<string>();
        page.PageError += (_, error) => problems.Add(error);
        var (asked, goOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        await page.RouteAsync("**/events?before=*", async route =>
        {
            asked.TrySetResult();
            await goOn.Task;
            await route.ContinueAsync();
        });

        await page.Locator(".chat").EvaluateAsync("c => c.scrollTop = 0");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await page.GetByRole(AriaRole.Link, new() { Name = "New session" }).ClickAsync();
        await Expect(page.Locator(".chat")).ToHaveCountAsync(0);
        await page.RunAndWaitForResponseAsync(() => { goOn.SetResult(); return Task.CompletedTask; }, "**/events?before=*");
        await page.WaitForTimeoutAsync(500);
        Assert.Empty(problems);
    }

    [Fact]
    public async Task A_text_that_was_not_sent_is_still_there_later()
    {
        var session = await _system.NewSessionAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await page.GetByLabel("Message").FillAsync("Half a thought");
        await page.ReloadAsync();
        await Expect(page.GetByLabel("Message")).ToHaveValueAsync("Half a thought");

        // An open connection isn't cut by this, only the next one fails.
        await page.Context.SetOfflineAsync(true);
        await page.EvaluateAsync("dispatchEvent(new Event('online'))");
        await page.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("Not sent");
        await Expect(page.GetByLabel("Message")).ToHaveValueAsync("Half a thought");
        await Expect(page.Locator(".head").GetByRole(AriaRole.Status)).ToContainTextAsync("No connection");

        await page.Context.SetOfflineAsync(false);
        await Expect(page.Locator(".head").GetByRole(AriaRole.Status)).ToHaveTextAsync("Awake");
        await page.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(page.Locator(".me.wait .own").Last).ToHaveTextAsync("Half a thought");
        await Expect(page.GetByLabel("Message")).ToHaveValueAsync("");
    }

    [Theory]
    [InlineData(TurnEnd.Failed, "The agent reported an error"), InlineData(TurnEnd.LimitReached, "The limit of this subscription is used up")]
    [InlineData(TurnEnd.LoginExpired, "The agent is not logged in any more")]
    public async Task A_turn_that_went_wrong_says_why_and_can_be_tried_again(TurnEnd reason, string title)
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new TurnEnded(reason, "Details of the agent")));
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync(title);
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("Details of the agent");

        await page.GetByText("Try again").ClickAsync();
        await Expect(page.Locator(".me.wait .own")).ToHaveTextAsync("Continue.");
        await Expect(page.GetByText("Try again")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task The_theme_can_be_chosen_and_stays()
    {
        var page = await OpenAsync($"user-{Guid.NewGuid():N}", colors: ColorScheme.Light);
        await page.GetByRole(AriaRole.Button, new() { Name = "Dark mode" }).ClickAsync();
        await Expect(page.Locator("body")).ToHaveCSSAsync("background-color", "rgb(16, 16, 23)");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Light mode" })).ToBeVisibleAsync();

        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Light mode" })).ToBeVisibleAsync();
        Assert.Equal("rgb(16, 16, 23)", await page.EvaluateAsync<string>("() => getComputedStyle(document.body).backgroundColor"));
    }

    [Fact]
    public async Task Light_can_be_chosen_on_a_dark_device()
    {
        var page = await OpenAsync($"user-{Guid.NewGuid():N}", colors: ColorScheme.Dark);
        var toDark = page.GetByRole(AriaRole.Button, new() { Name = "Dark mode" });
        await page.GetByRole(AriaRole.Button, new() { Name = "Light mode" }).ClickAsync();
        await Expect(page.Locator("body")).ToHaveCSSAsync("background-color", "rgb(246, 247, 249)");
        await Expect(toDark).ToBeVisibleAsync();

        await page.ReloadAsync();
        await Expect(toDark).ToBeVisibleAsync();
        await Expect(page.Locator("body")).ToHaveCSSAsync("background-color", "rgb(246, 247, 249)");
    }

    [Fact]
    public async Task Without_a_choice_the_theme_follows_the_device()
    {
        var page = await OpenAsync($"user-{Guid.NewGuid():N}", colors: ColorScheme.Light);
        var body = page.Locator("body");
        var toDark = page.GetByRole(AriaRole.Button, new() { Name = "Dark mode" });
        var toLight = page.GetByRole(AriaRole.Button, new() { Name = "Light mode" });
        await Expect(toDark).ToBeVisibleAsync();

        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await Expect(toLight).ToBeVisibleAsync();
        await Expect(body).ToHaveCSSAsync("background-color", "rgb(16, 16, 23)");
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        await Expect(toDark).ToBeVisibleAsync();
        await Expect(body).ToHaveCSSAsync("background-color", "rgb(246, 247, 249)");

        // A choice stays, whatever the device does.
        await toDark.ClickAsync();
        await Expect(toLight).ToBeVisibleAsync();
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        await Expect(toLight).ToBeVisibleAsync();
        await Expect(body).ToHaveCSSAsync("background-color", "rgb(16, 16, 23)");
    }

    [Fact]
    public async Task The_about_page_says_what_is_running()
    {
        var page = await OpenAsync($"user-{Guid.NewGuid():N}");
        await page.GetByRole(AriaRole.Link, new() { Name = "About" }).ClickAsync();
        await Expect(page).ToHaveURLAsync($"{_system.Address}/about");
        await Expect(page.GetByText("Commit", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText(".NET", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Source code" }))
            .ToHaveAttributeAsync("href", "https://github.com/Chemsorly/cloud-agent");
    }

    [Fact]
    public async Task The_profile_leaves_out_what_the_login_does_not_know()
    {
        var user = $"user-{Guid.NewGuid():N}";
        var page = await OpenAsync(user, "profile");
        await Expect(page.GetByText("Signed in with", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("login.test", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("Subject", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText(user, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("Name", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(page.GetByText("User name", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(page.GetByText("Login ends", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out" })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task The_profile_says_when_it_can_not_be_loaded()
    {
        var page = await OpenAsync($"user-{Guid.NewGuid():N}");
        await page.RouteAsync($"**{Routes.Me}", route => route.FulfillAsync(new() { Status = 500 }));
        await page.GotoAsync($"{_system.Address}/profile");
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("The profile can't be loaded.");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out" })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task The_about_page_counts_the_sessions_live()
    {
        var user = $"user-{Guid.NewGuid():N}";
        await _system.NewSessionAsync("Fix the upload test", user);
        var sleeping = await _system.NewSessionAsync("Compare backups", user);
        await sleeping.SqlAsync("update sessions set awake = false, runner_start = null where id = $1");
        var page = await OpenAsync(user, "about");
        var counts = page.Locator(".facts").Filter(new() { HasText = "Asleep" });
        await Expect(counts.Locator("dt")).ToHaveTextAsync(["All", "Awake", "Asleep"]);
        await Expect(counts.Locator("dd")).ToHaveTextAsync(["2", "1", "1"]);

        await _system.NewSessionAsync("Sort the invoices", user);
        await Expect(counts.Locator("dd")).ToHaveTextAsync(["3", "2", "1"]);
    }

    [Fact]
    public async Task The_about_page_fits_on_a_narrow_phone()
    {
        var page = await OpenAsync($"user-{Guid.NewGuid():N}", "about", phone: true);
        await page.SetViewportSizeAsync(360, 740);
        await Expect(page.GetByText("Commit", new() { Exact = true })).ToBeVisibleAsync();
        // The page scrolls inside itself, so the document alone doesn't show what is too wide.
        Assert.True(await page.EvaluateAsync<bool>(
            "() => [document.documentElement, document.querySelector('main .scroll')].every(e => e.scrollWidth <= e.clientWidth)"));
    }

    [Theory, InlineData(false, ColorScheme.Light), InlineData(false, ColorScheme.Dark), InlineData(true, ColorScheme.Light), InlineData(true, ColorScheme.Dark)]
    public async Task Every_page_fits_on_the_screen(bool phone, ColorScheme colors)
    {
        var user = $"user-{Guid.NewGuid():N}";
        var session = await _system.NewSessionAsync("Compare the common ways to back up family photos at home, with a very long first line", user);
        await session.BeginTurnAsync();
        await session.SendAsync(
            Event(1, new ToolCall("t1", ToolKind.Command, "Bash", "python cost_model.py --years 5 --with-a-very-long-parameter", ToolState.Done, Output: "done")),
            Event(1, new AgentText("m1", "The report is in `report.md`.")), Event(1, Ask("q1")));
        var other = await _system.NewSessionAsync("Sort the invoices", user);
        await other.BeginTurnAsync();
        await other.SendAsync(Event(1, new TurnEnded(TurnEnd.Failed, "API Error")));

        var page = await OpenAsync(user, phone: phone, colors: colors);
        var refused = new List<string>();
        page.Console += (_, message) =>
        {
            if (message.Text.Contains("Content Security Policy"))
                refused.Add(message.Text);
        };
        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);
        await PictureAsync("list");
        await Expect(page.GetByLabel("Task")).ToBeVisibleAsync(new() { Visible = !phone });

        await page.GetByText("Compare the common ways").First.ClickAsync();
        await Expect(page.Locator(".askcard")).ToBeVisibleAsync();
        await Expect(page.Locator(".side")).ToBeVisibleAsync(new() { Visible = !phone });
        await PictureAsync("session");

        await page.GoBackAsync();
        await page.GetByText("New session").First.ClickAsync();
        await Expect(page.GetByLabel("Task")).ToBeVisibleAsync();
        await PictureAsync("new");
        if (phone)
            await page.GetByLabel("All sessions").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);

        await page.GotoAsync($"{_system.Address}/nothing/here");
        await Expect(page.GetByText("There is nothing here")).ToBeVisibleAsync();
        await PictureAsync("nothing");
        Assert.Empty(refused);

        async Task PictureAsync(string name)
        {
            Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth && document.documentElement.scrollHeight <= innerHeight"), name);
            await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-{name}-{(phone ? "phone" : "desktop")}-{colors}") });
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task The_tasks_and_the_context_are_shown_above_the_input(bool phone)
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}", phone: phone);
        await Expect(page.Locator(".state")).ToHaveCountAsync(0);

        var tasks = new TaskList(
        [
            new AgentTask("Read the files", TaskState.Done),
            new AgentTask("Write the report", TaskState.Open),
            new AgentTask("Running the tests", TaskState.InProgress)
        ]);
        await session.SendAsync(session.Batch() with
        {
            Draft =
            [
                new Entry(1, "tasks", tasks.ToJson()),
                new Entry(1, "usage", new Usage(120_000, 1_000_000).ToJson())
            ]
        });

        await Expect(page.Locator(".state .what")).ToHaveTextAsync("1 of 3 done · Running the tests");
        await Expect(page.Locator(".state summary .icon-line path"))
            .ToHaveAttributeAsync("d", "M4 6l1.500 1.500L8 5M4 12l1.500 1.500L8 11M4 18l1.500 1.500L8 17M11 6.500h9M11 12.500h9M11 18.500h9");
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 12 %");
        await Expect(page.Locator(".state .context")).ToHaveAttributeAsync("title", "120,000 of 1,000,000 tokens");
        Assert.Equal("context num", await page.Locator(".state .context").GetAttributeAsync("class"));

        await page.Locator(".state summary").ClickAsync();
        await Expect(page.Locator(".state li")).ToHaveCountAsync(3);
        await Expect(page.Locator(".state li span")).ToHaveTextAsync(["Read the files", "Write the report", "Running the tests"]);
        await Expect(page.Locator(".state li i")).ToHaveTextAsync(["✓", "○", "●"]);
        await Expect(page.Locator(".state li i").Nth(0)).ToHaveAttributeAsync("aria-label", "Done");
        await Expect(page.Locator(".state li i").Nth(1)).ToHaveAttributeAsync("aria-label", "Open");
        await Expect(page.Locator(".state li i").Nth(2)).ToHaveAttributeAsync("aria-label", "In progress");

        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"));
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-tasks-{(phone ? "phone" : "desktop")}") });

        var updated = new TaskList(
        [
            new AgentTask("Read the files", TaskState.Done),
            new AgentTask("Check the output", TaskState.Done),
            new AgentTask("Write the report", TaskState.Open),
            new AgentTask("Ask for review", TaskState.Open)
        ]);
        await session.SendAsync(session.Batch() with
        {
            Draft =
            [
                new Entry(1, "tasks", updated.ToJson()),
                new Entry(1, "usage", new Usage(120_000, 1_000_000).ToJson())
            ]
        });
        await Expect(page.Locator(".state .what")).ToHaveTextAsync("2 of 4 done · Write the report");
        await Expect(page.Locator(".state")).ToHaveCountAsync(1);

        var allDone = new TaskList(
        [
            new AgentTask("Read the files", TaskState.Done),
            new AgentTask("Write the report", TaskState.Done),
            new AgentTask("Running the tests", TaskState.Done)
        ]);
        await session.SendAsync(Event(1, allDone), Event(1, new TurnEnded(TurnEnd.Done)));
        await Expect(page.Locator(".state .what")).ToHaveCountAsync(0);
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 12 %");
    }

    [Fact]
    public async Task Task_text_is_shown_as_text_and_not_as_markup()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        const string text = "<b>Bold</b> & <img src=x>";
        var tasks = new TaskList([new AgentTask(text, TaskState.Open)]);
        await session.SendAsync(session.Batch() with
        {
            Draft = [new Entry(1, "tasks", tasks.ToJson())]
        });

        await Expect(page.Locator(".state .what")).ToHaveTextAsync($"0 of 1 done · {text}");
        await page.Locator(".state summary").ClickAsync();
        await Expect(page.Locator(".state li span")).ToHaveTextAsync(text);
        await Expect(page.Locator(".state b, .state img")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Tasks_are_shown_without_a_known_context_size()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        var tasks = new TaskList([new AgentTask("Read the files", TaskState.Open)]);
        await session.SendAsync(session.Batch() with
        {
            Draft = [new Entry(1, "tasks", tasks.ToJson())]
        });

        await Expect(page.Locator(".state .what")).ToHaveTextAsync("0 of 1 done · Read the files");
        await Expect(page.Locator(".state .context")).ToHaveCountAsync(0);

        await session.SendAsync(session.Batch() with
        {
            Draft =
            [
                new Entry(1, "tasks", tasks.ToJson()),
                new Entry(1, "usage", new Usage(100, 0).ToJson())
            ]
        });
        await Expect(page.Locator(".state .what")).ToHaveTextAsync("0 of 1 done · Read the files");
        await Expect(page.Locator(".state .context")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task The_context_line_rounds_down_and_warns_from_eighty_percent()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}");

        await Send(new Entry(1, "usage", new Usage(119_999, 1_000_000).ToJson()));
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 11 %");
        await ExpectNoHigh();

        await Send(new Entry(1, "usage", new Usage(790_000, 1_000_000).ToJson()));
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 79 %");
        await ExpectNoHigh();

        await Send(new Entry(1, "usage", new Usage(800_000, 1_000_000).ToJson()));
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 80 %");
        Assert.Contains("high", (await page.Locator(".state .context").GetAttributeAsync("class"))!.Split(' '));

        await Send(new Entry(1, "usage", new Usage(1_500_000, 1_000_000).ToJson()));
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 100 %");
        await Expect(page.Locator(".state .context")).ToHaveAttributeAsync("title", "1,500,000 of 1,000,000 tokens");

        await Send(new Entry(1, "usage", new Usage(0, 1_000_000).ToJson()));
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 0 %");
        await ExpectNoHigh();

        await Send(new Entry(1, "usage", new Usage(100, 0).ToJson()));
        await Expect(page.Locator(".state")).ToHaveCountAsync(0);

        await Send(new Entry(1, "tasks", new TaskList([]).ToJson()), new Entry(1, "usage", new Usage(100, 0).ToJson()));
        await Expect(page.Locator(".state")).ToHaveCountAsync(0);

        async Task Send(params Entry[] draft) => await session.SendAsync(session.Batch() with { Draft = draft });

        async Task ExpectNoHigh()
        {
            Assert.DoesNotContain("high", (await page.Locator(".state .context").GetAttributeAsync("class"))!.Split(' '));
        }
    }
}

/// <summary>What the cluster reports.</summary>
public sealed class ClusterNoteTests(Complete fixture) : PageTests, IClassFixture<Complete>
{
    private readonly Installation _system = fixture.System;

    [Fact]
    public async Task No_room_and_a_lost_machine_are_explained()
    {
        _system.Cluster.IsFull = true;
        var waiting = await _system.NewSessionAsync("text");
        var page = await OpenPageAsync($"{_system.Address}/s/{waiting.Id}", waiting.User);
        await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Can't start");
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("No machine has room for this session");
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("It asks for 1 GB memory and 0.25 CPUs");
        _system.Cluster.IsFull = false;

        var silent = await _system.NewSessionAsync("count 1000 50");
        await _system.UntilWrittenAsync(silent, "0 1 ");
        _system.Cluster.IsSilent = true;
        page = await OpenPageAsync($"{_system.Address}/s/{silent.Id}", silent.User);
        await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("No answer");
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("The machine of this session doesn't answer");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-no-answer") });
        _system.Cluster.IsSilent = false;
        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("Working");
        await Expect(page.GetByRole(AriaRole.Note)).ToHaveCountAsync(0);

        foreach (var (outOfMemory, title) in new[] { (false, "Interrupted"), (true, "Interrupted: out of memory") })
        {
            var session = await _system.NewSessionAsync("count 1000 50");
            await _system.UntilWrittenAsync(session, "0 1 ");
            _system.Cluster.Crash(session.Id, outOfMemory);
            page = await OpenPageAsync($"{_system.Address}/s/{session.Id}", session.User);
            await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync(title);
            if (outOfMemory)
            {
                await page.GetByText("Give it more memory").ClickAsync();
                var memory = page.GetByRole(AriaRole.Group, new() { Name = "Memory in GB" }).GetByLabel("At most");
                await memory.FillAsync("8");
                await memory.BlurAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
            }
            await page.GetByText("Continue", new() { Exact = true }).ClickAsync();
            await Expect(page.Locator(".me").Last).ToContainTextAsync("Continue.");
            await Expect(page.Locator(".me.wait")).ToHaveCountAsync(0);
            // With more memory it was a new pod, otherwise the same one.
            Assert.Equal(outOfMemory ? 2 : 1, _system.Cluster.Created[session.Id]);
        }
    }
}
