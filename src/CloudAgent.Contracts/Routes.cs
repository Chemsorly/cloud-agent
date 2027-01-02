using System.Text.RegularExpressions;

namespace CloudAgent.Contracts;

/// <summary>Every address, as a template for the server. Clients fill it with <see cref="For"/>.</summary>
public static partial class Routes
{
    // Browser to API, public port.

    /// <summary>A header in every answer: the commit the API was built from. The web app is part of the same build.</summary>
    public const string VersionHeader = "X-Version";

    /// <summary>Every call of a browser that changes something has it. Other sites can't send it.</summary>
    public const string OwnHeader = "X-Cloud-Agent";

    /// <summary>
    /// GET: <see cref="SessionList"/>. POST: <see cref="NewSession"/>, answered with <see cref="SessionInfo"/>. 400 with a text when it
    /// isn't possible.
    /// </summary>
    public const string Sessions = "/api/sessions";

    /// <summary>GET, a page: signs in and comes back to the path in <c>?to=</c>. <c>?again=true</c> asks for the password anew.</summary>
    public const string Login = "/login";

    /// <summary>
    /// POST <see cref="PasswordLogin"/>: signs in as <c>admin</c>. 401 when it is wrong, 429 after too many tries. Only there without a
    /// login server.
    /// </summary>
    public const string SignIn = "/api/sign-in";

    /// <summary>A header in every answer to a browser when there is no login server: the page then asks for the password.</summary>
    public const string LocalLoginHeader = "X-Local-Login";

    /// <summary>GET and PUT <see cref="UserSettings"/>. 400 with a text when something is wrong.</summary>
    public const string Settings = "/api/settings";

    /// <summary>
    /// PUT <see cref="NewLogin"/>: a login of one's own for an agent, in place of the one before. 400 with a text when it isn't possible.
    /// DELETE: the one of the installation counts again. Which one counts is in <see cref="AgentInfo"/>.
    /// </summary>
    public const string AgentLogin = "/api/logins/{agent}";

    /// <summary>POST: forgets the login of this browser.</summary>
    public const string SignOut = "/api/sign-out";

    /// <summary>GET: who is signed in, <see cref="Contracts.Me"/>.</summary>
    public const string Me = "/api/me";

    /// <summary>GET, server-sent events: a <see cref="SessionListPart"/> with every change. An empty one is a sign of life.</summary>
    public const string SessionsStream = "/api/sessions/stream";

    /// <summary>
    /// DELETE: the pod and the chat. The files stay as a <see cref="StorageInfo"/>, with <c>?files=true</c> they go too, unless another
    /// session works with them.
    /// </summary>
    public const string Session = "/api/sessions/{session}";

    /// <summary>PUT <see cref="NewName"/>. The agent's names don't count any more after that.</summary>
    public const string Name = "/api/sessions/{session}/name";

    /// <summary>PUT <see cref="Contracts.Machine"/>. 400 with a text when it isn't possible.</summary>
    public const string Machine = "/api/sessions/{session}/machine";

    /// <summary>PUT <see cref="Contracts.Seen"/>. Counts for all devices.</summary>
    public const string Seen = "/api/sessions/{session}/seen";

    /// <summary>GET: <see cref="StorageList"/>.</summary>
    public const string Storages = "/api/storages";

    /// <summary>DELETE: the files are gone for good. 409 as long as a session works with them.</summary>
    public const string Storage = "/api/storages/{storage}";

    /// <summary>PUT <see cref="NewName"/>.</summary>
    public const string StorageName = "/api/storages/{storage}/name";

    /// <summary>
    /// GET, server-sent events: a <see cref="StreamPart"/> with everything after <c>?after=N</c>, then one with every change.
    /// Without N it begins with the newest entries, and older ones come from <see cref="Events"/>. An
    /// empty one is only a sign of life.
    /// </summary>
    public const string Stream = "/api/sessions/{session}/stream";

    /// <summary>GET, an <see cref="EventPage"/>: the newest entries before <c>?before=N</c>.</summary>
    public const string Events = "/api/sessions/{session}/events";

    /// <summary>POST: <see cref="Contracts.Prompt"/>. 400 with a text when an attached file is missing.</summary>
    public const string Prompts = "/api/sessions/{session}/prompts";
    /// <summary>DELETE: withdraws it. 409 when the agent has started it.</summary>
    public const string Prompt = "/api/sessions/{session}/prompts/{prompt}";
    /// <summary>POST: <see cref="Answer"/>. 409 when it was answered already.</summary>
    public const string Answers = "/api/sessions/{session}/answers";
    /// <summary>POST, no content.</summary>
    public const string Stop = "/api/sessions/{session}/stop";
    /// <summary>PUT: <see cref="ModelChoice"/>, from the next prompt on.</summary>
    public const string Model = "/api/sessions/{session}/model";

    /// <summary>
    /// PUT: stores a file with <c>?name=</c>, before a prompt names it. 413 when it is too large or the files of its owner together
    /// would exceed the limit. GET: its content.
    /// </summary>
    public const string File = "/api/files/{file}";

    /// <summary>POST, no content: starts the pod, to look at files.</summary>
    public const string Wake = "/api/sessions/{session}/wake";

    /// <summary>GET: <see cref="Folder"/> for <c>?path=</c>, relative to the workspace. 409 when the session is asleep.</summary>
    public const string SessionFolder = "/api/sessions/{session}/folder";

    /// <summary>
    /// GET: the file at <c>?path=</c>. Images are shown, everything else is a download, with <c>&amp;download=true</c> images too.
    /// <c>&amp;most=N</c> cuts after N bytes. PUT stores the content at <c>?path=</c>, and only <c>&amp;replace=true</c>
    /// replaces a file that is there. 409 when the session is asleep.
    /// </summary>
    public const string SessionFile = "/api/sessions/{session}/file";

    /// <summary>GET: the folder at <c>?path=</c> as an archive. 409 when the session is asleep.</summary>
    public const string SessionArchive = "/api/sessions/{session}/archive";

    // Dashboard to API, public port, with a key of its own.

    /// <summary>Every call of a dashboard has it, with the status key. A login doesn't count there.</summary>
    public const string StatusKeyHeader = "X-Status-Key";

    /// <summary>GET: <see cref="Contracts.StatusSummary"/>. Only there when a status key is set.</summary>
    public const string StatusSummary = "/status/summary";

    // Runner to API, internal port, with the key of the session.

    /// <summary>POST: <see cref="Contracts.RunnerStart"/>, answered with <see cref="RunnerSession"/>.</summary>
    public const string RunnerStart = "/runner/{session}/start";
    /// <summary>
    /// POST: <see cref="RunnerBatch"/>, answered with <see cref="BatchResult"/>. 409 when another start of the runner has taken
    /// over.
    /// </summary>
    public const string RunnerBatches = "/runner/{session}/batches";
    /// <summary>GET: <see cref="Inbox"/>.</summary>
    public const string RunnerInbox = "/runner/{session}/inbox";
    /// <summary>
    /// GET: the content of an <see cref="AttachedFile"/> or a picture. PUT: stores a picture for the session's owner, answered with
    /// 204. 411 without a length, 415 for another type, 413 when it is too large or the files of the owner together would exceed
    /// half of the limit.
    /// </summary>
    public const string RunnerFile = "/runner/{session}/files/{file}";

    // API to runner, in the pod, with the same key.

    /// <summary>POST, no content: look into the inbox.</summary>
    public const string Look = "/look";
    /// <summary>GET: <see cref="Folder"/> for <c>?path=</c>, relative to the workspace.</summary>
    public const string WorkspaceFolder = "/workspace/folder";
    /// <summary>
    /// GET: the file at <c>?path=</c>, with <c>&amp;most=N</c> only its first N bytes. PUT stores the content at <c>?path=</c>,
    /// and only <c>&amp;replace=true</c> replaces a file that is there.
    /// </summary>
    public const string WorkspaceFile = "/workspace/file";
    /// <summary>GET: the folder at <c>?path=</c> as a ZIP archive, without links.</summary>
    public const string WorkspaceArchive = "/workspace/archive";

    // Controller to API, internal port, with a key of its own.

    /// <summary>POST: <see cref="ControllerReport"/>, answered with <see cref="ControllerPlan"/>.</summary>
    public const string Controller = "/controller";

    /// <summary>Puts the values into the template, in order.</summary>
    public static string For(string template, params object[] values)
    {
        var next = 0;
        var filled = Placeholder().Replace(template, _ => Uri.EscapeDataString($"{values[next++]}"));
        return next == values.Length
            ? filled
            : throw new ArgumentException($"'{template}' takes {next} values, not {values.Length}.", nameof(values));
    }

    [GeneratedRegex(@"\{\w+\}")]
    private static partial Regex Placeholder();
}
