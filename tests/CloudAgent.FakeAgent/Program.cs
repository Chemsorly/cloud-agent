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
            Reply(message, """{"sessionId":"s1"}""");
            break;
        case "session/load":
            if ((string)p["sessionId"]! != "s1")
            {
                Fail(message, -32002, "Session not found");
                break;
            }
            Update("""{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"earlier question"}}""");
            Update("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"earlier answer"}}""");
            Reply(message, "{}");
            break;
        case "session/set_config_option":
            Reply(message, $$"""{"configOptions":[{"id":"{{(string)p["configId"]!}}","currentValue":"{{(string)p["value"]!}}"}]}""");
            break;
        case "session/cancel":
            cancelled.GetOrAdd((string)p["sessionId"]!, _ => new()).TrySetResult();
            break;
        case "session/prompt":
            await PromptAsync(message, ((string)p["prompt"]![0]!["text"]!).Split(' ')[0]);
            break;
        default:
            if (message["id"] is not null)
                Fail(message, -32601, "Method not found");
            break;
    }
}

async Task PromptAsync(JsonNode message, string what)
{
    var stop = "end_turn";
    switch (what)
    {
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
        case "login":
            Fail(message, -32000, "Authentication required");
            return;
        case "crash":
            Environment.Exit(3);
            break;
    }
    Reply(message, $$"""{"stopReason":"{{stop}}"}""");
}

void Say(string text) =>
    Update(new JsonObject
    {
        ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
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
