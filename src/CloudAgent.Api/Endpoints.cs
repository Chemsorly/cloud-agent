using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

internal static class Endpoints
{
    public static void MapBrowser(this WebApplication app)
    {
        var browser = app.MapGroup("").WithMetadata(new CallerMetadata(Caller.Browser));

        browser.MapGet(Routes.Sessions, async (Owner owner, SessionStore store, CancellationToken ct) =>
            new SessionList(await store.ListAsync(owner, ct)));

        browser.MapPost(Routes.Sessions, async (Owner owner, NewSession wanted, SessionStore store, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(wanted.Agent) || !IsComplete(wanted.Prompt) ? Results.BadRequest()
            : await store.CreateAsync(owner, wanted, ct) is { } session ? Results.Ok(session)
            : Results.Conflict());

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
            await store.StartAsync(session, start, ct) is { } started ? Results.Ok(started) : Results.NotFound());

        runner.MapPost(Routes.RunnerBatches, async (Guid session, RunnerBatch batch, RunnerStore store, CancellationToken ct) =>
        {
            var (outcome, result) = await store.AddBatchAsync(session, batch, ct);
            return outcome == Outcome.Done ? Results.Ok(result) : Answer(outcome);
        });

        runner.MapGet(Routes.RunnerInbox, (Guid session, RunnerStore store, CancellationToken ct) =>
            store.ReadInboxAsync(session, ct));
    }

    public static void MapController(this WebApplication app) =>
        app.MapPost(Routes.Controller, async (
                ControllerReport _, NpgsqlDataSource database, SessionKeys keys, CancellationToken ct) =>
            {
                await using var connection = await database.OpenConnectionAsync(ct);
                return new ControllerPlan(await connection.QueryAsync("select id, awake, agent, machine from sessions", [], row =>
                {
                    var (id, awake) = (row.Get<Guid>("id"), row.Get<bool>("awake"));
                    return new WantedSession(id, awake ? WantedState.Awake : WantedState.Asleep, row.Get<string>("agent")!,
                        row.Json<Machine>("machine"), awake ? keys.For(id) : null);
                }, ct));
            })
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
