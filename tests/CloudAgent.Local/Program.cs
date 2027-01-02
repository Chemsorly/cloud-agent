// Everything on one machine, to try things out while working on them: real API, Controller and runner, with the scripted agent.
// Without a cluster, without a login, and everything is gone when it ends.
using CloudAgent.TestHost;
using Testcontainers.PostgreSql;

const int port = 8080;
await using var postgres = new PostgreSqlBuilder("postgres:19-alpine").Build();
await postgres.StartAsync();
await using var installation = await Installation.StartAsync(postgres.GetConnectionString(), withRunners: true,
    new Dictionary<string, string> { [TestLogin.EverybodyIs] = "you", ["CanShareStorage"] = "true" }, port);

Console.WriteLine($"""

                   Ready on http://localhost:{port}
                   The first word of a prompt picks what the agent does: text, tool, permission, question, slow, model,
                   count 50 100, crash, limit, login, ... All of them are in tests/CloudAgent.FakeAgent.
                   """);

var end = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => (e.Cancel, _) = (true, end.TrySetResult());
using var terminated = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, _ => end.TrySetResult());
await end.Task;
