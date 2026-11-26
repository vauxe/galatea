<div align="center">

# Galatea

A persistent, local AI agent for your terminal.

**English** · [简体中文](docs/i18n/README.zh-CN.md) · [日本語](docs/i18n/README.ja.md) · [한국어](docs/i18n/README.ko.md)

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](LICENSE)

</div>

> [!NOTE]
> See [Implementation status](docs/status.md) for current gaps, compatibility limits, and verification boundaries.

## Why Galatea

- **Survives closed terminals** — A local background host keeps tasks and subagents running after you close the window. Reattach anytime from one or more terminals with `galatea attach`.
- **Rewind, fork, and honest recovery** — Every turn and tool output stays local for search, conversation rewind, and branching. Interrupted actions are marked unknown rather than silently replayed.
- **Hard local boundaries** — Shell commands stay inside an [offline OS workspace sandbox](docs/execution.md#workspace-write-sandbox) by default, actions outside that scope follow the [permission policy](docs/configuration.md#permissions), and untrusted text can never grant permissions.
- **Optional 3D avatar** — Load a local PMX model to render an interactive character behind the terminal UI (off by default; see [Terminal avatar](docs/avatar.md)).

## Quick start

Requires Linux, WSL2, or macOS, a stable .NET 10.0 SDK (10.0.300 or later) selected by [global.json](global.json), and `bubblewrap` on Linux/WSL2 (macOS uses `/usr/bin/sandbox-exec`).

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

1. First launch creates `config.json` in the [application data directory](docs/configuration.md#application-data). Run `/config` to pick a provider (`anthropic`, `openai`, `openai-compat`, or `chatgpt`) and model.
2. Add credentials and start a new Session. Restart the host if you exported credentials after it launched. See [Model providers](docs/configuration.md#model-providers).
3. Start chatting. Press `Ctrl+P` for commands, `/exit` to detach or quit, or `galatea attach` to reconnect (see [commands](docs/configuration.md#commands)).

For non-interactive runs, use `galatea -p`. See [Print mode](docs/configuration.md#one-shot-execution) for piped prompts, output formats, and Session selection.

## Documentation

| Area | Documents |
|---|---|
| **Start here** | [Configuration and operation](docs/configuration.md) · [Security](SECURITY.md) |
| **Design** | [Architecture](ARCHITECTURE.md) · [Implementation status](docs/status.md) |
| **Agent** | [Agent core](docs/agent.md) · [Providers](docs/providers.md) · [Execution](docs/execution.md) |
| **Interface** | [Client protocol](docs/client.md) · [Terminal client](docs/terminal-client.md) · [TUI architecture](docs/tui-architecture.md) |
| **Avatar** | [Terminal avatar](docs/avatar.md) · [Avatar architecture](docs/avatar-architecture.md) |
| **Contributing** | [Agent workflow and checks](AGENTS.md) · [Testing](docs/testing.md) · [Contribution guide](CONTRIBUTING.md) |

## License

[MIT](LICENSE)
