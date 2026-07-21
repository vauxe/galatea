# Galatea

Galatea is a self-hosted runtime that gives independent model calls one durable
agent identity. It stores identity and semantic history outside the model, then
uses that history to build each bounded model view.

The model decides what to say and which tools to call. Galatea persists and
orders that work, checks owner authority, performs external effects, and records
failures without inventing certainty. It is a minimal agent substrate, not a
workflow engine.

## Read First

- [ARCHITECTURE.md](ARCHITECTURE.md) defines the terms and numbered invariants.
- [docs/README.md](docs/README.md) links to subsystem mechanics and limits.
- [AGENTS.md](AGENTS.md) contains contributor and coding-agent instructions.

## Quick Start

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project src/Galatea.App -- --role <role>
```

Without provider configuration, Galatea uses an honest stub adapter. To use a
real provider:

1. Copy `galatea.config.example.json` to
   `~/.config/galatea/config.json`, or pass `--config <path>`.
2. Select an active provider profile.
3. Configure its credential source.

API-key profiles use the environment variable named by `keyEnv`. The
`openai-chatgpt` providers reuse a Codex login session. Configuration stores
credential references, never secret values. See
[Layout And Config](docs/layout-and-config.md).

Runtime input:

- Type text on stdin.
- Use `@image <path> [caption]` for an image.
- Send Ctrl-D to stop input and let the process exit.

Each committed reply is one stdout JSONL record with `sequence` and `text`.
Embedded newlines remain escaped. Logs and notices go to stderr.

## Architecture At A Glance

```text
authenticated input -> semantic history -> pure Core -> model
                            ^                       |
                            |                       v
                     honest outcome <- Runtime <- pending tool call

operational records: model/effect attempts, authority/catalog revisions,
                     delivery, and provider artifacts
```

Core decides which semantic events are valid and builds bounded model views.
Runtime is the single writer for durable facts. App owns configuration,
authority, providers, tools, MCP, and process wiring.

## Current Status

Implemented:

- One SQLite instance store (`schema_version` 1) with transactional, retry-safe
  initialization, authoritative genesis, append-only semantic history, and
  separately linked operational records. Incompatible versions and invalid
  lineage fail closed.
- Idempotent, serialized input admission; attempt-before-IO model and tool dispatch;
  three-state tool outcomes, independent quiescence barriers, reconcile-only
  recovery, and commit-before-delivery output. Pending console input is
  backpressured while running and explicitly accounted for at shutdown.
- Frame admission with content-addressed blobs and explicit elision, plus
  bounded exact `recall` over memory, history, blobs, and provider artifacts.
- Built-in `recall`, `status`, `remember`/`retire`, `wake`, `skill`, and
  joined scratch `spawn` tools.
- Owner-authorized `run` with pipe-backed process sessions, plus stdio and HTTP
  MCP mounts.
- Finite limits for live semantic history, input, queues, provider/MCP calls,
  complete protocol values, and per-activation cadence, with an explicit pause
  when that cadence is exhausted.
- Native adapters for OpenAI-compatible Chat Completions, Anthropic Messages,
  OpenAI Responses, and standard/Lite ChatGPT subscription wires. The
  subscription adapters use `codex login`, not an API key, and prefer WebSocket
  v2 with pre-dispatch HTTP fallback.

Deferred:

- A fenced model retry protocol. Today one semantic frontier allows one physical
  attempt; an ambiguous failure pauses until admitted input advances the
  frontier.
- Durable dynamic adapter lifecycle and backend-specific evidence that can clear
  a quiescence barrier after restart.
- Durable one-parent-call/one-child identity and recovery for `spawn`.
- Provider-native complete-request fit and total quotas for spend, store growth,
  children, and adapter processes.
- Durable pre-admission ingress queues and fixed-snapshot `recall` cursors.
- Blob garbage collection and coordinated backup.
- An OS sandbox for `run` and any future bounded filesystem tool. Path-based
  `fs_*` tools remain absent; see [Sandbox Boundary](docs/sandbox.md).
- Semantic `search`, an authenticated peer bus, and rich user interfaces.

Durable workflows, supervisors, agendas, mailboxes, and concurrency protocols
remain outside the minimal substrate. A deployment may add them without
changing Core.

## Seed And Role

Roles live under `~/.config/galatea/roles/<name>/` unless `--role <path>` is
used. A role requires `constitution.md` and may contain `profile.md` and
`skills/`.

The repository's `seed/constitution.md` is only seed material. An owner may copy
it into a role. When a store is created, Galatea records the exact constitution
and optional profile in SQLite. Existing stores do not follow later role edits.
After genesis, the model curates pinned entries through memory tools.

See [Layout And Config](docs/layout-and-config.md) for resolution rules.

## License

Galatea is released under the [MIT License](LICENSE).
