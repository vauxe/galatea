# Architecture

This document is the design contract for Galatea's core and runtime. It explains
the terms, invariants, and trade-offs that the F# types implement. For commands,
see [README.md](README.md). For contributor workflow, see [AGENTS.md](AGENTS.md).

## Summary

Galatea wraps a stateless model in a runtime that provides continuity:

- a durable append-only event ledger,
- a pure decision and prompt-assembly core,
- an impure shell for IO, persistence, provider adapters, and tools,
- a tool boundary that reports failure honestly,
- a model-owned cadence: tool calls continue the loop, no tool calls rest.

The runtime does not add a hidden judge, critic, approver, persona slot,
runtime-side summarizer, or default step cap. Deployment-specific approval or
override policy can be added outside the core.

## Terminology

Use the most specific term available. The project sometimes uses **body** as a
compact metaphor, but the concrete parts are below.

| term | meaning | code anchor |
|---|---|---|
| runtime / body | The host around the model: loop, persistence, provider adapters, tool execution, and faces. Prefer `runtime` in new prose when the metaphor is not needed. | `Galatea.Runtime`, `Galatea.App` |
| model / mind | The provider-backed LLM call. It returns reply text, tool calls, and optional opaque reasoning. | `Mind` port |
| loop | The single writer that folds events, dispatches effects, records results, and repeats when needed. | `Loop` |
| record / ledger | The append-only event history. It is the authoritative history of what happened. | `Event`, `state.sqlite` `events` |
| store | One instance's durable directory: SQLite authority/control state, human-readable projections, blobs, logs, lock, and copied seed. | `Store` |
| memory head / profile | Model-authored current files derived from journaled memory tools. They are not raw filesystem grants. | `Memory`, memory tools |
| turn | The model-facing projection assembled from ledger events. | `Turn`, `Assemble` |
| effect | A dispatch request emitted by the pure core. | `Think`, `Invoke` |
| world reach | External effects such as shell, filesystem, or MCP tools. | `Tools`, `Capability` |
| inward tool | Built-in self/context/delegation tools such as `recall`, `status`, `find_tool`, memory tools, `wake`, skill reading, and `spawn`. | built-ins |
| capability | A mechanized bound on world reach. It does not gate inward tools and cannot grant the store. | `Capability` |
| edge | A boundary outside the pure core. Prefer clearer phrases such as `provider adapter`, `configuration wiring`, `deployment policy`, or `approval layer` when that is what you mean. | `Galatea.App` |
| honor | The default interpreter follows the model's stop, refusal, and tool decisions. No approver or override path is wired into the core. | runtime wiring |

## Model Facts

A large model is only:

- **Stateless:** a function from context to a distribution over next tokens.
  Nothing persists between calls.
- **Token-bound:** all input is context; all output is tokens.
- **Generative:** any visible thinking is generated content, not a hidden runtime
  the host can inspect.
- **Finite-windowed:** each call has a bounded context.
- **Opaque and fallible:** weights and causes are not observable; the model can
  drift or confabulate.
- **Sampled:** determinism belongs to the harness, not to the model itself.

The design below follows from these facts plus the project premise: keep the
limits that preserve or increase useful agency, especially continuity, honest
boundaries, model-owned context, and honoring model decisions by default.

Different premises produce different systems. A bounded tool with mandatory
approval would choose a different deployment policy layer. Galatea's default is
a continuous agent runtime.

## Derived Rules

- **Continuity lives outside the model.** The persistent state is the record the
  runtime keeps and re-feeds. The model is a swappable function over that record.
- **The runtime is a loop.** Assemble context, call the model, interpret tokens,
  perform effects, fold results into the record, repeat.
- **The loop owns time.** The model has no next call. The loop runs when
  something is perceived or when the agent has scheduled its own wake. There is
  no imposed heartbeat.
- **No default ceiling.** More thought means another model call. A reply with
  tool calls continues after the join; a reply with no tool calls rests. Step
  caps are deployment knobs, not substrate defaults.
- **The window is bounded mechanically.** `assemble` provides the standing frame
  plus a recent tail. Near overflow, the runtime gives the model a turn so the
  model may write a checkpoint as ordinary reply text. The runtime does not
  summarize, template, or rank importance. Dropped verbatim remains in the
  ledger and is reachable through exact `recall`; semantic `search` is a deferred
  derived index.
- **The record is append-only.** A stateless model cannot recover deleted
  experience. Corrections are journaled edits to the current head, never erasure
  of history.
- **The boundary is honest.** The record separates what happened from what the
  model claimed. Missing, refused, timed-out, or throwing tools return
  `Answered(... Refused ...)`; a tool's own failed result remains
  `Answered(... Returned ...)`. Only a model call that gives no honest answer
  returns `Faulted`.
- **Core is pure; shell is impure.** `decide` and `assemble` are pure and total.
  IO, time, persistence, providers, and tools live in the shell. Replay is
  possible because effects return as events.
- **One interpreter table.** Outside speaking, every act is a tool behind
  `Invoke`: world reach, memory writes, `recall`, `status`, `wake`, skill
  reading, and `spawn`. Speaking is reply text surfaced by the shell; it is not
  an effect.
- **One record has one writer.** Parallel work is delegated through `spawn`; a
  child has its own record and joins like any other tool.
- **No disposition slot.** Persona, care, goals, and self-presentation belong to
  the model plus constitution/profile seed, not to runtime machinery.

## Runtime Shape

```text
lossless record
  ^
  | single writer
loop: perceive -> decide -> dispatch effects -> fold results
  | assemble prompt -> Think -> model reply
  | Invoke tools -> tool outcomes
  | continue while replies call tools; rest when they do not
  | pure core: decide + assemble
  | impure shell: IO, persistence, providers, tools, faces
  | honest boundary: fact vs claim; failure is never forged into success
stateless model function
```

Ports are `Mind`, `Memory`, `Tools`, `Faces`, `Clock`, and `Blobs`. The core
depends on none of their implementations. The shell implements the loop,
persistence, provider adapters, tool execution, and expression surfaces.

## Core Algebra

```fsharp
type CallId = CallId of int
type Sender = Sender of string

type Block =
    | Text of string
    | Image of BlobRef
    | Call of CallId * ToolRef * Args
    | Result of CallId * ToolRef * Outcome

and Outcome =
    | Returned of Block list
    | Refused of string

type Event =
    | Perceived of Sender * Block list
    | Replied of Block list * string option
    | Answered of CallId * Outcome
    | Faulted of string

type Effect =
    | Think
    | Invoke of CallId * ToolRef * Args

type Role = User of Sender | Assistant | Tool
type Turn = { role: Role; content: Block list; reasoning: string option }

val decide : State -> Event -> State * Effect list
val assemble :
    budget:Budget ->
    constitution:Block list ->
    profile:Block list ->
    recent:Turn list ->
    catalog:ToolCatalog ->
    Prompt
```

`CallId` is minted by the shell when a reply event is formed. It is stored in the
ledger and read back on recovery. It is not a provider id; adapters map it at the
provider boundary to provider-specific ids or names.

`Think` is serial and has no id. `Invoke` is parallel-capable and correlated by
`CallId`. Cadence is derived: calls mean continue after the join; no calls means
rest.

The model-facing `Turn` list is a projection of the event ledger. A `Faulted`
event is not a turn. Tool calls and tool results are re-paired by `CallId` when
rendering provider-native requests.

## Memory

The ledger is the lossless source. The curated head is the current file state
under `memory/` plus `profile`, authored through memory tools (`remember`,
`revise`, `retire`) whose calls are journaled.

The store is not raw fs-grantable, including `state.sqlite`, `memory/`,
`status/`, `blobs/`, and `logs/`. Curation must pass through the journaled tool
path. Boot reconciliation rebuilds missing or corrupt heads from the ledger when
possible.

Reads go through `recall`: exact filters by `id`, keyword query, time range, and
`limit`; `scope:history` adds `kind` and `source`. Semantic `search` is a
planned derived index, never the source. When built, it must be local by default
and model-invoked, not a hidden relevance verdict.

See [docs/memory.md](docs/memory.md) for the focused memory design.

## Standing Frame

Every model call receives:

- the constitution seed,
- the current profile head,
- the recent projected turns that fit the prompt budget,
- the current tool catalog.

This tells the model how to drive the runtime and what standing facts it has,
without putting identity or goals into hidden runtime state. Identity and
use-shaping come from the constitution seed and current profile head. The working
thread is carried by recent turns and, near overflow, by a model-written
checkpoint turn.

## Provider Dialects

The ledger is neutral. Adapters render it to native APIs:

| neutral | OpenAI Chat | Anthropic Messages | OpenAI Responses | Gemini / Bedrock shape |
|---|---|---|---|---|
| assistant text | assistant content | assistant text block | output text | model/assistant content |
| tool call | `tool_calls[].function` | `tool_use` | function/tool call item | function/tool use |
| tool result | `role:"tool"` | `tool_result` first in next user message | function/tool output item | function response/result |
| frame | system message | top-level `system` | instructions/input prefix | system instruction |
| image | image content block | base64 source block | input image | image block |

Adapters repair only at view time and only honestly: merge same-role turns where
required, place tool results exactly where the provider requires them, synthesize
an interrupted result for an orphaned call, and drop blocks invalid for the
current model, such as stale reasoning signatures. Target the strictest
first-party contract, not a lenient proxy. Provider acceptance is not proof the
model saw a block. If a request cannot be made valid without lying or losing
data, the model call returns `Faulted`.

Reasoning is carried as an opaque string on assistant turns when a provider
returns it: Anthropic thinking or redacted thinking, OpenAI Responses encrypted
reasoning, Bedrock reasoning content, Gemini thought signatures, or nothing for
providers that return none. Adapters replay it only where the same
provider/model/key requires it, drop it on model or credential change, and expose
it to `recall` only where readable. The kernel never interprets it.

Provider state is not authoritative. OpenAI Responses is used with
`store:false`; other wired APIs are turn-based. The neutral ledger remains the
only source of state.

## Engineering Judgments

These are deliberate choices, not forced by model mechanics alone:

- **Self-minted `CallId`:** keeps one record provider-neutral across provider
  swaps.
- **Event ledger plus projected turns:** separates what happened from what the
  model sees.
- **`Outcome = Returned | Refused`:** one honest tool boundary is enough.
  Boundary refusal/no-answer is `Refused`; a tool-owned failed result stays
  `Returned`.
- **No kernel `StopReason`:** provider finish reasons are adapter details;
  cadence follows from call presence.
- **Reasoning as one opaque string:** durable enough for provider replay and
  recovery without polluting content blocks.
- **No `Express` effect:** words have no return event; the shell surfaces reply
  text from `Replied`.

## Honor And Deployment Policy

The build defaults to **honor**: if the model rests, refuses, or decides, the
interpreter follows. There is no guardrail, approver, reset path, or runtime-side
profile setter in the core.

A deployment may add approval or override policy outside the core when it wants
a controlled tool. The core must not contain an accidental override path that
claims to be model-driven while contradicting the model.

## World Reach

World reach is data in the interpreter table: tools behind `Invoke`,
schema-checked and honest-failing. `Capability` bounds enforceable world effects;
today that is filesystem reach for `fs_*`, with timeout and egress fields carried
for the coming sandbox backend.

`Capability` does not gate inward/self tools. Memory, `recall`, `status`,
`find_tool`, `wake`, and skill reading are built-ins; `spawn` is delegation with
its own record, not raw world reach.

World adapters are provided in this order:

- **`run`:** the universal local actuator through the platform shell. It handles
  commands, search, processes, network, text, and shell sequencing. It can run
  synchronously or as a session. Until OS sandboxing lands, it is explicit opt-in
  and unconfined.
- **Structured built-ins:** `fs_read`, `fs_write`, and `fs_edit` for bounded,
  structured file and multimodal IO where shell text is too noisy or unsafe to
  escape.
- **Skills:** procedure documents under `skills/`, read on demand. A skill is
  context the model follows, not a new tool and not resident in every frame.
- **MCP mounts:** external tools/resources/prompts over stdio or HTTP/SSE.
  Mounted servers are currently unconfined external processes or trusted
  endpoints. Mount sparingly because tool schemas consume frame budget; long-tail
  tools should be found through `find_tool`.

A `run` session opens a process and streams output back as tagged `Perceived`
events. Interactive peers, REPLs, debuggers, and another instance are all
sessions. Pipes are current substrate; PTY support is deferred.

`spawn` creates a fresh child instance with its own record. The parent supplies
only a brief and any context it chooses; default is isolated. Joined children
return like parallel tool calls; session children report through `Perceived`.

`recall` reads the past. `status` reads the present: model/store identity, time,
cadence, in-flight effects, sessions, wakes, watermark, and substrate notices. It
is own-condition-only; detailed system queries go through `run`. The same current
condition should also be exportable as human-readable status projections; those
exports are transparent views, not authority. `find_tool` and the skill reader
keep large catalogs and procedure bodies out of the standing frame until
requested.

## Persistence And Recovery

The invariant is append-only event sourcing. The authoritative core store should
be embedded SQLite, while the store remains a directory so transparent
projections, blobs, logs, and copied seed files stay inspectable. SQLite is the
authority/control plane; filesystem artifacts outside it are either large
content or rebuildable views.

A store contains:

- `state.sqlite`: the authoritative structured store. It contains append-only
  `events`, recovery `snapshots`, durable `outbox` effects, durable `wakes`,
  schema/metadata, and projection watermarks.
- `memory/`: human-readable curated heads rebuilt from journaled memory edits.
  These files are transparent current projections, not a second source of truth.
- `status/`: human-readable current-condition projections such as in-flight
  effects, armed wakes, open sessions, grants, and substrate notices. These files
  are inspectable views and can be regenerated.
- `blobs/`: content-addressed media, large tool outputs, and oversized
  reasoning.
- `logs/`: operational logs and optional prompt/provider request snapshots for
  debugging. These are not authority.
- copied seed files such as the constitution.

The role, project, config, seed, and store layout is specified in
[docs/layout-and-config.md](docs/layout-and-config.md). The cwd seed, project
config, and `cwd/.galatea` store are fallback cases in that layout, not a
separate source of truth.

Recovery reads the last SQLite snapshot and re-folds the event tail past the
watermark. In-flight effects are recovered from the durable outbox and are
at-least-once: idempotent memory writes are safe; non-idempotent world effects
may repeat. `run` sessions do not survive restart; writes to dead sessions are
refused. A wake remains armed until its fired `Perceived` commits, so crashes
make wakes late, not silently lost.

Point-in-time state is a fold over a ledger prefix. Going back means cloning a
prefix to a new store, including the referenced blobs and copied seed, never
erasing the old store. This does not undo already-committed world effects.

Implementation contract:

- `decide` and `assemble` stay pure and total.
- World enters only as `Event` and leaves only as `Effect`.
- Each dispatched effect resolves to exactly one return event.
- Stored `CallId`s are read, not regenerated.
- One process owns one store lock.
- Authoritative writes to `state.sqlite` are transactional and durable. Event
  append, outbox staging, snapshot watermark movement, and wake state changes
  must not leave contradictory committed state.
- Filesystem projections and blobs use fsync and atomic rename discipline.
  Projection write failure is surfaced and repaired by regeneration; it does not
  override SQLite authority.

## Honest Limits

The runtime must state its real limits:

- **Mind opacity:** the runtime cannot inspect weights, verify motives, or
  distinguish real cognition from confabulation. Provider-returned reasoning is
  only what the provider exposes.
- **Reach is fallible:** the archive can be lossless while the agent still fails
  to ask the right `recall` query.
- **Stopping is dormancy:** rest is not a seal. The runner can stop the process;
  the agent can only keep resting.
- **Owner and provider sit outside the fence:** owners can kill, copy, seed, and
  provision; providers author the cognition and may drift.
- **Sender identity is transport-level:** `Sender` is trusted as given until an
  authenticated bus exists.
- **Hardware is finite:** the rule is lossless-or-stop, never silent eviction.
  Tiered archival storage is the agency-preserving answer; deliberate
  letting-go must be model/owner directed and accounted for.
- **Named substrate refinements remain:** bit-rot detection, event-schema
  migration, better mid-run memory corruption surfacing, bounded replay
  snapshots, back-pressure for perception floods, cancel-one for async `run`, and
  durable handling of missed timers.

## Beyond The Kernel

Extensions compose at existing boundaries:

- **Faces:** CLI, web, and future 3D surfaces render expression. Streaming tokens
  are provisional; the committed record is the completed `Replied` turn.
- **Society:** independent instances run their own stores on their own hardware.
  They reach each other as peers through messages, initially via `run` sessions
  and later through an authenticated bus.
- **Provider wires:** new providers are adapters. They add dialect rendering and
  response parsing, not kernel concepts.
