using CloudAgent.Contracts;

namespace CloudAgent.Api;

internal static class Endpoints
{
    public static void MapBrowser(this WebApplication app)
    {
        var browser = app.MapGroup("").WithMetadata(new CallerMetadata(Caller.Browser));
        MapSettings(browser);
        MapWorkspace(browser);

        browser.MapGet(Routes.Sessions, async (Owner owner, SessionStore store, CancellationToken ct) =>
            new SessionList(await store.ListAsync(owner, ct)));

        browser.MapPost(Routes.Sessions, CreateAsync);

        browser.MapDelete(Routes.Session, async (Guid session, bool? files, Owner owner, SessionStore store, CancellationToken ct) =>
            Answer(await store.DeleteAsync(owner, session, files == true, ct)));

        browser.MapGet(Routes.Storages, async (Owner owner, StorageStore store, CancellationToken ct) =>
            new StorageList(await store.ListAsync(owner, ct)));

        browser.MapPut(Routes.StorageName, async (Guid storage, Owner owner, NewName name, StorageStore store, CancellationToken ct) =>
            Answer(await store.RenameAsync(owner, storage, name.Name, ct)));

        browser.MapDelete(Routes.Storage, async (Guid storage, Owner owner, StorageStore store, CancellationToken ct) =>
            Answer(await store.DeleteAsync(owner, storage, ct)));

        browser.MapPut(Routes.Name, async (Guid session, Owner owner, NewName name, SessionStore store, CancellationToken ct) =>
            Answer(await store.RenameAsync(owner, session, name.Name, ct)));

        browser.MapPut(Routes.Machine, async (
                Guid session, Owner owner, Machine machine, SessionStore store, CancellationToken ct) =>
        {
            var (outcome, problem) = await store.ChangeMachineAsync(owner, session, machine, ct);
            return problem is null ? Answer(outcome) : Problem(problem);
        });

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
                Guid session, Owner owner, Prompt prompt, SessionStore store, FileStore files, CancellationToken ct) =>
            !IsComplete(prompt) ? Results.BadRequest()
            : await files.CompleteAsync(owner, prompt, ct) is { } complete ? Answer(await store.AddPromptAsync(owner, session, complete, ct))
            : Problem(FileMissing));

        browser.MapPut(Routes.File, (Guid file, string name, Owner owner, HttpRequest request, FileStore files, CancellationToken ct) =>
            files.StoreAsync(owner, file, name, request, ct));

        browser.MapGet(Routes.File, (Guid file, Owner owner, HttpContext context, FileStore files) =>
            files.SendToBrowserAsync(context, owner, file));

        browser.MapPost(Routes.Wake, async (Guid session, Owner owner, SessionStore store, CancellationToken ct) =>
            Answer(await store.WakeAsync(owner, session, ct)));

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

    private static void MapSettings(RouteGroupBuilder browser)
    {
        browser.MapGet(Routes.Settings, (Owner owner, SettingsStore store, CancellationToken ct) => store.ForBrowserAsync(owner, ct));

        browser.MapPut(Routes.Settings, async (Owner owner, UserSettings settings, SettingsStore store, CancellationToken ct) =>
            settings is not { Instructions: not null, Servers: not null, Variables: not null } ? Results.BadRequest()
            : await store.StoreAsync(owner, settings, ct) is { } problem ? Problem(problem)
            : Results.NoContent());

        browser.MapPut(Routes.AgentLogin, async (string agent, Owner owner, NewLogin login, AgentLogins logins, CancellationToken ct) =>
            await logins.StoreAsync(owner, agent, login, ct) is { } problem ? Problem(problem) : Results.NoContent());

        browser.MapDelete(Routes.AgentLogin, async (string agent, Owner owner, AgentLogins logins, CancellationToken ct) =>
        {
            await logins.RemoveAsync(owner, agent, ct);
            return Results.NoContent();
        });
    }

    private static void MapWorkspace(RouteGroupBuilder browser)
    {
        browser.MapGet(Routes.SessionFolder, (Guid session, string? path, Owner owner, HttpContext context, WorkspaceCaller workspaces) =>
            workspaces.SendAsync(context, owner, session, Routes.WorkspaceFolder, Query(path),
                answer => answer.ContentType = "application/json"));

        browser.MapGet(Routes.SessionFile, (
                Guid session, string? path, long? most, bool? download, Owner owner, HttpContext context, WorkspaceCaller workspaces) =>
            workspaces.SendAsync(context, owner, session, Routes.WorkspaceFile, Query(path) + (most is null ? "" : $"&most={most}"),
                answer => FileAnswer.Describe(answer, NameOf(path) ?? "file", download == true)));

        browser.MapPut(Routes.SessionFile, (
                Guid session, string? path, bool? replace, Owner owner, HttpContext context, WorkspaceCaller workspaces) =>
            workspaces.StoreAsync(context, owner, session, Query(path) + (replace == true ? "&replace=true" : "")));

        browser.MapGet(Routes.SessionArchive, (Guid session, string? path, Owner owner, HttpContext context, WorkspaceCaller workspaces) =>
            workspaces.SendAsync(context, owner, session, Routes.WorkspaceArchive, Query(path),
                answer => FileAnswer.Describe(answer, $"{NameOf(path) ?? "workspace"}.zip", isDownload: true)));
    }

    private static async Task<IResult> CreateAsync(
        Owner owner, NewSession wanted, SessionStore store, FileStore files, CancellationToken ct) =>
        !IsComplete(wanted.Prompt) ? Results.BadRequest()
        : await store.ProblemWithAsync(owner, wanted, ct) is { } problem ? Problem(problem)
        : await files.CompleteAsync(owner, wanted.Prompt, ct) is not { } prompt ? Problem(FileMissing)
        : await store.CreateAsync(owner, wanted with { Prompt = prompt }, ct) switch
        {
            ({ } session, _) => Results.Ok(session),
            (_, { } impossible) => Problem(impossible),
            _ => Results.Conflict()
        };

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

        runner.MapGet(Routes.RunnerFile, (Guid session, Guid file, HttpContext context, FileStore files) =>
            files.SendToRunnerAsync(context, session, file));

        runner.MapPut(Routes.RunnerFile, (
                Guid session, Guid file, HttpRequest request, FileStore files, CancellationToken ct) =>
            files.StorePictureAsync(session, file, request, ct));
    }

    public static void MapController(this WebApplication app) =>
        app.MapPost(Routes.Controller, (ControllerReport report, ControllerStore store, CancellationToken ct) =>
                store.CompareAsync(report, ct))
            .WithMetadata(new CallerMetadata(Caller.Controller));

    private const string FileMissing = "An attached file is not there any more. Attach it again.";

    private static IResult Problem(string text) => Results.Text(text, statusCode: StatusCodes.Status400BadRequest);

    private static string? NameOf(string? path) => path?.Split('/')[^1] is { Length: > 0 } name ? name : null;

    private static string Query(string? path) => $"?path={Uri.EscapeDataString(path ?? "")}";

    private static bool IsComplete(Prompt? prompt) =>
        prompt is not null && (!string.IsNullOrWhiteSpace(prompt.Text) || prompt.Files is { Count: > 0 });

    private static IResult Answer(Outcome outcome) => outcome switch
    {
        Outcome.Done => Results.NoContent(),
        Outcome.Conflict => Results.Conflict(),
        Outcome.NoLogin => Problem(AgentLogins.Missing),
        _ => Results.NotFound()
    };
}
