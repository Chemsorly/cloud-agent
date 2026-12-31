using CloudAgent.Contracts;

namespace CloudAgent.Api;

internal static class Endpoints
{
    public static void MapBrowser(this WebApplication app)
    {
        var browser = app.MapGroup("").WithMetadata(new CallerMetadata(Caller.Browser));

        browser.MapGet(Routes.Sessions, async (Owner owner, SessionStore store, CancellationToken ct) =>
            new SessionList(await store.ListAsync(owner, ct)));

        browser.MapPost(Routes.Sessions, async (Owner owner, NewSession wanted, SessionStore store, CancellationToken ct) =>
            !IsComplete(wanted.Prompt) ? Results.BadRequest()
            : store.ProblemWith(wanted) is { } problem ? Results.Text(problem, statusCode: StatusCodes.Status400BadRequest)
            : await store.CreateAsync(owner, wanted, ct) is { } session ? Results.Ok(session)
            : Results.Conflict());

        browser.MapDelete(Routes.Session, async (Guid session, Owner owner, SessionStore store, CancellationToken ct) =>
            Answer(await store.DeleteAsync(owner, session, ct)));

        browser.MapPut(Routes.Name, async (Guid session, Owner owner, NewName name, SessionStore store, CancellationToken ct) =>
            Answer(await store.RenameAsync(owner, session, name.Name, ct)));

        browser.MapPut(Routes.Machine, async (
                Guid session, Owner owner, Machine machine, SessionStore store, CancellationToken ct) =>
            await store.ChangeMachineAsync(owner, session, machine, ct) is var (outcome, problem) && problem is not null
                ? Results.Text(problem, statusCode: StatusCodes.Status400BadRequest)
                : Answer(outcome));

        browser.MapGet(Routes.Settings, (Owner owner, SettingsStore store, CancellationToken ct) => store.ForBrowserAsync(owner, ct));

        browser.MapPut(Routes.Settings, async (Owner owner, UserSettings settings, SettingsStore store, CancellationToken ct) =>
            settings is not { Instructions: not null, Servers: not null, Variables: not null } ? Results.BadRequest()
            : await store.StoreAsync(owner, settings, ct) is { } problem ? Results.Text(problem, statusCode: StatusCodes.Status400BadRequest)
            : Results.NoContent());

        browser.MapGet(Routes.SessionsStream, (HttpContext context, Owner owner, SessionListStream stream, CancellationToken ct) =>
            TypedResults.ServerSentEvents(stream.FollowAsync(owner, context.EndsWithLogin(ct).Token)));

        browser.MapPut(Routes.Seen, async (Guid session, Owner owner, Seen seen, SessionStore store, CancellationToken ct) =>
            Answer(await store.MarkSeenAsync(owner, session, seen.Seq, ct)));

        browser.MapGet(Routes.Stream, async (
                HttpContext context, Guid session, long? after, Owner owner, SessionStream stream, CancellationToken ct) =>
            await stream.OpenAsync(owner, session, after, context.EndsWithLogin(ct).Token) ?? Results.NotFound());

        browser.MapGet(Routes.Events, async (
                Guid session, long before, Owner owner, SessionStream stream, CancellationToken ct) =>
            await stream.ReadBeforeAsync(owner, session, before, ct) is { } page ? Results.Ok(page) : Results.NotFound());

        browser.MapPost(Routes.Prompts, async (
                Guid session, Owner owner, Prompt prompt, SessionStore store, CancellationToken ct) =>
            IsComplete(prompt) ? Answer(await store.AddPromptAsync(owner, session, prompt, ct)) : Results.BadRequest());

        browser.MapDelete(Routes.Prompt, async (
                Guid session, Guid prompt, Owner owner, SessionStore store, CancellationToken ct) =>
            Answer(await store.WithdrawPromptAsync(owner, session, prompt, ct)));

        browser.MapPost(Routes.Answers, async (
                Guid session, Owner owner, Answer answer, SessionStore store, CancellationToken ct) =>
            string.IsNullOrEmpty(answer.AskingId)
                ? Results.BadRequest()
                : Answer(await store.AnswerAsync(owner, session, answer, ct)));

        browser.MapPost(Routes.Stop, async (Guid session, Owner owner, SessionStore store, CancellationToken ct) =>
            Answer(await store.StopAsync(owner, session, ct)));

        browser.MapPut(Routes.Model, async (
                Guid session, Owner owner, ModelChoice model, SessionStore store, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(model.Model)
                ? Results.BadRequest()
                : Answer(await store.ChooseModelAsync(owner, session, model, ct)));
    }

    public static void MapRunner(this WebApplication app)
    {
        var runner = app.MapGroup("").WithMetadata(new CallerMetadata(Caller.Runner));

        runner.MapPost(Routes.RunnerStart, async (Guid session, RunnerStart start, RunnerStore store, CancellationToken ct) =>
        {
            var (outcome, started) = await store.StartAsync(session, start, ct);
            return outcome == Outcome.Done ? Results.Ok(started) : Answer(outcome);
        });

        runner.MapPost(Routes.RunnerBatches, async (Guid session, RunnerBatch batch, RunnerStore store, CancellationToken ct) =>
        {
            var (outcome, result) = await store.AddBatchAsync(session, batch, ct);
            return outcome == Outcome.Done ? Results.Ok(result) : Answer(outcome);
        });

        runner.MapGet(Routes.RunnerInbox, (Guid session, RunnerStore store, CancellationToken ct) =>
            store.ReadInboxAsync(session, ct));
    }

    public static void MapController(this WebApplication app) =>
        app.MapPost(Routes.Controller, (ControllerReport report, ControllerStore store, CancellationToken ct) =>
                store.CompareAsync(report, ct))
            .WithMetadata(new CallerMetadata(Caller.Controller));

    private static bool IsComplete(Prompt? prompt) =>
        prompt is not null && (!string.IsNullOrWhiteSpace(prompt.Text) || prompt.Files is { Count: > 0 });

    private static IResult Answer(Outcome outcome) => outcome switch
    {
        Outcome.Done => Results.NoContent(),
        Outcome.Conflict => Results.Conflict(),
        _ => Results.NotFound()
    };
}
