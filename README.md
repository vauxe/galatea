# Galatea

Galatea is a self-hosted minimal continuous-agent substrate for stateless large
language models. One transactional authority store keeps semantic history and
operational evidence distinct; a pure core assembles model views and dispatches
authorized tools with honest effect outcomes.

In the default runtime, the model remains the only component that chooses what to
say or which tools to call. The runtime supplies continuity, persistence, tool
execution, and honest failure reporting. Prefer precise terms such as
**runtime**, **loop**, **semantic history**, **operational record**, **authority
store**, **tool reach**, **tool access**, or **provider adapter**.

## Read First

- [ARCHITECTURE.md](ARCHITECTURE.md) - design contract, terminology, and
  invariants.
- [docs/README.md](docs/README.md) - focused design notes for memory, layout,
  config, and sandboxing.
- [AGENTS.md](AGENTS.md) - contributor and coding-agent workflow rules.

## Quick Start

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet
dotnet run --project tests/Galatea.Core.Tests --no-build -- --filter-test-list unit
dotnet run --project src/Galatea.App -- --role <role>
```

The full test matrix and run variants are in [AGENTS.md](AGENTS.md).

Without provider config, the app uses the honest stub model adapter. To use a real
provider, copy `galatea.config.example.json` to
`<project>/galatea.config.json` or `~/.config/galatea/config.json`, choose an
active provider profile, set that profile's `kind` to the native wire dialect,
set `keyEnv` to an environment variable name, and set that variable outside the
repo.

Runtime input:

- Type text on stdin.
- Use `@image <path> [caption]` for image input.
- Send Ctrl-D to end input; the loop ends and the process exits.

## Architecture At A Glance

```text
authenticated input -> semantic history -> pure assemble -> model
                            ^                         |
                            |                         v
                     honest outcome <- effect gate <- CallTool

operational records: model/effect attempts, authority, delivery, artifacts
```

Core invariants and their rationale are specified in
[ARCHITECTURE.md](ARCHITECTURE.md). Contributor guardrails live in
[AGENTS.md](AGENTS.md).

## Current Status

Implemented:

- Core/runtime/app test suites.
- Append-only event history, snapshots, blobs, outbox, wakes, and
  model-curated memory files.
- `recall`, `status`, `wake`, `remember` (an upsert with an optional id and a
  model-controlled pin), `retire`, and near-overflow checkpoint signaling.
- Tools behind `CallTool`: explicit external reach through `run`, `fs_read`, `fs_write`,
  `fs_edit`, and MCP mounts; inward/context/delegation tools through `recall`,
  `status`, `find_tool`, memory tools, `wake`, `skill`, and `spawn`.
- Native provider adapters for OpenAI Chat Completions, Anthropic Messages,
  OpenAI Responses, and OpenAI ChatGPT-over-Responses (a ChatGPT subscription
  via `codex login`, no API key).

Design-contract alignment to verify separately from this documentation change:

- Collision-resistant derived store identity with full identity verification.
- Authoritative genesis constitution/profile baselines and rebuildable seed
  projections.
- `FrameFit` admission for seed, model-window, catalog, and pinned-entry changes.
- Three-case semantic history (`Input`, `Reply`, `ToolResolved`) separated from
  operational attempts and lifecycle in one ACID authority store.
- Idempotent `InputId`, authenticated `Principal`, and reply `TurnRef` frontier
  so append order never fabricates model visibility.
- Content-addressed tool-contract refs, ordered serial call batches, and model/
  effect attempts opened under owner authority before external IO.
- Typed `Returned` / `Refused` / `Uncertain` outcomes with bounded
  reconciliation and no blind replay of an open effect.
- Provider-private continuation artifacts stored outside semantic `Reply`
  events and bound to the exact frame/catalog/authority lineage.
- Commit-before-delivery replies with sequence-idempotent outbox or cursor read.
- Replacing config arrays so a higher-precedence layer can revoke inherited
  tool reach.
- Stable recall cursors, exact blob retrieval, and owner-set resource-envelope
  enforcement.

Deferred:

- OS sandbox for `run`.
- Semantic `search` and large-scale recall indexing.
- Authenticated peer bus.
- Rich web / 3D UIs.

Outside the minimal substrate:

- Durable workflow, supervisor, agenda, and multi-agent mailbox control planes.
  A deployment may add them without changing the semantic Core.
- Curated memory/pinning, status, discovery, wake, skill, spawn, and any explicit
  concurrency protocol are Galatea product capabilities, not substrate invariants.

## Configuration

Provider keys are read only from environment variables named by `keyEnv`. A
provider selection authorizes both spend and disclosure of the assembled frame;
it is separate from external `ToolAccess`. Never commit raw secrets.
Project-local overrides live at
`<project>/galatea.config.local.json` and are ignored by this repo; XDG config
files must be excluded from any dotfiles or backup repository separately.

OpenAI provider kinds require `contextWindow` because their models endpoint does
not report one. Anthropic can discover the input window. `maxTokens` is an
output cap and can be set manually when discovery is unavailable.

Tool access entries are opt-in. The configuration contract is in
[docs/layout-and-config.md](docs/layout-and-config.md); the target process
sandbox boundary is in [docs/sandbox.md](docs/sandbox.md).

## Seed And Role

Roles live under `~/.config/galatea/roles/<name>/` unless `--role <path>` is
used. A role must provide `constitution.md` and may provide `profile.md` and
`skills/`. Without `--role`, Galatea uses `roles/default` if it exists; otherwise
startup fails.

The repository `seed/constitution.md` is seed material an owner may copy into a
role. The design contract requires genesis to record the exact role constitution
and optional initial profile authoritatively in SQLite with their source and
digests, then write readable projections. Existing stores do not follow later
role edits. After genesis, the model curates pinned entries through memory tools;
implementation alignment is listed under Current Status above.

## License

Galatea is released under the [MIT License](LICENSE).
