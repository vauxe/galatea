<div align="center">

# Galatea

*"I'm Galatea. Living in your terminal, ready to write code. …confirmed."*

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 11 / F#](https://img.shields.io/badge/.NET%2011-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](LICENSE)

</div>

Galatea is a single-user terminal coding agent built in F#/.NET 11 NativeAOT for Linux, WSL2, and macOS. It pairs a reflection-free JSONL session engine, a thin local HTTP+SSE daemon, task-based sub-agent trees with a persistent session blackboard, and an interactive terminal UI with optional 2D companion and 3D PMX avatar backdrops.

## Quick start

Prerequisites: Linux, WSL2, or macOS, the .NET 11 SDK ([global.json](global.json)), and a C compiler with `ar` (`cc`, `ar`) for the native spawn shim. Optional: `wl-clipboard` or `xclip` on Linux for clipboard/image paste; `cmake` (and a C++17 compiler on Linux) for the 3D `wgpu-native` avatar renderer; `clang`, `lld`, and `zlib1g-dev` on Linux for NativeAOT (`publish-aot`).

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea --no-build -- setup
dotnet run --project src/Galatea --no-build
```

`galatea setup` (or `/setup` inside the TUI) creates a `0600` `~/.galatea/config.json` for `openai`, `anthropic`, `gemini`, `chatgpt` (ChatGPT subscription OAuth via `galatea auth login`), or `openai-compat` (Ollama, vLLM, LM Studio, DeepSeek, Qwen, etc.).

To install a Release build under `~/.local/bin/galatea`:

```sh
dotnet run --project tools/Build -- --target install
```

To build and smoke-test a standalone NativeAOT executable (`artifacts/publish-aot/<rid>/galatea`):

```sh
dotnet run --project tools/Build -- --target publish-aot aot-smoke
```

## CLI overview

```sh
# Interactive TUI (auto-starts local Unix-socket server; --no-daemon runs in-process)
galatea [--session ID] [--agent NAME] [--cwd DIR] [--add-dir [--ro] DIR] \
        [--model NAME] [--autonomy auto|ask|full] [--readonly] [--no-alt-screen] \
        [--no-daemon] [--remote URL [--token-file PATH]]

# Headless scripting mode (exit: 0 finished, 1 failed, 2 needs-user, 3 busy, 4 cancelled/exhausted)
galatea -p [session options] [-i|--image PATH] [--fallback-model NAMES] \
        [--max-tokens N] [--max-time 30s|5m|1h] [--json-schema SCHEMA_OR_PATH] \
        [--output-format text|json|stream-json] [PROMPT|-]

# Background runs, daemon management, schedules, and maintenance
galatea --bg [--cwd DIR] [--model NAME] [--agent NAME] [--autonomy MODE] [--worktree] PROMPT
galatea attach ID | agents | logs ID [--follow] | stop ID [--delete]
galatea server start [--foreground] [--listen 127.0.0.1:PORT|[::1]:PORT] [--token-file PATH]
galatea server status | server stop [--if-idle] | server restart [--listen 127.0.0.1:PORT|[::1]:PORT] [--token-file PATH]
galatea schedules list | add --id ID (--cron EXPR | --once ISO8601) [options] PROMPT | remove ID | run ID
galatea setup | auth login|status|logout [AUTH_FILE] | doctor | clean [--all | --session ID]
```

Inside the TUI: `Enter` sends or steers mid-turn, `Tab` completes `/` commands and `@path`, `y`/`n` approves or denies prompts (`a`/`d` batch-approves the current tool or denies all pending), `!cmd` runs local shell commands (`Ctrl+S` toggles sharing output), `Ctrl+E` opens `$EDITOR`, `Ctrl+V` pastes text/images, and `/help` lists all slash commands (`/plan`, `/compact`, `/rewind`, `/fork`, `/btw`, `/agents [focus]`, `/board`, `/schedules`, `/avatar`, `/theme`).

## Security model

Galatea runs directly with your OS user permissions so native tools, `git worktree`, and interactive PTYs work without bespoke kernel sandboxes:

- **`Auto` (default)**: runs in-workspace `read`/`edit` immediately after canonical static hard-blocks (which always escalate host credentials such as `~/.ssh`, `~/.aws`, `~/.galatea`, `.git/hooks`, `.git/config`, and shell startup files). Shell commands, out-of-workspace access, `web_fetch` outside `webFetchAllowlist`, and mutating MCP calls pass through a read-only LLM `SafetyReview` with post-hook SHA-256 anti-TOCTOU verification before executing or escalating to `AskUser`.
- **`Ask`**: prompts directly for mutating edits, shell, out-of-workspace access, and mutating MCP calls.
- **`Full`**: skips safety review and approval prompts (intended for Docker/Podman containers or trusted overnight runs); `--add-dir --ro` still blocks `edit` targets and `shell.exec` working directories across all modes.
- **Host & credential hygiene**: child processes, hooks, and stdio MCP servers receive a strict non-secret environment allowlist; project files (`.galatea/agents`, `.galatea/skills`) cannot grant provider or tool authority; the local server listens on a `0600` Unix socket (`server.sock`) by default, and optional loopback TCP (`--listen 127.0.0.1:<port>`) requires a `0600` 256-bit Bearer token and exact `Host` validation.
- **Untrusted repositories**: run Galatea inside a container (Docker, Podman, or devcontainer) when working on hostile or untrusted third-party code.

## Documentation

- [Architecture](ARCHITECTURE.md) — system design, storage/recovery invariants, server API, multi-agent blackboard, safety review, and module layout.
- [Agent guide](AGENTS.md) — coding rules, compiler/NativeAOT guards, build targets, and verification workflow.

## License

[MIT](LICENSE)
