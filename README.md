# Galatea

Galatea is a persistent autonomous agent. Its profile, goals, memory, history,
threads, reminders, and unfinished work live in one durable agent store rather
than in a provider session. A model proposes one atomic state transition. The
runtime validates and records it before dispatching any reply or tool action.

The repository implements the design in [ARCHITECTURE.md](ARCHITECTURE.md).
The only deliberately missing capability is a managed operating-system
sandbox backend. Local files, shell, and stdio MCP are available only as
explicitly unconfined adapters.

## Quick Start

Install the .NET SDK pinned by `global.json`, then create one agent directory:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
mkdir -p ./agent
cp galatea.config.example.json ./agent/config.json
cp seed/seed.md ./agent/seed.md
dotnet run --project src/Galatea.App --no-build -- create --agent ./agent
```

The committed example selects the deterministic stub, so it requires no
credential and echoes non-startup text. Reopen the default thread later with:

```sh
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent
```

Create or resume another thread explicitly:

```sh
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent --new-thread --cwd /absolute/work
dotnet run --project src/Galatea.App --no-build -- open --agent ./agent --thread <thread-id>
```

Galatea never searches for configuration. `--agent` selects exactly one
directory containing `config.json`, optional `skills/`, and the runtime-owned
`store/`. `create` also requires `seed.md`; `open` does not read it.

Each non-blank stdin line is one input event. A committed console reply is one
stdout JSONL object with `sequence` and `text`. Diagnostics and the selected
thread identity go to stderr. EOF ends input after due work reaches rest.

## Configuration

`config.json` is strict UTF-8 JSON. Comments, trailing commas, duplicate fields,
unknown fields, layered overrides, and implicit configuration sources outside
that file are not accepted. Omitted optional fields use the fixed defaults
documented for this schema. It names credentials but never contains provider
secrets.

Supported model kinds are:

- `stub`;
- `openai-chat`;
- `openai-responses`;
- `anthropic`;
- `openai-chatgpt`;
- `openai-chatgpt-lite`.

API-key providers read the environment variable named by `key_env`. ChatGPT
providers use a selected Codex `auth.json`, defaulting to the current Codex
home. Provider protocol selection is explicit; Galatea does not probe,
downgrade, or switch wire formats after rejection.

Configuration may publish state tools, Agent Skills, bounded local-file tools,
the unconfined durable shell, MCP mounts, scratch subagents, and persistent peer
messaging. See [Layout and Configuration](docs/layout-and-config.md) for the
complete schema and examples.

## Current Status

Implemented:

- Pure Core contracts for identity, sourced events, profile, goals, typed
  memory, reminders, proposals, transitions, and bounded model context.
- One exact `galatea.agent-store` SQLite schema at `schema_version = 1`, with no
  migration, compatibility reader, or alternate store path.
- Atomic create/open, strict event admission, concurrent durable threads,
  stale-context rejection, and one physically fenced dispatcher per store.
- Attempt-before-I/O model and action dispatch, live authority checks, finite
  resource reservations, exact results, preserved uncertainty, and recovery
  that never invents success or repeats work without proof.
- Fair durable scheduling across events, actions, reminders, continuations,
  recovery, and subagent work.
- Atomic profile, goal, memory, reply, internal-continuation, and tool actions
  through the single `galatea_transition` model contract.
- OpenAI Chat Completions, OpenAI Responses, Anthropic Messages, and standard
  and Lite ChatGPT/Codex provider transports.
- `status`, `recall`, `remind`, `cancel_reminder`, Agent Skills, `open`,
  `search`, `apply_patch`, durable `shell`, MCP, scratch `subagent`, and
  configured-peer `message` adapters.
- Bounded retention, exact-content collection, generated state views,
  consistent backup, validated restore, and restart recovery.

Not implemented:

- A managed OS sandbox backend. The current local-file and shell adapters use
  path permissions and process ownership but cannot confine filesystem aliases,
  network, IPC, descendants, or credentials. They are marked unconfined and are
  unsuitable for unattended use without an external isolation boundary.

No live provider test is run by the ordinary repository gate.

## Documentation

| question | source |
|---|---|
| Why do the state, action, and recovery boundaries exist? | [Architecture](ARCHITECTURE.md) |
| How do agent directories, configuration, credentials, and limits work? | [Layout and Configuration](docs/layout-and-config.md) |
| How are state, context, recall, retention, and backup handled? | [State, Memory, and Context](docs/memory.md) |
| What do tools expose and how are actions recovered? | [Tool Interface](docs/tool-interface.md) |
| How does the durable unconfined shell behave? | [Shell](docs/shell.md) |
| How do scratch and persistent agents coordinate? | [Subagents](docs/subagents.md) |
| What is permission versus confinement? | [Security](SECURITY.md) and [Sandbox Boundary](docs/sandbox.md) |
| How are project-owned MCP servers used? | [Project MCP Servers](mcp/README.md) |
| How should repository changes be made and verified? | [Agent Guide](AGENTS.md) and [Contributing](CONTRIBUTING.md) |

## Development

Use the solution graph build as the repository-wide compile gate. The ordinary
non-live test gate is:

```sh
dotnet run --project tests/Galatea.Core.Tests --no-build
dotnet run --project tests/Galatea.Runtime.Tests --no-build
dotnet run --project tests/Galatea.App.Tests --no-build
```

App integration tests bind loopback fake providers. A restricted execution
environment may need to run that suite outside its network sandbox. See
[AGENTS.md](AGENTS.md) for formatting, analyzers, and package-audit commands.
