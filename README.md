# Cloud Agent

Self-hosted agent sessions in the browser: start a task, turn the device off, and go on from any other device.

Each session runs in its own throwaway pod on Kubernetes and keeps its files on a drive of its own. When nobody needs it, the pod
goes away and the drive stays. The first supported agent is Claude Code, on your own subscription; OpenCode comes next.

**Status:** under construction. How it is installed is in [docs/install.md](docs/install.md).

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
