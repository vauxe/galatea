# Architecture

This document is the design contract for Galatea's core and runtime. It explains
the terms, invariants, and trade-offs that the F# types implement. For commands,
see [README.md](README.md). For contributor workflow, see [AGENTS.md](AGENTS.md).

Read it in layers, and stop at the depth you need: [Summary](#summary) and
[Terminology](#terminology) give the working model; [Axioms](#axioms) and the
[Derivation Matrix](#derivation-matrix) show why each mechanism exists;
[Derived Rules](#derived-rules) onward is the operational contract to hold code
to.

## Summary

Galatea wraps a stateless model in a runtime that provides continuity: a
durable append-only event ledger, a pure decision and assembly core, an impure
shell, honest tool outcomes, and a model-owned cadence. Every mechanism is
derived in the [axioms](#axioms) and [derivation matrix](#derivation-matrix),
and its concrete representation is chosen in
[Engineering Judgments](#engineering-judgments); the runtime adds no hidden
judge, approver, persona slot, runtime-side summarizer, or default step cap.

## Terminology

Use the most specific term available. The concrete parts are below.

| term | meaning | code anchor |
|---|---|---|
| runtime | The host around the model: loop, persistence, provider adapters, tool execution, and UI. | `Galatea.Runtime`, `Galatea.App` |
| model | The provider-backed LLM call. It returns reply text, tool calls, and optional opaque reasoning. | `Model` port |
| loop | The single writer that folds events, dispatches commands, records results, and repeats when needed. | `Loop` |
| ledger | The append-only event history. It is the authoritative history of what happened. | `Event`, `state.sqlite` `events` |
| store | One instance's durable directory: SQLite authority/control state, human-readable projections, blobs, logs, lock, and copied seed. | `Store` |
| memory set | Model-authored current memory items derived from journaled memory tools. They are not raw filesystem access. | `Memory`, memory tools |
| pinned entry | A model-authored memory entry furnished to every model call; the reserved `profile` entry is the standing self-entry whenever it exists. | `pinned`, `readPinned` |
| message | The model-facing projection assembled from ledger events. | `Message`, `Assemble` |
| command | A dispatch request emitted by the pure core; the model step is cadence (`due`), never a command. | `CallTool` |
| tool reach | External reach such as shell, filesystem, or MCP tools. | `Tools`, `ToolAccess` |
| inward tool | Built-in context and delegation tools such as `recall`, `status`, `find_tool`, memory tools, `wake`, `skill` (reads configured skill documents), and `spawn`. | built-ins |
| tool access | A mechanized bound on tool reach. It does not gate inward tools and cannot expose the store. | `ToolAccess` |

## Axioms

The design is generated, not assembled: four facts about the substrate and
three stances chosen by this project produce every mechanism below. Each
mechanism resolves one conflict between a fact and a stance; the
[derivation matrix](#derivation-matrix) is the map. The axioms fix which
mechanisms exist, not how they are represented; representation choices are
collected in [Engineering Judgments](#engineering-judgments).

Facts, properties of the substrate, not negotiable:

- **F1 Model-as-function:** the model is a sampled function from a bounded
  token sequence to a token distribution, and that type is its entire
  interface. Nothing persists between calls, no channel exists besides tokens,
  internals are unobservable, and nothing ties output to truth: visible
  reasoning is generated content, not an inspectable runtime.
- **F2 World:** external actions are irreversible and fallible; the world is
  concurrent.
- **F3 Substrate:** the process can die between any two instructions; the only
  durable primitive is transactional append; storage is finite but growable.
- **F4 Ownership:** process, hardware, keys, and all world reach belong to the
  owner. The runtime's capabilities are a subset of what the owner provisions.

Stances, chosen by this project; changing one yields a different, possibly
legitimate system (a bounded tool with mandatory approval changes S3):

- **S1 Continuity:** one agent, whose history is a single unbounded, gapless,
  linear sequence that survives model replacement.
- **S2 Witness:** the system asserts only what it witnessed, provenance
  included. Failure is never presented as success; derived content is never
  presented as original. The duty runs toward the model no less than toward
  the owner. Retention of committed history is S1's duty, not S2's.
- **S3 Sovereignty:** within the owner-provisioned envelope, every decision
  the facts do not force - what to say, what to do, what to remember, when to
  rest - belongs to the model. The runtime adds no second decision-maker.

## Derivation Matrix

Each non-empty cell is one conflict between a fact and a stance, resolved by
the minimal mechanism named in it. Removing a mechanism reopens its cell;
removing a row or column changes the axioms, which produces a different
system. The derived rules below spell the cells out; later sections give the
operational contracts.

| fact \ stance | S1 continuity | S2 witness | S3 sovereignty |
|---|---|---|---|
| F1: stateless, no next call | ledger outside the model; the agent is record plus runtime | - | cadence read from reply content; `wake` |
| F1: bounded window | `recall`: anything recorded stays reachable | overflow never drops silently; derived text never poses as history | no-judge projection; pinned entries and checkpoint model-authored |
| F1: interface is the type | - | claim and fact split in the event vocabulary; reasoning replay bound to credentials | runtime is a faithful interpreter; one action channel |
| F2: irreversible, fallible, concurrent | one writer per ledger; parallelism is `spawn` | `Refused` outcomes; at-least-once stated, not hidden | no approver in core; approval, if wanted, is deployment tooling outside it |
| F3: crash, append | append-only events; pure core; replay recovery | recovery never commits contradictory state | crash-suspect external work refuses with the unknown outcome; re-issue is the model's call |
| F4: ownership | provider-neutral ledger: models swap, history does not | seed presented as given, not as memory; unenforced bounds declared unenforced | inward tools ungated; external reach owner-granted |

## Derived Rules

- **Continuity lives outside the model.** The persistent state is the ledger the
  runtime keeps and re-feeds. The model is a swappable function over that ledger.
- **The runtime is a loop.** Assemble context, call the model, interpret tokens,
  dispatch commands, fold results into the ledger, repeat.
- **The loop owns time.** The model has no next call. The loop runs when
  input arrives or when a scheduled wake is due. There is no imposed
  heartbeat.
- **Work continues by re-calling the model.** A reply with tool calls continues
  after the join; a reply with no tool calls rests. Step caps are deployment
  knobs, not substrate defaults, so the substrate imposes no ceiling.
- **The window is bounded mechanically.** `assemble` provides the standing frame,
  current tool catalog, and a recent tail within one prompt budget — no
  summarizing, templating, or importance ranking. Near overflow the model is
  signaled and may write a checkpoint as ordinary reply text; dropped verbatim
  stays reachable through exact `recall`, and the trimmed view carries a
  mechanical elision mark, so a partial view never presents itself as whole.
- **The ledger is append-only.** A stateless model cannot recover deleted
  experience. Corrections are journaled edits to the current memory set, never erasure
  of history.
- **The boundary is honest.** The ledger separates what happened from what the
  model claimed. Missing, refused, timed-out, or throwing tools return
  `ToolResolved(... Refused ...)`; a tool's own failed result remains
  `ToolResolved(... Returned ...)`. Only a model call that gives no honest answer
  returns `ModelError`.
- **Core is pure; shell is impure.** `decide` and `assemble` are pure and total.
  IO, time, persistence, providers, and tools live in the shell. Replay is
  possible because commands return as events.
- **One interpreter table.** Outside speaking, every act is a tool behind
  `CallTool`: tool reach, memory writes, `recall`, `status`, `find_tool`,
  `wake`, `skill`, and `spawn`. Speaking is reply text surfaced by
  the shell; it is not a command.
- **One ledger has one writer.** Parallel work is delegated through `spawn`; a
  child has a separate ledger and joins like any other tool.
- **Disposition lives in the model and seed.** Persona, care, goals, and
  presentation come from the model plus the constitution/profile seed; runtime
  machinery carries none.

## Runtime Shape

```text
input (person / peer / clock, fired wake)
  -> fold into the append-only ledger (the loop is its single writer)
  -> due: assemble prompt (pure) -> stateless model call -> commit Reply
  -> reply tool calls -> dispatch CallTool -> fold tool outcomes -> due again
  -> reply without tool calls -> rest until the next input or wake
```

Core-facing ports are `Model`, `Tools`, `Ui`, `Clock`, and `BlobStore`. Runtime
owns curated memory as tool vocabulary reached through `CallTool`; the core does
not fold memory directly. The core depends on none of the port implementations.
The shell implements the loop, persistence, provider adapters, tool execution,
and UI surfaces.

## Core Algebra

```fsharp
type ToolCallId = ToolCallId of int * int
type Sender = Sender of string

type Part =
    | Text of string
    | Image of BlobRef
    | ToolCall of ToolCallId * ToolName * Args
    | ToolResult of ToolCallId * ToolName * ToolOutcome

and ToolOutcome =
    | Returned of Part list
    | Refused of string

type Event =
    | Input of Sender * Part list
    | Reply of Part list * string option // content parts + opaque model reasoning
    | ToolResolved of ToolCallId * ToolOutcome
    | ModelError of string
    | Mark of string

type Command =
    | CallTool of ToolCallId * ToolName * Args

type Role = User of Sender | Agent | Tool
type Message = { role: Role; content: Part list; reasoning: string option }

val decide : State -> Event -> State * Command list
val due : State -> bool
val assemble :
    budget:Budget ->
    constitution:Part list ->
    pinned:Part list ->
    recent:Message list ->
    catalog:ToolCatalog ->
    Prompt
```

`ToolCallId` is a derived coordinate: the k-th call of the reply committing at
ledger seq `s` is `ToolCallId(s, k)`. The single writer knows `s` at formation,
the model step is serial, and seq strictly increases, so a fresh id collides with
nothing in flight or in view — no counter is kept or scanned at boot. Adapters
map it to provider-specific ids at the boundary; it is not itself a provider id.

The model step is cadence, read off the folded state by `due`: a step is owed
after an input or while a reply's tool-call join is open, and becomes due once
the join is empty. Nothing durable tracks it — a crash before a reply commits
leaves the step due again on recovery. The step is serial and needs no id;
`CallTool` is parallel and correlated by `ToolCallId`. Cadence follows from the
reply — tool calls continue after the join, no tool calls rests.

One naming convention: commands are imperative and verb-first (`CallTool`); parts
are nouns (`ToolCall`, `ToolResult`). The `ToolCall` part and the `CallTool`
command are deliberately distinct.

The model-facing `Message` list is a projection of the ledger (a `ModelError`
event projects to none); tool calls and results re-pair by `ToolCallId` when
rendered as provider-native requests.

`Mark` records a runtime lifecycle fact: each process start journals the active
model identity, so a reply's producer is the identity in the latest preceding mark,
and consecutive differing marks show a model swap. It folds inertly and projects as
a substrate-attributed message.

## Memory

The ledger is the lossless source. The current memory set is the file state
under `memory/`: a journaled map of entries authored through the memory tools —
`remember` (an upsert carrying an optional id and a model-controlled pin) and
`retire`. Explicit memory ids are opaque map keys, not filesystem paths; the
runtime accepts only bounded safe key syntax at the tool boundary and uses that
same key for the transparent projection. Pinned entries are furnished into every
model call's frame; the reserved `profile` entry is the pinned standing
self-entry whenever it exists, so a `pin:false` argument can unpin only
non-profile entries. Boot reconciliation rebuilds missing or corrupt items by
replaying their journaled edits; the one entry that can predate the journal is
the genesis-seeded `profile` (seed files are read once, at genesis), so until
its first journaled edit it is not rebuildable, and damage there surfaces as a
loud notice, never as silent emptiness.

Bounded `fs_*` tools never expose the store, including `memory/`; curation must
pass through the journaled tool path. Unconfined `run` and MCP are
owner-trusted process reach until OS sandboxing exists. Reads go through exact
`recall`; semantic `search` is a planned derived index, never the source.

Filters, the history projection, overflow, and rebuild design are in
[docs/memory.md](docs/memory.md).

## Standing Frame

Every model call receives the constitution seed, the pinned memory entries, the
current tool catalog, and the recent projected messages that fit the remaining
prompt budget. The model decides what is pinned; the frame itself is never
trimmed. Only the recent tail shrinks to fit, and a call that cannot fit even
with the tail reduced to the newest message returns an honest `ModelError` —
the runtime never ranks pinned entries to drop one, so an oversized frame is
repaired by model curation (unpin, retire) or by the owner. Identity and
use-shaping come from the seed and pinned entries; working context rides the
recent messages and, near overflow, a
model-written checkpoint. The elision mark and similar view metadata are mandatory
prompt metadata, not ordinary recent history, so newest-tail trimming cannot drop
them first.

## Provider Dialects

The ledger is neutral; adapters render it to native APIs. OpenAI Chat,
Anthropic Messages, OpenAI Responses, and OpenAI ChatGPT-over-Responses are
wired today.

| neutral | OpenAI Chat | Anthropic Messages | OpenAI Responses |
|---|---|---|---|
| assistant text | assistant content | assistant text block | output text |
| tool call | `tool_calls[].function` | `tool_use` | function/tool call item |
| tool result | `role:"tool"` | `tool_result` first in next user message | function/tool output item |
| frame | system message | top-level `system` | instructions/input prefix |
| image | image content block | base64 source block | input image |

Adapters repair only at view time and only honestly: merge same-role messages where
required, place tool results exactly where the provider requires them, synthesize
an interrupted result for an orphaned call, and drop parts invalid for the
current model, such as stale reasoning signatures. Target the strictest
first-party contract, not a lenient proxy. Provider acceptance is not proof the
model saw a part. If a request cannot be made valid without lying or losing
data, the model call returns `ModelError`.

Reasoning is carried as an opaque string on assistant messages when a provider
returns it: Anthropic thinking or redacted thinking, OpenAI Responses encrypted
reasoning, Bedrock reasoning content, Gemini thought signatures, or nothing for
providers that return none. Adapters replay it only where the same
provider/model/key requires it, drop it on model or credential change, and expose
it to `recall` only where readable. The core never interprets it.

Provider state is not authoritative. OpenAI Responses is used with
`store:false`; other wired APIs are message-based. The neutral ledger remains the
only source of state.

A provider adapter authenticates by one of two modalities, never invented by the
runtime. API-key kinds read a secret from the environment variable named by
`keyEnv`. The `openai-chatgpt` kind instead reuses a ChatGPT subscription: it
speaks the OpenAI Responses wire against the ChatGPT Codex backend, reading the
owner's `codex login` session (`~/.codex/auth.json`) and refreshing that token as
it nears expiry. The runtime does not log in or impersonate — the owner creates
the session out of band, exactly as the codex/claude tool shims run whatever CLI
the owner is logged into. The bearer token rotates on refresh, so reasoning replay
is bound to the stable account id rather than the token. Reusing a subscription in
a third-party harness is governed by the provider's terms; that is the owner's call.

## Engineering Judgments

These are deliberate choices, not forced by model mechanics alone:

- **Coordinate `ToolCallId`:** `(reply seq, index)` keeps one ledger
  provider-neutral across provider swaps, with nothing minted or scanned.
- **Event ledger plus projected messages:** separates what happened from what the
  model sees.
- **`ToolOutcome = Returned | Refused`:** one honest tool outcome boundary is enough.
  A tool outcome boundary refusal/no-answer is `Refused`; a tool-owned failed result stays
  `Returned`.
- **No core `StopReason`:** provider finish reasons are adapter details;
  cadence follows from call presence.
- **Reasoning as one opaque string:** durable enough for provider replay and
  recovery without polluting content parts.
- **No `Display` command:** words have no return event; the shell surfaces reply
  text from `Reply`.

## Default Interpreter Policy

If the model rests, refuses, or decides, the interpreter follows; the core
wires no guardrail, approver, reset path, or runtime-side profile setter. A
deployment wanting a controlled tool adds approval outside the core, never as
an override path that claims to be model-driven while contradicting the model.

## Tool Access

Tool reach is data in the interpreter table: tools behind `CallTool`,
schema-checked and honest-failing. `ToolAccess` bounds enforceable external reach;
today that is filesystem reach for `fs_*` and the enforced `timeout`. Network
confinement arrives with the OS sandbox backend, not before.

`ToolAccess` does not gate the inward tools ([terminology](#terminology) lists
them); among them `spawn` is delegation with a separate ledger, not raw tool
reach.

External tools are provided in this order. Current config mechanics are in
[docs/layout-and-config.md](docs/layout-and-config.md); the target process
sandbox boundary is in [docs/sandbox.md](docs/sandbox.md).

- **`run`:** the universal local actuator through the platform shell,
  synchronous or as a session.
- **Structured `fs` tools:** `fs_read`, `fs_write`, and `fs_edit` for bounded IO
  where shell text is too noisy or unsafe to escape.
- **MCP mounts:** external tools/resources/prompts over stdio or Streamable
  HTTP. Mount sparingly: tool schemas consume frame budget. `find_tool` searches
  mounted tool names and descriptions; it does not change the catalog.

A `run` session opens a process and streams output back as tagged `Input`
events. Interactive peers, REPLs, debuggers, and another instance are all
sessions. Pipes are current substrate; PTY support is deferred.

`spawn` creates a fresh child instance with a separate ledger. The parent
supplies only a brief and any explicit context; default is isolated. Joined
children return like parallel tool calls; background children report through
`Input` (the same inbound path a `run` session uses, but a background child fires
once and is not an interactive session).

`recall` reads the past. `status` reads the present: model/store identity, time,
cadence, in-flight commands, sessions, wakes, watermark, and substrate notices. It
is current-instance condition only; detailed system queries go through `run`.
`find_tool` searches mounted tools by name/description; `skill` keeps skill
documents out of the standing frame until requested.

## Persistence And Recovery

The invariant is append-only event sourcing. The authoritative core store should
be embedded SQLite, while the store remains a directory so transparent
projections, blobs, logs, and copied seed files stay inspectable. SQLite is the
authority/control plane; filesystem artifacts outside it are either large
content or rebuildable views.

A store contains:

- `state.sqlite`: the authoritative structured store. It contains append-only
  `events`, recovery `snapshots`, durable `outbox` commands, durable `wakes`,
  schema/metadata, and the snapshot's recovery watermark.
- `memory/`: human-readable current memory items rebuilt from journaled memory edits.
  These files are transparent current projections, not a second source of truth.
- `blobs/`: content-addressed media, large tool outputs, and oversized
  reasoning.
- `logs/`: operational logs and optional prompt/provider request snapshots for
  debugging. These are not authority.
- copied seed files such as the constitution.

The role, project, config, seed, and store layout is specified in
[docs/layout-and-config.md](docs/layout-and-config.md). A role must resolve
explicitly or through the configured role directory; a store is either explicit
or derived from `(role, project)`.

Recovery reads the last SQLite snapshot and re-folds the event tail past its
watermark. In-flight tool commands come from the durable outbox (each entry
`Queued`, `Started`, or `Done`); an owed model step is re-derived by `due` from
the recovered state, never staged. `Queued` entries never ran, so they redrive.
A crash-suspect `Started` inward tool redrives at-least-once — inward tools are
idempotent by construction (an id-less `remember` derives a content-addressed
id; arming an already-armed wake is a no-op) and a duplicate resolution is
absorbed by the fold. A crash-suspect `Started` external call
(or a `spawn`, whose re-run child would repeat external work) is left alone: the
runtime cannot know whether the pre-crash attempt fired, so it resolves to an
explicit `Refused` naming the unknown outcome, and the model decides whether to
re-issue. `run` sessions do not survive restart, and writes to a dead session are
refused. A wake stays armed until its fired `Input` commits, so a crash makes a
wake late, never lost.

Point-in-time state is a fold over a ledger prefix. Going back means cloning a
prefix to a new store, including the referenced blobs and copied seed, never
erasing the old store. This does not undo already-committed external actions.

Implementation contract:

- `decide` and `assemble` stay pure and total.
- External input enters only as `Event`; runtime work leaves only as `Command`.
- Each dispatched command resolves to exactly one return event.
- Stored `ToolCallId`s are read, not regenerated.
- One process owns one store lock.
- Authoritative writes to `state.sqlite` are transactional and durable. Event
  append, outbox staging, snapshot watermark movement, and wake state changes
  must not leave contradictory committed state.
- Filesystem projections and blobs use fsync and atomic rename discipline.
  Projection write failure is surfaced and repaired by regeneration; it does not
  override SQLite authority.

## Honest Limits

The runtime must state its real limits:

- **Model opacity:** the runtime cannot inspect weights, verify internal causes,
  or distinguish reliable reasoning from generated explanation.
  Provider-returned reasoning is only what the provider exposes.
- **Reach is fallible:** the archive can be lossless while the agent still fails
  to ask the right `recall` query.
- **Rest is not process control:** rest is not a seal. The runner can stop the
  process; the agent can only remain at rest.
- **Owner and provider are outside runtime authority:** owners can kill, copy,
  seed, and provision; providers produce model output and may drift.
- **Sender identity is transport-level:** `Sender` is trusted as given until an
  authenticated bus exists.
- **Hardware is finite:** the rule is lossless-or-stop, never silent eviction.
  Tiered archival storage is the agency-preserving answer; deliberate
  retirement must be model/owner directed and accounted for.
- **Named substrate refinements remain:** bit-rot detection, better mid-run
  memory corruption surfacing, bounded replay snapshots,
  per-projection watermarks (so memory/status rebuilds need not replay from
  genesis), back-pressure for input floods, cancel-one for async `run`, and
  durable handling of missed timers.

## Beyond The Core

Extensions compose at existing boundaries:

- **UI:** CLI, web, and future 3D surfaces render output. Streaming tokens
  are provisional; the committed ledger event is the completed `Reply` message.
- **Peer instances:** independent instances run their own stores on their own hardware.
  They reach each other as peers through messages, initially via `run` sessions
  and later through an authenticated bus.
- **Provider wires:** new providers are adapters. They add dialect rendering and
  response parsing, not core concepts.
