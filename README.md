# Galatea

Galatea is a single-user local harness for working with language models through conversations and tools. It persists every conversation and tool result in SQLite for inspection, rewind, fork, and crash recovery.

See [Implementation status](docs/status.md) for current gaps, compatibility limits, and verification boundaries.

## Quick start

Galatea supports Linux, WSL2, and macOS.

1. Install the .NET SDK version pinned in `global.json`.
2. On Linux and WSL2, install bubblewrap (for example, `sudo apt install bubblewrap`). On macOS, Galatea uses `/usr/bin/sandbox-exec`.
3. Restore, build, and launch from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

The first launch creates an empty `config.json` in the [application data directory](docs/configuration.md#application-data).

4. Open `/config` and choose a provider (`anthropic`, `openai`, `openai-compat`, or `chatgpt`) and model.
5. Configure provider credentials and restart the host. See [Model providers](docs/configuration.md#model-providers).
6. Type a message and press Enter.

By default, the agent can read and edit files in the working directory and run commands inside the [OS workspace write sandbox](docs/execution.md#workspace-write-sandbox). Edits outside the workspace or in protected paths prompt for approval; see [permissions](docs/configuration.md#permissions). Shell calls can run immediately in the background, and the final batch of a turn waits up to three seconds before moving a running command to the background.

Press `Ctrl+P` to search commands or `/exit` to leave. Each `GALATEA_HOME` runs one background host over the private `host.sock` Unix socket, keeping conversations and tasks alive after the terminal closes. Run `galatea attach` to reconnect (including from multiple windows) and `galatea stop` to shut down the host; see [commands](docs/configuration.md#commands).

For daily use, see the [terminal client guide](docs/terminal-client.md), [user and workspace instructions](docs/configuration.md#user-and-workspace-instructions), [workspace memory](docs/configuration.md#workspace-memory), and [lifecycle hooks](docs/configuration.md#lifecycle-hooks).

An optional [terminal avatar](docs/avatar.md) renders a local 3D character behind the terminal UI. It is disabled by default and requires user-supplied PMX assets and a compatible GPU.

## Documentation

- **Start here**: [configuration and operation](docs/configuration.md), [security](SECURITY.md)
- **Design**: [architecture](ARCHITECTURE.md), [implementation status](docs/status.md)
- **Agent**: [agent core](docs/agent.md), [providers](docs/providers.md), [execution](docs/execution.md)
- **Interface**: [client protocol](docs/client.md), [terminal client](docs/terminal-client.md), [TUI architecture](docs/tui-architecture.md)
- **Avatar**: [terminal avatar](docs/avatar.md), [avatar architecture](docs/avatar-architecture.md)
- **Contributing**: [agent workflow and checks](AGENTS.md), [testing](docs/testing.md), [contribution guide](CONTRIBUTING.md)
