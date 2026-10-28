# Galatea

Galatea is a local model harness for conversations, tools, and continued tasks.
It saves conversation and action history for inspection and recovery.
The execution loop records native model tool calls and their results.
[Architecture](ARCHITECTURE.md) defines the target design.
[Implementation status](docs/status.md) lists implementation gaps, compatibility limits, and verification boundaries.
The quick start and operational guides describe the running code.

## Quick start

1. Install the .NET SDK version specified in `global.json`.
2. Run these commands from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project src/Galatea.App --no-build
```

The first launch creates configuration in the [application data directory](docs/layout-and-config.md#application-data).
The default echo model needs no credentials.

3. Type `Hello`.
4. Press Enter.

The model replies with the same text. This checks communication between the client and backend.
The echo model does not use tools.
[Use a real model provider](docs/operations.md#use-a-real-model-provider) explains how to configure a model for tasks.

In the terminal client, Enter sends a message. Alt+Enter inserts a newline.
Ctrl+C closes an open picker or Settings.
In the conversation, Ctrl+C interrupts execution, clears idle input, or exits from an empty composer.
Unsent references prevent keyboard exit. The `/quit` command leaves the client.

Status shows Standalone or Shared. The Quit description states whether exit stops Runtime or only disconnects this client.
Use `/quit-agent` to stop the connected host and all its Sessions.
Unfinished Goals remain saved for explicit resume after restart.

Use `/sessions` to open an existing conversation.
Use `/clear` to start a new conversation.
Enter `/` to find other actions.

Use `!ls` for a [local, noninteractive command](docs/terminal-client.md#user-shell-commands).
The client stays usable while the command runs.
In Shell mode, Ctrl+C cancels the command.
To return to message mode, press Esc or press Backspace on an empty command.
The displayed sharing choice controls whether the captured result enters the model context.

Default launch runs Runtime and its client in one foreground process.
Closing this client stops its Runtime.
For standalone scripts, pipe plain text or JSONL requests into the default command.
After EOF, it emits JSONL until accepted work completes or requires further input, resources, or recovery.
Incomplete work produces a nonzero exit status.

JSONL requests that create a conversation must include an absolute `workdir`.
The [operations guide](docs/operations.md) describes executable commands.

Use `dotnet run --project src/Galatea.App -- serve` to run the backend in the foreground.
Use `dotnet run --project src/Galatea.App -- open` to attach a terminal client or a script to that host.
Closing an attached client leaves the shared host running.
Attached scripts wait for pending request responses before exit.
`open` requires a running host; it never starts one.
The obsolete `--idle-exit` and `--detach` flags are rejected.

A Session is a conversation with its own history and permissions.
New local Sessions use the client's current directory for file tools by default.
The operations guide explains [model setup](docs/operations.md#use-a-real-model-provider) and [tool setup](docs/operations.md#give-the-agent-local-file-access).
[Project configuration](docs/layout-and-config.md#project-configuration) defines workspace model defaults for new conversations.

Add preferences or a fictional role to the optional user-level `AGENTS.md`.
[User instructions](docs/layout-and-config.md#user-instructions) explains this file.

An optional [terminal avatar](docs/avatar.md) can display a local 3D character above the real conversation.
It is disabled by default and requires user-supplied model assets and a compatible GPU.

## Documentation

- Start here: [operations](docs/operations.md),
  [configuration](docs/layout-and-config.md), [security](SECURITY.md).
- Design: [architecture](ARCHITECTURE.md), [implementation status](docs/status.md),
  [evaluation](docs/evaluation.md).
- Model loop: [context and memory](docs/memory.md),
  [providers](docs/providers.md), [tools](docs/tool-interface.md).
- Execution: [delegation](docs/subagents.md), [shell](docs/shell.md),
  [process and network boundary](docs/sandbox.md).
- Interface: [client protocol](docs/client.md),
  [terminal interactions](docs/terminal-client.md),
  [client architecture](docs/client-architecture.md),
  [client testing and acceptance](docs/client-acceptance.md).
- Source navigation: [Core](src/Galatea.Runtime/Core/README.md),
  [Runtime](src/Galatea.Runtime/README.md), [App](src/Galatea.App/README.md),
  [Protocol](src/Galatea.App/Protocol/README.md), [Terminal](src/Galatea.App/Terminal/README.md),
  [Tui](src/Galatea.App/Tui/README.md).

Contributing: [workflow and checks](AGENTS.md), [contribution guide](CONTRIBUTING.md).
