using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Acp;
using CloudAgent.Contracts;
using CloudAgent.Runner.Agents;

namespace CloudAgent.Runner;

/// <summary>
/// Turns the messages of the agent into entries. What is finished waits for the log, and what is in progress is the draft.
/// </summary>
internal sealed class Chat(AgentMapping mapping, TimeProvider time)
{
    /// <summary>After the end of a turn nobody says when a text is finished. After this long without news it is.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(16);
    private readonly Dictionary<Guid, (string MediaType, byte[] Content)> _pictures = [];
    private readonly List<RunnerEvent> _log = [];
    private readonly Dictionary<string, Call> _calls = [];
    private OpenText? _text;
    private Usage? _usage;
    private bool _usageLogged = true;
    private TaskList? _tasks;
    private Account _account = new(LoginState.Unknown);
    private SessionChanged _session = new();
    private int? _turn;
    private int? _driveUsed;
    private bool _muted;

    /// <summary>There is something new to <see cref="Take"/>.</summary>
    public event Action? Changed;

    public void BeginTurn(int turn, Prompt prompt) => Change(() =>
    {
        FinishText();
        foreach (var (id, _) in _calls.Where(c => c.Value.Last.State != ToolState.Running).ToList())
            _calls.Remove(id);
        _tasks = null;
        _turn = turn;
        Log(new TurnStarted(prompt));
    });

    /// <summary>The API refused the turn, so it never was.</summary>
    public void ForgetTurn() => Change(() => _turn = null);

    public void EndTurn(TurnEnd reason, string? detail = null) => Change(() =>
    {
        if (_turn is null)
            return;
        FinishText();
        foreach (var call in _calls.Values.Where(c => c.Last.State == ToolState.Running))
            Log(call.Last = call.Last with { State = reason == TurnEnd.Cancelled ? ToolState.Cancelled : ToolState.Interrupted });
        if (!_usageLogged)
            Log(_usage!);
        _usageLogged = true;
        if (_tasks is { } tasks)
            Log(tasks);
        _tasks = null;
        if (reason == TurnEnd.LoginExpired)
            Log(_account = _account with { Login = LoginState.Expired });
        Log(new TurnEnded(reason, detail));
        _turn = null;
    });

    /// <summary>While a session is loaded, the agent repeats its history. The log has it already.</summary>
    public void Mute(bool muted)
    {
        lock (_lock)
            _muted = muted;
    }

    /// <param name="percent">How full the drive is.</param>
    public void ReportDrive(int percent)
    {
        if (_driveUsed == percent)
            return;
        _driveUsed = percent;
        Change(() => Log(new DriveUsed(percent)));
    }

    public void Ask(Asking asking) => Change(() =>
    {
        FinishText();
        Log(asking);
    });

    public void Handle(AcpUpdate update)
    {
        var node = update.Content.ToNode();
        Change(() =>
        {
            switch (update.Kind)
            {
                case "session_info_update":
                    Describe(new SessionChanged(Title: node.Text("title")));
                    break;
                case "config_option_update":
                    HandleOptions(node);
                    break;
                case "available_commands_update" or "current_mode_update" or "user_message_chunk":
                    break;
                case var _ when _muted:
                    break;
                case "plan":
                    if (mapping.ParentOf(node) is not null)
                        break;
                    var tasks = new TaskList([.. node.Items("entries").Select(o =>
                        new AgentTask(o.Text("content") ?? "", o.Text("status") switch
                        {
                            "completed" => TaskState.Done,
                            "in_progress" => TaskState.InProgress,
                            _ => TaskState.Open
                        }))]);
                    if (_turn is null)
                        Log(tasks);
                    else
                        _tasks = tasks;
                    break;
                case "agent_message_chunk" or "agent_thought_chunk" when node.Text("content", "text") is { } text:
                    // What a subagent says goes to the agent that started it, and its result is in the call.
                    if (mapping.ParentOf(node) is null)
                        AddText(update.Kind == "agent_thought_chunk", node.Text("messageId"), text);
                    break;
                case "tool_call" or "tool_call_update" when node.Text("toolCallId") is { } id:
                    HandleCall(id, (JsonObject)node!);
                    break;
                case "usage_update" when node.Number("used") is { } used && node.Number("size") is { } size:
                    _usage = new Usage((long)used, (long)size, node.Decimal("cost", "amount") is { } amount
                        ? new Cost(amount, node.Text("cost", "currency") ?? "")
                        : null);
                    _usageLogged = false;
                    break;
                default:
                    Log(new OtherMessage(update.Kind, update.Content));
                    break;
            }
        });
    }

    public void Handle(string method, JsonElement parameters)
    {
        var node = parameters.ToNode();
        Change(() =>
        {
            switch (method)
            {
                case "quota/status_update":
                    Describe(_account with { Login = LoginState.Valid, Limits = [.. LimitsIn(node)] });
                    break;
                case "auth/status_update":
                    Describe(_account with
                    {
                        Login = node.Text("state") == "authenticated" ? LoginState.Valid : LoginState.Expired
                    });
                    break;
                // Starts with "_": an extension of one agent. What matters of them comes in the standard way too.
                case var _ when _muted || method.StartsWith('_'):
                    break;
                default:
                    Log(new OtherMessage(method, parameters));
                    break;
            }
        });
    }

    /// <param name="answer">The answer to a new or loaded session, with its <c>configOptions</c>.</param>
    public void HandleOptions(JsonElement answer)
    {
        var node = answer.ToNode();
        Change(() => HandleOptions(node));
    }

    /// <summary>
    /// The finished entries, and the draft that belongs to them: a text is in one of the two, never in both and never in none.
    /// The pictures are the contents the finished entries name, with their media types.
    /// </summary>
    public (List<RunnerEvent> Events, List<Entry> Draft, Dictionary<Guid, (string MediaType, byte[] Content)> Pictures) Take(int most)
    {
        lock (_lock)
        {
            if (_turn is null && _text is { } text && time.GetUtcNow() - text.Changed > Quiet)
                FinishText();
            var events = _log.Take(most).ToList();
            _log.RemoveRange(0, events.Count);

            var taken = PictureIds(events);
            var remaining = PictureIds(_log);
            var pictures = new Dictionary<Guid, (string MediaType, byte[] Content)>();
            foreach (var id in taken)
            {
                if (!_pictures.TryGetValue(id, out var content))
                    continue;
                pictures[id] = content;
                if (!remaining.Contains(id))
                    _pictures.Remove(id);
            }

            var draft = new List<EventData>();
            if (!_usageLogged)
                draft.Add(_usage!);
            draft.AddRange(_calls.Values.Where(c => c.Last.State == ToolState.Running).Select(c => c.Last));
            if (_text is not null)
                draft.Add(_text.ToData());
            if (_tasks is not null)
                draft.Add(_tasks);
            return (events, [.. draft.Select(d => new Entry(_turn, d.Type, d.ToJson()))], pictures);
        }
    }

    /// <summary>A text is still open although no turn is running, so <see cref="Take"/> has to be called again later.</summary>
    public bool HasLooseText
    {
        get
        {
            lock (_lock)
                return _turn is null && _text is not null;
        }
    }

    private void Change(Action change)
    {
        lock (_lock)
            change();
        Changed?.Invoke();
    }

    private void Log(EventData data) => _log.Add(new RunnerEvent(time.GetUtcNow(), _turn, data.Type, data.ToJson()));

    private void AddText(bool isThought, string? messageId, string text)
    {
        if (_text is null || _text.IsThought != isThought || _text.MessageId != messageId)
        {
            FinishText();
            _text = new OpenText(isThought, messageId);
        }
        _text.Text.Append(text);
        _text.Changed = time.GetUtcNow();
    }

    private void FinishText()
    {
        if (_text is { Text.Length: > 0 } text)
            Log(text.ToData());
        _text = null;
    }

    private void HandleCall(string id, JsonObject update)
    {
        if (!_calls.TryGetValue(id, out var call))
        {
            // Nothing about a call we never saw, except when its first message was the only one that is missing.
            _calls[id] = call = new Call();
            if (!mapping.IsQuestion(mapping.ToToolCall(id, update).Name))
                FinishText();
        }

        call.Merge(update);
        var now = mapping.ToToolCall(id, call.Fields);
        // Once ended, a call doesn't run again: that is only a late message.
        if (call.IsLogged && call.Last.State != ToolState.Running && now.State == ToolState.Running)
            return;
        var before = call.Last;
        if (mapping.IsQuestion(now.Name))
        {
            call.Last = now with { State = ToolState.Done };
            return;
        }
        var contents = new Dictionary<Guid, (string MediaType, byte[] Content)>();
        if (now.State != ToolState.Running)
            (now, contents) = WithPictures(now, call.Fields);
        call.Last = now;

        // Once at its start and once at its end. If the agent adds something after that, the entry is written again.
        if (!call.IsLogged || (now.State != ToolState.Running && ApiClient.Json(now) != ApiClient.Json(before)))
        {
            foreach (var (pictureId, content) in contents)
                _pictures.TryAdd(pictureId, content);
            Log(now);
        }
        call.IsLogged = true;
    }

    private (ToolCall Call, Dictionary<Guid, (string MediaType, byte[] Content)> Contents) WithPictures(
        ToolCall call, JsonObject fields)
    {
        var pictures = new List<Picture>();
        var contents = new Dictionary<Guid, (string MediaType, byte[] Content)>();
        try
        {
            foreach (var (mediaType, data) in mapping.PicturesOf(fields))
            {
                if (pictures.Count == 10)
                    break;
                if (!Images.IsType(mediaType))
                    continue;
                // Base64 of more than the largest picture, without allocating for it.
                if (data.Length > (Picture.MostBytes + 2) / 3 * 4)
                    continue;
                var buffer = new byte[data.Length / 4 * 3 + 3];
                if (!Convert.TryFromBase64String(data, buffer, out var written) || written > Picture.MostBytes)
                    continue;
                var content = buffer.AsSpan(0, written).ToArray();
                var id = new Guid(HMACSHA256.HashData(_salt, content).AsSpan(0, 16));
                contents.TryAdd(id, (mediaType, content));
                pictures.Add(new Picture(id));
            }
            return (pictures.Count > 0 ? call with { Pictures = pictures } : call, contents);
        }
        catch (Exception)
        {
            // A broken picture doesn't end the connection that reads the agent's messages.
            return (call, []);
        }
    }

    private static HashSet<Guid> PictureIds(IEnumerable<RunnerEvent> events) =>
        [.. events.Select(e => e.Read()).OfType<ToolCall>()
            .SelectMany(c => c.Pictures ?? []).Select(p => p.File)];

    private void HandleOptions(JsonNode? node)
    {
        var options = node.Items("configOptions").ToList();
        var model = options.FirstOrDefault(o => o.Text("category") == "model");
        var effort = options.FirstOrDefault(o => o.Text("category") == "thought_level");
        if (model is null)
            return;
        Describe(_account with { Models = Choices(model), Efforts = effort is null ? [] : Choices(effort) });
        Describe(new SessionChanged(Model: model.Text("currentValue"), Effort: effort.Text("currentValue")));

        static List<AgentOption> Choices(JsonNode option) =>
            [.. option.Items("options").Select(o => new AgentOption(o.Text("value") ?? "", o.Text("name") ?? "", o.Text("description")))];
    }

    private void Describe(Account account)
    {
        if (ApiClient.Json(account) == ApiClient.Json(_account))
            return;
        _account = account;
        Log(account);
    }

    /// <summary>Logs only what is really new.</summary>
    private void Describe(SessionChanged now)
    {
        var change = new SessionChanged(
            now.Title == _session.Title ? null : now.Title, now.Model == _session.Model ? null : now.Model,
            now.Effort == _session.Effort ? null : now.Effort);
        if (change == new SessionChanged())
            return;
        _session = new SessionChanged(
            change.Title ?? _session.Title, change.Model ?? _session.Model, change.Effort ?? _session.Effort);
        Log(change);
    }

    private static IEnumerable<AccountLimit> LimitsIn(JsonNode? node) =>
        from pool in node.Items("pools")
        where pool.Text("state") == "available"
        from meter in pool.Items("meters")
        where meter.Number("usedPercent") is not null
        select new AccountLimit(
            meter.Text("meterId") ?? "", meter.Text("label") ?? "", meter.Number("usedPercent")!.Value,
            DateTimeOffset.TryParse(meter.Text("resetsAt"), CultureInfo.InvariantCulture, out var reset) ? reset : null);

    private sealed class OpenText(bool isThought, string? messageId)
    {
        private readonly string _id = $"{Guid.NewGuid():N}";

        public bool IsThought => isThought;
        public string? MessageId => messageId;
        public StringBuilder Text { get; } = new();
        public DateTimeOffset Changed { get; set; }

        public EventData ToData() => isThought ? new AgentThought(_id, $"{Text}") : new AgentText(_id, $"{Text}");
    }

    private sealed class Call
    {
        public JsonObject Fields { get; } = [];
        public ToolCall Last { get; set; } = new("", ToolKind.Other, "", "", ToolState.Running);
        public bool IsLogged { get; set; }

        /// <summary>What is missing in the update keeps its value.</summary>
        public void Merge(JsonObject update) => Merge(Fields, update, depth: 0);

        private static void Merge(JsonObject into, JsonObject from, int depth)
        {
            foreach (var (name, value) in from)
                // Only the extensions of the agent are nested; everything else is replaced as a whole.
                if ((name == "_meta" || depth > 0) && depth < 2 && value is JsonObject child && into[name] is JsonObject present)
                    Merge(present, child, depth + 1);
                else
                    into[name] = value?.DeepClone();
        }
    }
}
