# Galatea

Galatea is a self-hosted AI agent that uses tools to complete tasks. It saves
conversations and action history so it can resume work after a restart.

Native model tool calls run through a durable execution loop. See
[implementation status](docs/status.md) for verified capabilities and deployment
limitations.

## Quick start

Install the .NET SDK pinned by `global.json`, then run from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project src/Galatea.App --no-build
```

First launch initializes the [application data directory](docs/layout-and-config.md#application-data)
with a local echo model that needs no credentials. Type in the terminal client
and press Enter to send; Alt+Enter inserts a newline. Ctrl+C closes an open picker
or Settings. In the conversation it interrupts execution, clears idle input, or
exits from an empty composer. Unsent references
prevent keyboard exit; `/quit` explicitly leaves the client. Use
`/sessions` to open an existing conversation, or `/` to find other actions.
Use `!ls` for a [local, noninteractive command](docs/client.md#user-shell-commands).
The client stays usable while it runs; Ctrl+C cancels the command in Shell mode.
Use Esc or Backspace on an empty command to return to message mode. The displayed
sharing choice controls whether the captured result enters the model context.
The client connects to the shared backend or starts it automatically. Closing
the client does not cancel admitted work. For scripts, use `open` for a JSONL
connection or `--request '<json>'` for one admission receipt or query response; see the
[client protocol](docs/client.md).

Use `dotnet run --project src/Galatea.App -- serve` to keep the backend running
in the foreground, or `serve --idle-exit` to stop after clients and pending work
are gone.

New local Sessions use the client's current directory for file tools by default.
See the operations guide for [a real model](docs/operations.md#use-a-real-model-provider) and
[tool configuration](docs/operations.md#give-the-agent-local-file-access).
Use [project configuration](docs/layout-and-config.md#project-configuration)
for workspace-specific model defaults on new conversations.

To test streaming reasoning summaries and a complete tool round without a model
account, use the [local Responses simulator](eval/README.md#manual-responses-stream-simulator).
It opens the real terminal client and saves request and response artifacts.

## Documentation

- Start here: [operations](docs/operations.md),
  [configuration](docs/layout-and-config.md), [security](SECURITY.md).
- Design: [architecture](ARCHITECTURE.md), [implementation status](docs/status.md),
  [evaluation](docs/evaluation.md).
- Model loop: [context and memory](docs/memory.md),
  [providers](docs/providers.md), [tools](docs/tool-interface.md).
- Execution: [delegation](docs/subagents.md), [shell](docs/shell.md),
  [process and network boundary](docs/sandbox.md).
- Interface: [client protocol and terminal](docs/client.md).

Contributing: [workflow and checks](AGENTS.md), [contribution guide](CONTRIBUTING.md).
