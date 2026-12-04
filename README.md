<div align="center">

# Galatea

*"I'm Galatea. Living in your terminal, ready to write code. …confirmed."*

**English** · [简体中文](docs/i18n/README.zh-CN.md) · [日本語](docs/i18n/README.ja.md) · [한국어](docs/i18n/README.ko.md)

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 11 / F#](https://img.shields.io/badge/.NET%2011-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](LICENSE)

</div>

> Hand me a local 3D PMX model and I can sit behind the terminal too ([setup](docs/avatar.md)). …standing by.

## Quick start

For a source build, install Linux, WSL2, or macOS, the .NET 11 SDK (11.0.100+, [global.json](global.json)), and `bubblewrap` on Linux/WSL2. Optional on Linux: `wl-clipboard` or `xclip` for local clipboard and image paste. For the 3D avatar renderer: `cmake` and a C/C++ compiler ([details](docs/avatar.md)).

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

On first launch with no model configured, the setup wizard opens automatically (press `Esc` to skip). Run `galatea setup` or `/setup` to configure a model, credentials, and an optional 2D companion. `Ctrl+P` opens commands. `galatea -p` runs from scripts. …complete.

On Linux x64, build and test the standalone executable with the following command. Copy `artifacts/publish-aot/linux-x64/galatea` to run it without installing .NET. See [build prerequisites](docs/configuration.md#standalone-executable) and [qualification results](docs/status.md#standalone-executable).

```sh
dotnet run --project tools/Build -- --target publish-aot aot-smoke
```

## Docs

| | |
|---|---|
| **Start & status** | [Configuration & commands](docs/configuration.md) · [Implementation status](docs/status.md) · [Security](SECURITY.md) |
| **Terminal & avatar** | [Terminal client](docs/terminal-client.md) · [TUI architecture](docs/tui-architecture.md) · [Terminal avatar](docs/avatar.md) · [Avatar architecture](docs/avatar-architecture.md) |
| **Core** | [Architecture](ARCHITECTURE.md) · [Agent core](docs/agent.md) · [Providers](docs/providers.md) · [Execution](docs/execution.md) · [Client protocol](docs/client.md) |
| **Contributing** | [Agent workflow](AGENTS.md) · [Testing](docs/testing.md) · [Contribution guide](CONTRIBUTING.md) |

## License

[MIT](LICENSE)
