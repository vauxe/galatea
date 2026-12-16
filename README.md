<div align="center">

# Galatea

*"I'm Galatea. Living in your terminal, ready to write code. …confirmed."*

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 11 / F#](https://img.shields.io/badge/.NET%2011-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](LICENSE)

</div>

Galatea is a single-user terminal coding agent built in F#/.NET 11 NativeAOT for Linux, WSL2, and macOS. It pairs a reflection-free JSONL session engine, a thin local HTTP+SSE daemon, task-based sub-agent trees with isolated shared handoff directories, a transparent external OS sandbox, and an interactive terminal UI with optional 2D companion and 3D PMX/VRM avatar backdrops.

## Quick start

Prerequisites: Linux, WSL2, or macOS, the .NET 11 SDK ([global.json](global.json)), a C compiler with `ar` (`cc`, `ar`) for the native spawn shim, and `bwrap` (bubblewrap) on Linux/WSL2 for confined shell execution (macOS uses built-in `/usr/bin/sandbox-exec`).

Optional toolchains:
- **Linux clipboard/image paste**: `wl-clipboard` or `xclip`.
- **3D `wgpu-native` avatar renderer (`avatar-native`)**: `cmake` (plus a C++17 compiler on Linux; downloads a pinned `wgpu-native` archive on first build).
- **NativeAOT (`publish-aot`)**: includes `avatar-native`, plus `clang`, `zlib1g-dev`, `binutils` (`readelf`), and `lld` (recommended) on Linux.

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

## CLI and TUI

```sh
# Interactive TUI (auto-starts local Unix-socket daemon; --no-daemon runs in-process)
galatea [--session ID] [--cwd DIR] [--model NAME] [--autonomy auto|ask|full] [--readonly]

# Headless scripting (exit: 0 finished, 1 failed, 2 needs-user, 3 busy, 4 cancelled/exhausted)
galatea -p [--output-format text|json|stream-json] [--json-schema SCHEMA_OR_PATH] [PROMPT|-]

# Background runs, daemon management, schedules, and maintenance
galatea --bg [--worktree] PROMPT
galatea attach ID | agents | logs ID [--follow] | stop ID [--delete]
galatea server start|status|stop|restart
galatea schedules list|add|remove|run
galatea setup | auth login|status|logout | doctor | clean [--all | --session ID]
```

Run `galatea --help` for the full flag reference (additional directories, remote daemon/TCP options, images, model fallbacks, and token/time budgets).

Inside the TUI: `Enter` sends or steers mid-turn, `Tab` completes `/` commands and `@path`, `y`/`n` approves or denies prompts (`a`/`d` batch-approves the current tool type or denies all when multiple prompts are pending, with `/approve`, `/deny`, and `/answer` slash fallbacks), `!cmd` runs local shell commands (`Ctrl+S` toggles sharing output), `Ctrl+E` opens `$VISUAL`/`$EDITOR`, `Ctrl+V` pastes text or images, and `/help` lists all slash commands.

## Security model

Galatea confines ordinary shell commands transparently inside a thin external OS sandbox (`bwrap` on Linux/WSL2, `/usr/bin/sandbox-exec` Seatbelt on macOS) — offline by default, with private `/tmp`/`HOME`/`XDG_CACHE_HOME`, masked host credentials and `$GALATEA_HOME`, read-only `.git` metadata, and fail-closed capability and PTY checks. Use a container or VM when working on untrusted or hostile repositories where you might approve unsandboxed escalations.

- **`Auto` (default)**: runs default and unknown shell commands inside the offline workspace OS sandbox with zero review, and allows in-workspace `read`/`edit`, per-agent `$GALATEA_SHARED/<sessionId>/` writes, `note`, read-only MCP (`mcp_read`), and allowlisted `web_fetch`. Explicit escalation candidates (Git writes/remotes, network commands, out-of-workspace targets), mutating MCP (`mcp_call`), and non-allowlisted `web_fetch` pass through hard-invariant checks, a bounded read-only LLM `SafetyReview`, `pre_tool_use` hooks, and post-hook SHA-256 file verification before executing or prompting (fail-closed).
- **`Ask`**: prompts directly for edits, shell commands (keeping non-escalated commands confined after approval), non-allowlisted `web_fetch`, out-of-workspace access, and mutating MCP calls.
- **`Full`** runs shell commands directly without safety review, approval prompts, or static checks of command bodies or stdin. Read-only session mode and explicit target protections still apply, including checks on `edit` targets and `shell.exec` working directories for engine files, `.git`, read-only `--add-dir` roots, and peer `$GALATEA_SHARED` directories. Use this mode only in a container or a trusted unattended environment.
- **Host boundaries**: child processes, hooks, and stdio MCP servers receive a non-secret environment allowlist (`shellPassEnv` filters injection, Git/OpenSSL/profiling, and credential variables); repository `.galatea/` files cannot grant provider or tool authority; the local server binds a `0600` Unix socket by default, and optional loopback TCP (`--listen`) requires a `0600` Bearer token. See [Architecture](ARCHITECTURE.md#8-os-sandbox-safety-review-and-autonomy) for the full pipeline and server security invariants.

## Documentation

- [Architecture](ARCHITECTURE.md) — system design, project layering, server API, storage/recovery invariants, multi-agent trees and shared workspace, OS sandbox, and safety review.
- [Agent guide](AGENTS.md) — coding rules, compiler/NativeAOT gates, build targets, and verification workflow.

## License

[MIT](LICENSE)
