# Galatea

Galatea is a self-hosted minimal continuous-agent substrate for model calls
whose state is not trusted as durable. One transactional instance store keeps
semantic history and operational evidence distinct; a pure core assembles
model views and emits pending tool calls, while the runtime and adapters
authorize execution and record honest effect outcomes.

In the default runtime, the model remains the only component that chooses what
to say or which tools to call. The runtime supplies continuity, persistence,
tool execution, and honest failure reporting. The precise vocabulary is the
terms table in [ARCHITECTURE.md § Terms](ARCHITECTURE.md#terms).

## Read First

- [ARCHITECTURE.md](ARCHITECTURE.md) - design contract, terminology, and the
  numbered invariants.
- [docs/README.md](docs/README.md) - subsystem notes for memory, layout,
  config, and sandboxing. Mechanics and operational limits live there, not in
  the architecture contract.
- [AGENTS.md](AGENTS.md) - contributor and coding-agent workflow rules.

## Quick Start

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project src/Galatea.App -- --role <role>
```

The full test matrix and run variants are in [AGENTS.md](AGENTS.md).

Without provider config, the app uses the honest stub model adapter. To use a
real provider, copy `galatea.config.example.json` to
`~/.config/galatea/config.json` (or pass its path with `--config`), choose an
active provider profile, and configure its credential source. API-key profiles
name an environment variable with `keyEnv`; the `openai-chatgpt` kinds reuse a
Codex login session. Configuration rules, provider requirements, and tool-access
entries are specified in
[docs/layout-and-config.md](docs/layout-and-config.md); configuration stores
credential references, never secret values.

Runtime input:

- Type text on stdin.
- Use `@image <path> [caption]` for image input.
- Send Ctrl-D to end input; the loop ends and the process exits.

Committed replies are written to stdout as one JSONL record with `sequence`
and `text`; embedded newlines remain escaped inside that record. Operational
logs and notices use stderr.

## Architecture At A Glance

```text
authenticated input -> semantic history -> pure Core -> model
                            ^                       |
                            |                       v
                     honest outcome <- Runtime <- pending tool call

operational records: model/effect attempts, authority/catalog revisions, delivery, artifacts
```

## Current Status

Implemented:

- One SQLite instance store (`schema_version` 1) with transactional,
  recoverable initialization, authoritative genesis, append-only semantic
  history, and separately linked operational evidence. Incompatible versions
  and invalid store lineage fail closed.
- Idempotent serialized input admission, attempt-before-IO model dispatch and
  tool effects, three-state tool outcomes with independent quiescence barriers,
  reconcile-only recovery, and commit-before-delivery output. Pending console
  input is backpressured while running and explicitly accounted for when the
  runner stops.
- Frame admission with content-addressed blobs, explicit elision, and bounded
  exact `recall` over memory, history, blobs, and provider artifacts.
- Built-in tools: `recall`, `status`, `remember`/`retire`,
  `wake`, `skill`, and joined scratch `spawn`.
- External reach: owner-trusted `run` with pipe-backed process sessions, and
  stdio/HTTP MCP mounts.
- Finite live-work controls: provider/MCP deadlines, complete response/message
  byte limits, per-input byte limits, bounded ingress with backpressure,
  budget-bounded live semantic history, and an explicit per-activation cadence
  pause.
- Native provider adapters: conservative OpenAI-compatible Chat Completions,
  Anthropic Messages, OpenAI Responses, and OpenAI ChatGPT-over-Responses
  standard/Lite wires (ChatGPT subscription via `codex login`, no API key),
  with Codex-aligned WebSocket v2 reuse and pre-dispatch HTTP fallback for the
  subscription wires.

Deferred:

- A fenced model-dispatch retry protocol — today one semantic frontier admits
  one physical attempt; an ambiguous failure pauses until admitted input
  advances the frontier.
- Durable dynamic adapter lifecycle; backend-specific reconciliation evidence
  that can clear a retained quiescence barrier after restart.
- Durable one-parent-call/one-child spawn identity and recovery.
- Provider-native complete-request fit; total provider-spend, store-growth,
  child-count, and adapter-process quotas.
- Durable pre-admission ingress queues; fixed-snapshot `recall` cursors.
- Blob garbage collection and coordinated backup.
- OS sandbox for `run` and any future bounded filesystem tool
  ([docs/sandbox.md](docs/sandbox.md)); path-string `fs_*` tools remain
  absent until then.
- Semantic `search`, authenticated peer bus, rich UIs.

Outside the minimal substrate: durable workflow, supervisor, agenda, and
mailbox control planes, plus any explicit concurrency protocol. A deployment
may add them without changing the semantic Core.

## Seed And Role

Roles live under `~/.config/galatea/roles/<name>/` unless `--role <path>` is
used. A role must provide `constitution.md` and may provide `profile.md` and
`skills/`; the repository `seed/constitution.md` is seed material an owner may
copy into a role. Genesis records the exact constitution and optional profile
authoritatively in SQLite; existing stores do not follow later role edits, and
after genesis the model curates pinned entries through memory tools.
Resolution rules are in [docs/layout-and-config.md](docs/layout-and-config.md).

## License

Galatea is released under the [MIT License](LICENSE).
