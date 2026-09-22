# Galatea

Galatea is a self-hosted AI agent that uses tools to complete tasks. It saves
conversations and action history so it can resume work after a restart.

The implementation is being rebuilt around native model tool calls and a
durable execution loop. See [implementation status](docs/status.md) for the
capabilities connected in the current branch and the remaining work.

## Quick start

Install the .NET SDK pinned by `global.json`, then run from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project src/Galatea.App --no-build
```

First launch initializes the [application data directory](docs/layout-and-config.md#application-data)
with a local echo model that needs no credentials. Type in the terminal client
and press Enter to send; Alt+Enter inserts a newline and Ctrl+C leaves the
client. Use `/sessions` and `/session <selector>` to resume a conversation.
The client connects to a running service or starts `open` automatically.
For scripts, use `open` for a persistent JSONL connection, or
`--request '<json>'` for one admission receipt or query response; see the
[client protocol](docs/client.md).

Use `dotnet run --project src/Galatea.App -- serve` to keep the agent running
while local clients connect through its Unix socket.

File tools use the invocation directory by default. See the operations guide
for [a real model](docs/operations.md#use-a-real-model-provider) and
[tool configuration](docs/operations.md#give-the-agent-local-file-access).

## Documentation

- Start here: [operations](docs/operations.md),
  [configuration](docs/layout-and-config.md), [security](SECURITY.md).
- Design: [architecture](ARCHITECTURE.md), [implementation status](docs/status.md),
  [refactoring plan](docs/refactoring-plan.md), [evaluation](docs/evaluation.md).
- Model loop: [context and memory](docs/memory.md),
  [providers](docs/providers.md), [tools](docs/tool-interface.md).
- Execution: [delegation](docs/subagents.md), [shell](docs/shell.md),
  [process and network boundary](docs/sandbox.md).
- Interface: [client protocol and terminal](docs/client.md).

Contributing: [workflow and checks](AGENTS.md), [contribution guide](CONTRIBUTING.md).
