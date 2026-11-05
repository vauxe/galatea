# Galatea

Galatea is a single-user local model harness for conversations, tools, and continued tasks.
It saves conversation and action history for inspection and recovery.
[Implementation status](docs/status.md) lists implementation gaps, compatibility limits, and verification boundaries.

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
Workspace tasks normally use a configured [Docker Sandbox](docs/layout-and-config.md#docker-sandbox-and-local-tools).
Optional [host execution](docs/shell.md#host-execution) reviews each command and stdin action.
Docker Sandbox enforces the configured task scope. Approved host commands use the backend account permissions and inherited environment.
Keep backend programs and application data outside writable sandbox mounts.

Enter `/` to find actions. Use `/quit` to exit.
Default launch owns the backend; exiting stops its execution.
The [operations guide](docs/operations.md) explains shared hosts, tool setup, goals, and recovery.
The [terminal guide](docs/terminal-client.md) describes shortcuts and local commands.

Add preferences or a fictional role through [user instructions](docs/layout-and-config.md#user-instructions).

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
  [client testing and acceptance](docs/client-acceptance.md), [avatar](docs/avatar.md).
- Avatar quality work: [visual quality plan](docs/avatar-quality-plan.md).
- Source navigation: [Core](src/Galatea.Runtime/Core/README.md),
  [Runtime](src/Galatea.Runtime/README.md), [App](src/Galatea.App/README.md),
  [Protocol](src/Galatea.App/Protocol/README.md), [Terminal](src/Galatea.App/Terminal/README.md),
  [Tui](src/Galatea.App/Tui/README.md).

Contributing: [workflow and checks](AGENTS.md), [contribution guide](CONTRIBUTING.md).
