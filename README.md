# Galatea

Galatea is a self-hosted minimal continuous-agent substrate for stateless large
language models. One transactional instance store keeps semantic history and
operational evidence distinct; a pure core assembles model views and emits
`CallTool` commands, while the runtime and adapters authorize execution and
record honest effect outcomes.

In the default runtime, the model remains the only component that chooses what to
say or which tools to call. The runtime supplies continuity, persistence, tool
execution, and honest failure reporting. Prefer precise terms such as
**runtime**, **loop**, **semantic history**, **operational record**, **instance
store**, **owner authority**, **tool access**, or **provider adapter**.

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

Committed replies are written to stdout as one JSONL record with `sequence` and
`text`; embedded newlines remain escaped inside that record. Operational logs
and notices use stderr.

## Architecture At A Glance

```text
authenticated input -> semantic history -> pure Core -> model
                            ^                       |
                            |                       v
                     honest outcome <- Runtime <- CallTool command

operational records: model/effect attempts, activation, authority, delivery, artifacts
```

Core invariants and their rationale are specified in
[ARCHITECTURE.md](ARCHITECTURE.md). Contributor guardrails live in
[AGENTS.md](AGENTS.md). Architecture and subsystem documents describe the target
contract; the list below is the source of truth for implementation status.

## Current Status

Implemented:

- Core/runtime/app test suites.
- One SQLite instance-store transaction domain with append-only semantic history, snapshots,
  model/effect attempts, genesis, authority/catalog/binding-set revisions,
  delivery, provider artifacts, and wakes. The current development schema is version 1;
  older development stores are intentionally unsupported.
- Collision-resistant derived store paths with full role/project identity
  verification, authoritative genesis constitution/profile baselines, and
  rebuildable file projections.
- Operationally idempotent `InputId`, trusted semantic `Principal`, and
  relational exact-head model-attempt lineage. `InputId` and provider/frame
  lineage stay outside semantic `Input` / `Reply` events. Semantic
  ingress is serialized: input arriving during model/reply/tool work waits
  outside history until the current step rests or pauses. Input admitted after
  a pause is an explicit continuation. Retry identity binds the raw
  authenticated payload, not its context-dependent admitted projection.
- Content-addressed tool contracts and explicit implementation identities,
  reply-derived `ToolCallId`s, serial ordered calls, typed `Returned` /
  `Refused` / `Uncertain` outcomes, and a binding-level split: replay-safe
  in-process tools commit without a fictional effect attempt, while effectful
  tools purely validate and prepare their request before opening an attempt and
  performing IO.
- Semantic outcome and adapter-invocation quiescence are independent. `MayStillRun` remains
  a durable ordering barrier after an outcome commits; recovery only reconciles
  the exact recorded activation and never blindly invokes the target again.
- Model-visible catalog identity is derived only from public contracts; a
  separate binding-set receipt binds tool authority and implementations, and
  revocation fences accepted calls before external IO.
- Provider-private continuation artifacts outside semantic replies, bound to
  exact provider/frame/catalog/authority lineage and verified by content digest.
- Generic provider requests do not redispatch ambiguous HTTP/transport failures,
  and a refreshable 401 prepares credentials without hiding a second model
  dispatch inside the same attempt. Such failures and crash-interrupted attempts
  remain durably paused until new input explicitly continues the lineage.
- Adapter execution deadlines do not authorize later work to overtake an
  unfinished target. A failure after dispatch records `Uncertain` with
  `MayStillRun` until adapter-specific reconciliation proves otherwise. If the
  interactive runner cannot clear that barrier, it reports blocked and exits
  nonzero rather than claiming the instance is at rest.
- Commit-before-delivery replies with a durable at-least-once cursor and stable
  sequence deduplication key, plus replacing config arrays so higher-precedence
  layers can revoke inherited reach. Present malformed config layers fail
  closed instead of silently preserving lower-precedence authority.
- Character-budget candidate-frame admission for every input, model reply, and
  tool result; `FrameFit` also protects genesis, catalog registration, and
  pinned-memory edits.
  Content that needs projection is durably published in a typed blob first, and
  reads verify its content address; structured content lists reduce to one
  bounded composite handle, while mixed model responses retain text/call order
  through one ordered-response blob.
- Bounded `recall` responses for memories and semantic history, exact
  provider-artifact inspection, and content-addressed blob reads with explicit
  continuations.
- `recall`, `status`, `wake`, `remember` (an upsert with an optional id and a
  model-controlled pin), and `retire`.
- Tools behind `CallTool`: explicit external reach through adaptive owner-trusted
  `run`, process-local pipe-backed command sessions, and MCP mounts;
  completed sessions release live process resources immediately while retaining
  up to 128 recent bounded final observations for one-shot consumption;
  inward/context/delegation tools through `recall`, `status`, `find_tool`,
  memory tools, `wake`, `skill`, and joined, depth-bounded `spawn` with an
  isolated scratch history and memory.
- Native provider adapters for OpenAI Chat Completions, Anthropic Messages,
  OpenAI Responses, and OpenAI ChatGPT-over-Responses (a ChatGPT subscription
  via `codex login`, no API key).

Deferred:

- Durable adapter-activation attempts around MCP startup/discovery, atomic
  resource generations and leases, effect-closed catalog publication,
  de-publication before drain, and reconcile-before-reactivation recovery.
- Fixed-snapshot `recall` cursors.
- Provider-native request-fit estimation and explicit physical-attempt/spend
  accounting with generation fencing for provider retries and late responses.
- Backend-specific reconciliation evidence that can clear a retained
  quiescence barrier after restart.
- Durable input-admission witnesses and stable `InstanceId` restore identity.
- Blob-publication coordination across backup/garbage collection, consistent
  backup, and orphan-blob collection.
- Stable spawn child identity and reconcile-only recovery derived from the
  parent `ToolCallId`.
- Owner-set resource-envelope enforcement beyond the existing effect deadlines,
  and actual-frame content admission.
- OS sandbox for `run` and any future bounded filesystem tool. Path-string
  `fs_*` tools remain absent until an OS-backed boundary can enforce them.
- Semantic `search` and large-scale recall indexing.
- Authenticated peer bus.
- Rich web / 3D UIs.

Outside the minimal substrate:

- Durable workflow, supervisor, agenda, and multi-agent mailbox control planes.
  A deployment may add them without changing the semantic Core.
- Curated memory/pinning, status, discovery, wake, skill, spawn, and any
  explicit concurrency protocol are application capabilities, not substrate
  invariants.

## Configuration

Provider keys are read only from environment variables named by `keyEnv`. A
provider selection authorizes both spend and disclosure of the assembled frame;
it is separate from external tool access. Never commit raw secrets.
Project-local overrides live at
`<project>/galatea.config.local.json` and are ignored by this repo; XDG config
files must be excluded from any dotfiles or backup repository separately.

Every external provider requires an owner-set `contextWindow`; Anthropic also
requires `maxTokens`. Provider resolution is local and performs no unrecorded
startup request. `maxTokens` remains optional for OpenAI provider kinds.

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
role edits. After genesis, the model curates pinned entries through memory tools.

## License

Galatea is released under the [MIT License](LICENSE).
