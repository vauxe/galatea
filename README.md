# Galatea

Galatea is a self-hosted runtime that lets independent model calls participate
in one durable agent identity. It stores authoritative identity and semantic
history outside the model, then uses that history to build each bounded model
view.

The model decides what to say and which offered tools to call. Galatea persists
and orders accepted work, checks owner authority, performs external effects,
and records observed outcomes and uncertainty. It is a minimal agent substrate,
not a workflow engine.

## Quick Start

Install the exact .NET SDK pinned by `global.json`, then run from the repository
root.

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet
dotnet run --project src/Galatea.App --no-build -- --role ./seed
```

The App project build includes its Core and Runtime references without
compiling test or MCP projects. Use the solution graph build as the
repository-wide gate:

```sh
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
```

During an edit loop, build only the owning project; MSBuild still builds stale
project references:

```sh
dotnet build tests/Galatea.App.Tests/Galatea.App.Tests.fsproj --no-restore -v quiet
```

The `dotnet run` command uses the repository seed as an explicit role path. On
first use, Galatea records its constitution and optional profile in a new
instance store; it does not modify `seed/`. With no provider configuration, it
uses an honest stub adapter. For ongoing use, configure a
[named role](#seed-and-role). Without `--store`, switching roles selects a
different instance store.

To use a real provider:

1. Copy `galatea.config.example.json` to
   `~/.config/galatea/config.json`, or pass `--config <path>`.
2. Select an active provider profile.
3. Configure its credential source.

API-key profiles use the environment variable named by `keyEnv`. The
`openai-chatgpt` providers reuse a Codex login session. Configuration stores
credential references, never secret values. See
[Layout And Config](docs/layout-and-config.md).

Interactive input:

- Type text on stdin.
- Use `@image <path> [caption]` for an image.
- Send Ctrl-D to stop input and let the process exit.

Each committed reply with non-empty rendered text creates one at-least-once
stdout JSONL delivery with `sequence` and `text`. A call-only or empty-text
reply remains in semantic history but creates no stdout delivery. Embedded
newlines remain escaped. Logs and notices go to stderr.

## Documentation

Choose the next document by the question you are answering:

| question | source |
|---|---|
| Why does the system have these boundaries? | [Architecture](ARCHITECTURE.md), the sole design contract. |
| How do role, project, store, config, providers, tools, and limits resolve? | [Design Notes](docs/README.md), starting with [Layout And Config](docs/layout-and-config.md). |
| What is trusted today? | [Security](SECURITY.md) and the [Sandbox Boundary](docs/sandbox.md). |
| How should a change be made and verified? | [Agent Guide](AGENTS.md) and [Contributing](CONTRIBUTING.md). |
| How are project-owned MCP adapters mounted? | [Project MCP Servers](mcp/README.md). |

Read the architecture before changing a cross-cutting contract. Its numbered
invariants are authoritative; subsystem notes describe current mechanisms and
limits, while this README alone tracks implementation status.

## Architecture At A Glance

This is an ownership and dependency map. For event ordering, see
[Architecture § Runtime Shape](ARCHITECTURE.md#runtime-shape).

```text
App
├── owns configuration, ingress, authority, and App-owned derived state
├── owns provider/tool adapters and process wiring
└── runs Runtime
    ├── owns the single-writer loop, recovery snapshot, attempts, delivery, and recovery
    ├── reads/writes the instance store
    │   ├── genesis
    │   ├── semantic history
    │   └── operational records
    └── invokes Core
        └── semantic algebra; pure decide / due / assemble
```

[Architecture § Layers](ARCHITECTURE.md#layers) is the authoritative layer
contract.

## Current Status

The core loop is implemented. The lists below separate current behavior from
deliberately deferred boundaries.

Implemented:

- One SQLite instance store (`schema_version` 1) with transactional, retry-safe
  initialization, authoritative genesis, append-only semantic history, and
  separately linked operational records. Incompatible versions and invalid
  cross-record references fail closed.
- Idempotent, serialized input admission; attempt-before-IO model and tool
  dispatch; three-state tool outcomes, independent quiescence barriers,
  reconcile-only recovery, and commit-before-delivery output. Pending console
  input is backpressured while running and explicitly accounted for at shutdown.
- Frame admission with content-addressed blobs and explicit elision, plus exact
  `recall` over memory, history, blobs, and provider artifacts. History and
  artifact searches materialize only a metadata-selected newest prefix under
  fixed record and stored UTF-8 byte envelopes. An exclusive continuation keeps
  every unselected candidate reachable.
- Strict UTF-8 for Galatea-owned file, protocol, process-pipe, and hashing bytes,
  plus durable byte-length metadata. Core uses a provider-independent UTF-8
  structural measure; valid provider-returned input token counts calibrate only
  the next session-local optional-history projection, never the hard admission
  boundary.
- Built-in `recall`, `status`, `remember`/`retire`, `wake`, bounded `skill`, and
  joined scratch `spawn` tools.
- Owner-authorized `run` with pipe-backed process sessions, plus stdio and HTTP
  MCP mounts.
- Finite limits for model views, individual ingress and protocol values,
  queues, provider/MCP interactions, direct skill-file reads, and per-loop
  cadence, with visible refusal, continuation, or pause on exhaustion.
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
- Bounded traversal/indexing for the complete current-memory set and armed-wake
  set. Their durable histories remain exact, but some App rebuild and live-read
  paths still scale with current derived state.
- Bounded bootstrap and integrity reads for selected auth files and blob
  verification. These paths currently validate only after reading a complete
  filesystem value.
- Durable pre-admission ingress queues and fixed-snapshot `recall` cursors.
- Blob garbage collection and coordinated backup.
- An OS sandbox for unconfined process adapters and any future general
  filesystem tool. Path-based `fs_*` tools remain absent; see
  [Sandbox Boundary](docs/sandbox.md).
- Semantic `search`, an authenticated peer bus, and rich user interfaces.

Durable workflows, supervisors, agendas, mailboxes, and concurrency protocols
remain outside the minimal substrate. A deployment may add them without
changing Core.

## Seed And Role

Roles live under `~/.config/galatea/roles/<name>/` unless `--role <path>` is
used. A role requires `constitution.md` and may contain `profile.md` and a
`skills/` directory.

The repository's `seed/constitution.md` is only seed material. The quick start
uses it by explicit path; Galatea never discovers it implicitly. For ongoing
use, an owner may copy it into a named role. When a store is created, Galatea
records the exact constitution and optional profile in SQLite. Existing stores
do not follow later constitution or profile edits.

An existing explicit store needs only `--store <dir>` to reopen. Optional
`--role` and `--project` values must match its recorded genesis; they cannot
retarget the instance.

Galatea uses a role's `skills/` directory automatically when it exists. These
procedure documents are read live rather than copied into genesis. Advanced
config may set `skills` to `null` to disable them or to an absolute path to use
a different directory.

See [Layout And Config](docs/layout-and-config.md) for resolution rules.

## License

Galatea is released under the [MIT License](LICENSE).
