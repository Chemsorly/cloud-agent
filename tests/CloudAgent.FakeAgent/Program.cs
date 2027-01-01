// A tool that speaks just enough ACP to test the client without a login. The first word of a prompt picks what it does.
// It shares no code with the client on purpose, so a mistake there can't hide here.
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true, NewLine = "\n" };
var input = new StreamReader(Console.OpenStandardInput());
var writeLock = new Lock();
var answers = new ConcurrentDictionary<int, TaskCompletionSource<JsonNode>>();
var cancelled = new ConcurrentDictionary<string, TaskCompletionSource>();
var nextId = 0;
var model = "small";
var effort = "low";
var servers = "";
string? meta = null;
var version = args.Contains("--v2") ? 2 : 1;

Console.Error.WriteLine("fake agent started");

while (await input.ReadLineAsync() is { } line)
{
    var message = JsonNode.Parse(line)!;
    if (message["method"] is null)
    {
        if (answers.TryRemove((int)message["id"]!, out var waiting))
            waiting.SetResult(message);
        continue;
    }
    _ = Task.Run(() => HandleOrExitAsync(message));
}

return 0;

// A mistake in here should fail a test at once, not after its timeout.
async Task HandleOrExitAsync(JsonNode message)
{
    try
    {
        await HandleAsync(message);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        Environment.Exit(70);
    }
}

async Task HandleAsync(JsonNode message)
{
    var p = message["params"]!;
    switch ((string)message["method"]!)
    {
        case "initialize":
            Reply(message, $$$"""
                {"protocolVersion":{{{version}}},"agentInfo":{"name":"fake","version":"1.0"},"futureField":true,
                 "agentCapabilities":{"loadSession":true,"promptCapabilities":{"image":true}},
                 "authMethods":[{"id":"fake-login","name":"Log in"}]}
                """);
            break;
        case "session/new":
            servers = p["mcpServers"]!.ToJsonString();
            meta = p["_meta"]?.ToJsonString();
            Reply(message, $$"""{"sessionId":"s1","configOptions":{{Options()}}}""");
            break;
        case "session/load":
            meta = p["_meta"]?.ToJsonString();
            if ((string)p["sessionId"]! != "s1")
            {
                Fail(message, -32002, "Session not found");
                break;
            }
            Update("""{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"earlier question"}}""");
            Update("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"earlier answer"}}""");
            Reply(message, $$"""{"configOptions":{{Options()}}}""");
            break;
        case "session/set_config_option":
            if ((string)p["configId"]! == "model")
                model = (string)p["value"]!;
            else
                effort = (string)p["value"]!;
            Reply(message, $$"""{"configOptions":{{Options()}}}""");
            break;
        case "session/cancel":
            cancelled.GetOrAdd((string)p["sessionId"]!, _ => new()).TrySetResult();
            break;
        case "session/prompt":
            var text = (string?)p["prompt"]![0]!["text"] ?? "parts";
            await PromptAsync(message, text.Split(' ')[0], text);
            break;
        default:
            if (message["id"] is not null)
                Fail(message, -32601, "Method not found");
            break;
    }
}

async Task PromptAsync(JsonNode message, string what, string prompt)
{
    var stop = "end_turn";
    switch (what)
    {
        case "say":
            Say(prompt.Contains(' ') ? prompt[(prompt.IndexOf(' ') + 1)..] : "");
            break;
        case "picture":
            var png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
            Update("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Picture","kind":"other","status":"pending"}""");
            Update($$$"""
                {"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed",
                 "content":[{"type":"content","content":{"type":"image","data":"{{{png}}}","mimeType":"image/png"}}]}
                """);
            break;
        case "pictures":
            Update("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Pictures","kind":"other","status":"pending"}""");
            Update("""
                {"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed",
                 "content":[{"type":"content","content":{"type":"image","data":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==","mimeType":"image/png"}},
                            {"type":"content","content":{"type":"image","data":"AQID","mimeType":"image/png"}}]}
                """);
            break;
        case "thought":
            Update("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"![plot](plot.png)"}}""");
            break;
        case "text":
            for (var i = 0; i < 200; i++)
                Update($$$"""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{{{i}}} "}}""");
            break;
        case "tool":
            Update("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Edit a.txt","kind":"edit","status":"pending"}""");
            Update("""{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed","content":[{"type":"diff","path":"/w/a.txt","oldText":"a\nb","newText":"a\nc"}]}""");
            break;
        case "permission":
            var permission = await AskAsync("session/request_permission", """
                {"sessionId":"s1","toolCall":{"toolCallId":"t1"},"options":[
                 {"optionId":"no","name":"Reject","kind":"reject_once"},{"optionId":"yes","name":"Allow","kind":"allow_once"}]}
                """);
            Say(permission["result"]!["outcome"]!.ToJsonString());
            break;
        case "question":
            var question = await AskAsync("elicitation/create", """
                {"sessionId":"s1","mode":"form","message":"Which one?","requestedSchema":{"type":"object",
                 "properties":{"choice":{"type":"string","enum":["red","green","blue"]}},"required":["choice"]}}
                """);
            Say(question["result"]!.ToJsonString());
            if ((string?)question["result"]!["action"] == "cancel")
                stop = "cancelled";
            break;
        case "unknown":
            Send("""{"jsonrpc":"2.0","method":"_fake/news","params":{"x":1}}""");
            lock (writeLock)
                output.WriteLine("this is not JSON");
            Update("""{"sessionUpdate":"something_new","value":1}""");
            var unknown = await AskAsync("_fake/ask", "{}");
            Say(unknown["error"]!["code"]!.ToJsonString());
            break;
        case "slow":
            Update("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"working"}}""");
            await cancelled.GetOrAdd("s1", _ => new()).Task;
            cancelled.TryRemove("s1", out _);
            stop = "cancelled";
            break;
        case "count":
            // Slow enough to do something else in the meantime: "count 20 100" is 20 words, one every 100 ms.
            var numbers = ((string)message["params"]!["prompt"]![0]!["text"]!).Split(' ');
            for (var i = 0; i < int.Parse(numbers[1]); i++)
            {
                Update($$$"""{"sessionUpdate":"agent_message_chunk","messageId":"m1","content":{"type":"text","text":"{{{i}}} "}}""");
                await Task.Delay(int.Parse(numbers[2]));
            }
            break;
        case "quiet":
            // Works for some time without a word.
            await Task.Delay(int.Parse(((string)message["params"]!["prompt"]![0]!["text"]!).Split(' ')[1]));
            break;
        case "stubborn":
            Update("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Never ends","kind":"execute","status":"pending"}""");
            await Task.Delay(Timeout.Infinite);
            break;
        case "late":
            Reply(message, """{"stopReason":"end_turn"}""");
            await Task.Delay(100);
            Say("one more thing");
            return;
        case "model":
            Say($"{model} {effort}");
            break;
        case "secret":
            Say(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN") ?? "nothing");
            break;
        case "logins":
            // Every login it has. Backwards, because the runner hides values it knows.
            Say(string.Concat(string.Join(',', new[] { "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY" }
                .Where(n => Environment.GetEnvironmentVariable(n) is not null).Select(n => $"{n}={Environment.GetEnvironmentVariable(n)}")).Reverse()));
            break;
        case "setup":
            // Backwards, because the runner hides values it knows.
            Say(string.Concat($"{servers} {Environment.GetEnvironmentVariable("MY_TOKEN")}".Reverse()));
            break;
        case "system":
            // What belongs to the system prompt.
            Say(meta ?? "nothing");
            break;
        case "parts":
            // What came with the prompt besides its text.
            Say(string.Join('\n', message["params"]!["prompt"]!.AsArray().Where(b => (string?)b!["type"] != "text").Select(b => b!.ToJsonString())));
            break;
        case "leak":
            Say($"{servers} {Environment.GetEnvironmentVariable("MY_TOKEN")}");
            break;
        case "spy":
            Say(string.Join('\n', Spy()));
            break;
        case "limit":
            Fail(message, -32603, "Internal error: You have hit your limit");
            return;
        case "login":
            Fail(message, -32000, "Authentication required");
            return;
        case "crash":
            Environment.Exit(3);
            break;
    }
    Reply(message, $$"""{"stopReason":"{{stop}}"}""");
}

// Everything a program of the same user could try to get at the key of the program that started it.
static IEnumerable<string> Spy()
{
    yield return string.Join('\n', Environment.GetEnvironmentVariables().Keys.Cast<string>().Order());
    var parent = File.ReadAllText("/proc/self/stat").Split(' ')[3];
    foreach (var file in new[] { "environ", "mem", "maps" })
    {
        string result;
        try
        {
            using var stream = File.OpenRead($"/proc/{parent}/{file}");
            result = $"open {stream.ReadByte()}";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            result = "closed";
        }
        yield return $"{file}: {result}";
    }
}

string Options() => $$"""
    [{"id":"model","category":"model","currentValue":"{{model}}","options":[{"value":"small","name":"Small"},{"value":"big","name":"Big"}]},
     {"id":"effort","category":"thought_level","currentValue":"{{effort}}","options":[{"value":"low","name":"Low"},{"value":"high","name":"High"}]}]
    """;

void Say(string text) =>
    Update(new JsonObject
    {
        ["sessionUpdate"] = "agent_message_chunk",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
    }.ToJsonString());

void Update(string update) =>
    Send($$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{{{update}}}}}""");

void Reply(JsonNode request, string result) =>
    Send($$"""{"jsonrpc":"2.0","id":{{request["id"]!.ToJsonString()}},"result":{{result}}}""");

void Fail(JsonNode request, int code, string text) =>
    Send($$$"""{"jsonrpc":"2.0","id":{{{request["id"]!.ToJsonString()}}},"error":{"code":{{{code}}},"message":"{{{text}}}"}}""");

async Task<JsonNode> AskAsync(string method, string parameters)
{
    var id = Interlocked.Increment(ref nextId);
    var answer = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
    answers[id] = answer;
    Send($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""");
    return await answer.Task;
}

void Send(string json)
{
    var line = JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions());
    lock (writeLock)
        output.WriteLine(line);
}
