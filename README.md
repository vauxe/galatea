# Galatea

Galatea is a single-user local harness for working with a language model through conversations and tools.
It saves every conversation and tool result for inspection, rewind, and recovery.
[Implementation status](docs/status.md) lists implementation gaps, compatibility limits, and verification boundaries.

## Quick start

Galatea runs on Linux, WSL2, and macOS.

1. Install the .NET SDK version specified in `global.json`.
2. On Linux and WSL2, install bubblewrap (for example, `sudo apt install bubblewrap`). On macOS, Galatea uses the system's `sandbox-exec`.
3. Run these commands from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project src/Galatea.App --no-build
```

The first launch creates an empty `config.json` in the [application data directory](docs/configuration.md#application-data).

4. Open `/config` and choose a provider and model. Galatea supports `anthropic`, `openai`, `openai-compat`, and `chatgpt`.
5. Set up the provider's credentials and restart the host. See [Model providers](docs/configuration.md#model-providers).
6. Type a message and press Enter.

The agent reads and edits files and runs shell commands in the conversation's working directory.
Shell commands can run immediately in the background, and the final tool batch waits up to three seconds for shell output.
The [permission mode and rules](docs/configuration.md#permissions) allow workspace edits by default and ask about edits outside the workspace or in protected paths.
Agent shell commands run in the [OS workspace write sandbox](docs/execution.md#workspace-write-sandbox).

Press `Ctrl+P` to find actions or use `/exit` to leave. Each `GALATEA_HOME` has one host. Clients attach through the private `host.sock` Unix socket. The background host keeps conversations and tasks running after the terminal closes. If work is running, `/exit` asks whether to keep it or stop it.
Run `galatea attach` to return, more than once for several identical windows, and `galatea stop` to stop the host. See [commands](docs/configuration.md#commands).
The [terminal guide](docs/terminal-client.md) describes shortcuts and local commands.
Add preferences or a fictional role through [user instructions](docs/configuration.md#user-and-workspace-instructions).
Save persistent notes for a working directory in its [workspace memory file](docs/configuration.md#workspace-memory).
Configure [lifecycle hooks](docs/configuration.md#lifecycle-hooks) in your user configuration to run your own checks during a Session.

An optional [terminal avatar](docs/avatar.md) can display a local 3D character behind the full terminal interface.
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
