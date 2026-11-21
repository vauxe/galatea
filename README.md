# Galatea

Galatea is a single-user local harness for working with a language model through conversations and tools.
It saves every conversation and tool result for inspection, rewind, and recovery.
[Implementation status](docs/status.md) lists implementation gaps, compatibility limits, and verification boundaries.

## Quick start

1. Install the .NET SDK version specified in `global.json`.
2. Run these commands from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project src/Galatea.App --no-build
```

The first launch creates configuration in the [application data directory](docs/configuration.md#application-data).
The default echo model needs no credentials.

3. Type `Hello`.
4. Press Enter.

The model replies with the same text, which checks that the client and backend communicate. The echo model does not use tools.
[Model providers](docs/configuration.md#model-providers) explains how to configure a real model.

With a real model, the agent reads and edits files and runs shell commands in the conversation's working directory.
Each action follows the [permission mode and rules](docs/configuration.md#permissions): by default the client asks before edits and commands.
Commands run on the host unless a [Docker Sandbox](docs/execution.md#docker-sandbox) is configured.

Press `Ctrl+P` to find actions. Choose **Quit** to leave. Conversations run in a background host that keeps working after you leave; when work is running, Quit asks whether to keep it or stop it.
Run `galatea attach` to return, more than once for several identical windows, and `galatea stop` to stop the host. See [commands](docs/configuration.md#commands).
The [terminal guide](docs/terminal-client.md) describes shortcuts and local commands.
Add preferences or a fictional role through [user instructions](docs/configuration.md#user-and-workspace-instructions).

An optional [terminal avatar](docs/avatar.md) can display a local 3D character above the conversation.
It is disabled by default and requires user-supplied model assets and a compatible GPU.

## Documentation

- Start here: [configuration and operation](docs/configuration.md), [security](SECURITY.md).
- Design: [architecture](ARCHITECTURE.md), [implementation status](docs/status.md).
- Agent: [agent core](docs/agent.md), [providers](docs/providers.md), [execution](docs/execution.md).
- Interface: [client protocol](docs/client.md), [terminal interactions](docs/terminal-client.md),
  [client architecture](src/Galatea.App/Tui/README.md), [avatar](docs/avatar.md).
- Source navigation: [App](src/Galatea.App/README.md), [Protocol](src/Galatea.App/Protocol/README.md),
  [Terminal](src/Galatea.App/Terminal/README.md), [Tui](src/Galatea.App/Tui/README.md).

Contributing: [workflow and checks](AGENTS.md), [testing](docs/testing.md), [contribution guide](CONTRIBUTING.md).
