# Cloud Agent

Self-hosted agent sessions in the browser: start a task, turn the device off, and go on from any other device.

Each session runs in its own throwaway pod on Kubernetes and keeps its files on a drive of its own. When nobody needs it, the pod
goes away and the drive stays. The next message starts a new pod, and the agent still knows everything.

- **Nothing runs on your device.** The work goes on without a browser. Every device shows the same chat, also in the middle of an answer.
- **The list shows what needs you:** questions, results you haven't seen, and sessions that can't start.
- **Files:** attach some, look through those of a session, and download them. They can outlive their session, and a new one can go on with
  them, for example when a chat has gone wrong.
- **Each session has its own machine:** CPU, memory, drive and processor type.
- **Your instructions and variables** are in every session. With a token in `GH_TOKEN`, `git` can use GitHub.
- **MCP servers:** set up once with their tokens and what the agent should know about them, chosen for each session.
- **Closed off:** sessions reach the internet, but not your private network.

The agent is Claude Code, on your own subscription or an API key, or OpenCode with a provider of your choice. The login is one for the installation, or one
for each person.

**Status:** a personal project to play around with. It works, but there is no support, and things change without notice.
There is no licence.

## Try it

Without a cluster, a login or a subscription: everything runs on one machine with a small scripted agent, and is gone when it ends. It needs
the .NET 11 SDK, Docker and Linux (on Windows: WSL).

```sh
dotnet run --project tests/CloudAgent.Local
```

Then open http://localhost:8080. The first word of a message picks what the agent does, for example `tool`, `question` or `count 50 100`.

For real use on a cluster, see [docs/install.md](docs/install.md).

## Projects

| Project | Content |
|---|---|
| `CloudAgent.Contracts` | Event format and API types |
| `CloudAgent.Api` | Sessions, chat log and login; serves the web app |
| `CloudAgent.Web` | Web app, Blazor WebAssembly |
| `CloudAgent.Chat` | Chat view as a component library |
| `CloudAgent.Controller` | Creates and deletes the pods and drives |
| `CloudAgent.Runner` | Runs in the pod, between the agent and the API |
| `CloudAgent.Acp` | Client for the [Agent Client Protocol](https://agentclientprotocol.com) |
| `CloudAgent.AcpProbe` | Checks how a real agent speaks the protocol |

## Build and test

With the .NET 11 SDK:

```sh
dotnet test CloudAgent.slnx
```

The tests need Docker, for a Postgres of their own, but no login. They use a small scripted agent, `tests/CloudAgent.FakeAgent`.

On a machine without Docker:

```sh
dotnet test CloudAgent.slnx --filter Category!=E2E
```

This leaves out `CloudAgent.Api.Tests`, `CloudAgent.System.Tests` and `CloudAgent.Cluster.Tests`. A test that needs Docker belongs in one
of these three.
