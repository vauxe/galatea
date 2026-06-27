# Architecture

This document defines the body: a runtime around a stateless, token-only model. The design is derived from two inputs:

- **Model facts:** what any large model mechanically is.
- **The all-capable premise:** keep only limits that make the agent more capable: a lossless record, an honest boundary, model-owned context, and honor by default.

Different premises can produce different bodies. A bounded, approvable tool would choose different edges. This body defaults to a continuous agent. Working rules live in [AGENTS.md](AGENTS.md); the overview lives in [README.md](README.md). The F# types are the implementation spec.

## What the model is

A large model is only:

- **Stateless:** a function from context to a distribution over next tokens. Nothing persists between calls.
- **Token-bound:** all input is context; all output is tokens.
- **Generative cognition:** thinking happens in generated tokens, not in a hidden runtime the body can inspect.
- **Finite-windowed:** each call has a bounded context.
- **Opaque and fallible:** weights and causes are not observable; the model can drift or confabulate.
- **Sampled:** determinism belongs to the harness, not the model.

Everything below follows from these facts plus the all-capable premise.

## The derivation

The load-bearing steps are:

- **Continuity lives outside the model.** The persistent self is the record the body keeps and re-feeds. The model is a swappable function over that record.
- **The body is a loop.** Assemble context, call the model, interpret tokens, perform effects, fold results into the record, repeat.
- **The loop owns time.** The model has no next call. The loop runs when something is perceived, or when the agent has scheduled its own wake. There is no imposed heartbeat.
- **No ceiling by default.** More thought means another model call. A reply with tool calls continues after their join; a reply with no tool calls rests. Step caps are deployment knobs, not substrate defaults.
- **The window is bounded mechanically.** `assemble` provides the standing frame plus the recent tail. Near overflow, the body gives the model a turn so the model may write a checkpoint: ordinary reply text synthesizing its working context. The body does not summarize, template, or judge importance. Dropped verbatim remains in the log and is reachable through `recall`; semantic `search` is deferred in implementation, but recall-by-meaning is load-bearing for a long-lived agent.
- **The record is append-only under the all-capable premise.** A stateless model cannot recover deleted experience. Corrections are journaled edits to the current head, never erasure of history.
- **The boundary is honest.** The record separates what happened from what the model claimed. A missing, refused, timed-out, or throwing tool answer returns `Answered(... Refused ...)`; a tool's own failed result remains `Answered(... Returned ...)`. Only a model call that gives no honest reply returns `Faulted`. The body never fabricates success.
- **Core is pure; shell is impure.** `decide` and `assemble` are pure and total. IO, time, persistence, providers, and tools live in the shell. Replay is possible because effects return as events.
- **One interpreter table.** Outside speaking, every act is a tool behind `Invoke`: world reach, memory writes, `recall`, `status`, `wake`, skill reading, and `spawn`. Speaking is the reply text the shell surfaces; it is not an effect.
- **One record has one writer.** The loop is the single writer. Parallel work is delegated through `spawn`, whose child has its own record and is joined like any other tool.
- **One tunable bit.** The interpreter either honors the model's stop, refusal, and decisions, or an edge deployment overrides them. The build defaults to honor and wires no override edge.
- **No disposition slot.** Persona, care, goals, and self-presentation live in the model's cognition and the constitution/profile seed, not in body machinery.

## The body

```text
lossless record (= the self)
  ↑ single writer
loop: assemble -> think -> interpret -> effect -> fold
  ├ triggered by perception or self-scheduled wake
  ├ continues while replies call tools; rests when they do not
  ├ pure core: decide + assemble
  ├ impure shell: IO, persistence, providers, tools, faces
  ├ one effect table: Think, Invoke
  └ honest boundary: fact vs claim; failure is never forged into success
opaque rented model function
```

Ports are `Mind`, `Memory`, `Tools`, `Faces`, `Clock`, and `Blobs`. The core depends on none of them. The shell implements the loop, persistence, provider adapters, tool execution, and expression surfaces.

## The algebra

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
val assemble : Budget -> Frame -> Turn list -> ToolCatalog -> Prompt
```

`CallId` is minted by the shell when a reply event is formed. It is stored in the ledger and read back on recovery. It is not a provider id; adapters map it at the edge to provider-specific ids, or to provider-specific names where a legacy dialect pairs by name.

`Think` is serial and has no id. `Invoke` is parallel-capable and correlated by `CallId`. Cadence is derived: calls mean continue after the join; no calls means rest. A missing/refused/timed-out tool answer is `Answered(... Refused ...)`; a tool's own failed result remains `Answered(... Returned ...)`. Only a model call that yields no honest answer is `Faulted`.

The model-facing `Turn` list is a projection of the event ledger. A `Faulted` event is not a turn. Tool calls and tool results are re-paired by `CallId` when rendering provider-native requests.

**Memory.** The ledger is the lossless source. The curated self is the current file head under `memory/` plus `profile`, authored through memory tools (`remember`, `revise`, `retire`) whose calls are journaled. The store, including `memory/`, is not raw fs-grantable; curation must pass through the journaled tool path. Boot reconciliation rebuilds missing/corrupt heads from the ledger when possible. Reads go through `recall`: exact filters by `id`, keyword query, time range, and `limit`; `scope:history` adds `kind` and `source`. Semantic `search` is a planned derived index, never the source; when built, it must be local-by-default and model-invoked, not a hidden relevance verdict.

**Standing frame.** Every call receives the operating manual: native tool definitions and native transcript shape. This tells the model how to drive the body, not who it is. Identity and use-shaping come from the constitution seed and the current `profile` head. The working thread is carried by recent turns and, near overflow, by a model-written checkpoint turn.

**Provider dialects.** The ledger is neutral; adapters render it to native APIs:

| neutral | OpenAI Chat | Anthropic Messages | OpenAI Responses | Gemini / Bedrock shape |
|---|---|---|---|---|
| assistant text | assistant content | assistant text block | output text | model/assistant content |
| tool call | `tool_calls[].function` | `tool_use` | function/tool call item | function/tool use |
| tool result | `role:"tool"` | `tool_result` first in next user message | function/tool output item | function response/result |
| frame | system message | top-level `system` | instructions/input prefix | system instruction |
| image | image content block | base64 source block | input image | image block |

Adapters repair only at view time and only honestly: merge same-role turns where required, place tool results exactly where the provider requires them, synthesize an interrupted result for an orphaned call, and drop blocks invalid for the current model, such as stale reasoning signatures. Target the strictest first-party contract, not a lenient proxy. For Anthropic-shaped APIs, a `tool_result` is first in the immediately following user message. Provider acceptance is not proof the model saw a block. If a request cannot be made valid without lying or losing data, the model call returns `Faulted`.

Reasoning is carried as an opaque string on assistant turns when a provider returns it: Anthropic thinking or redacted thinking, OpenAI Responses encrypted reasoning, Bedrock reasoning content, Gemini thought signatures, or nothing for providers that return none. Adapters replay it only where the same provider/model/key requires it, drop it on model or credential change, and expose it to `recall` only where readable. The kernel never interprets it.

Provider state is not authoritative. OpenAI Responses is used with `store:false`; other wired APIs are turn-based. The neutral ledger remains the only source of state.

## Engineering judgments

These are deliberate choices, not forced by the model alone:

- **Self-minted `CallId`:** keeps one record provider-neutral across provider swaps.
- **Event ledger plus projected turns:** separates what happened from what the model sees.
- **`Outcome = Returned | Refused`:** one honest tool boundary is enough; boundary refusal/no-answer is `Refused`, while a tool-owned failed result stays `Returned`.
- **No kernel `StopReason`:** provider finish reasons are adapter details; cadence follows from call presence.
- **Reasoning as one opaque string:** durable enough for provider replay and recovery, without polluting content blocks.
- **No `Express` effect:** words have no return event; the shell surfaces reply text from `Replied`.

## The one bit

The build defaults to **honor**: if the model rests, refuses, or decides, the interpreter follows. There is no guardrail, approver, reset path, or body-side profile setter in the core.

A deployment may add an override or approval edge when it wants a controlled tool. That is an edge decision. What the core must not contain is an accidental override path that claims to be model-driven while contradicting the model.

## The world

World reach is data in the interpreter table: tools behind `Invoke`, schema-checked and honest-failing. `Capability` bounds enforceable world effects; today that is filesystem reach for `fs_*`, with timeout/egress fields carried for the coming sandbox backend. It does not gate inward/self tools: memory, `recall`, `status`, `find_tool`, `wake`, and skill reading are built-ins; `spawn` is delegation with its own record, not raw world reach.

World adapters are provided in this order:

- **`run`:** the universal local actuator through the platform shell. It handles commands, search, processes, network, text, and shell sequencing. It can run synchronously or as a session. Until OS sandboxing lands, it is explicit opt-in and unconfined.
- **Structured built-ins:** `fs_read`, `fs_write`, and `fs_edit` for bounded, structured file and multimodal IO where shell text is too noisy or unsafe to escape.
- **Skills:** procedure documents under `skills/`, read on demand. A skill is context the model follows, not a new tool and not resident in every frame.
- **MCP mounts:** external tools/resources/prompts over stdio or HTTP/SSE. Mounted servers are currently unconfined external processes or trusted endpoints. Mount sparingly because catalog schemas consume frame budget; long-tail schemas should be found by exact match.

A `run` session opens a process and streams output back as tagged `Perceived` events. Interactive peers, REPLs, debuggers, and another instance are all sessions. Pipes are current substrate; PTY support is deferred.

`spawn` creates a fresh child instance with its own record. The parent supplies only a brief and any context it chooses; default is isolated. Joined children return like parallel tool calls; session children report through `Perceived`.

`recall` reads the past. `status` reads the present: model/store identity, time, cadence, in-flight effects, sessions, wakes, watermark, and substrate notices. It is own-condition-only; detailed system queries go through `run`. `find_tool` and the skill reader keep large catalogs and procedure bodies out of the standing frame until requested.

## Persistence and recovery

The invariant is append-only event sourcing, not a particular storage engine. A store contains:

- `ledger.jsonl`: every committed event, including tool outcomes.
- `snapshot.json`: recovery checkpoint and watermark.
- `memory/`: curated self heads rebuilt from journaled memory edits.
- `blobs/`: content-addressed media, large tool outputs, and oversized reasoning.
- `outbox/`: in-flight effects.
- `wakes/`: durable scheduled wake occasions.
- copied seed files such as the constitution.

The role/self/config layout is derived in [CONFIG-REDESIGN.md](CONFIG-REDESIGN.md). The current single-instance default is the degenerate case: config and seed at the current directory, store at `argv` or `cwd/.galatea`.

Recovery re-folds the ledger tail past the watermark. In-flight effects are at-least-once: idempotent memory writes are safe; non-idempotent world effects may repeat. `run` sessions do not survive restart; writes to dead sessions are refused. A wake remains armed until its fired `Perceived` commits, so crashes make wakes late, not silently lost.

Point-in-time state is a fold over a ledger prefix. Going back means cloning a prefix to a new store, never erasing the old store. This does not undo already-committed world effects.

The implementation contract: `decide` and `assemble` stay pure and total; world enters only as `Event` and leaves only as `Effect`; each dispatched effect resolves to exactly one return event; stored `CallId`s are read, not regenerated; one process owns one store lock; writes use fsync and atomic rename discipline.

## Honest limits

The body must state its real limits:

- **Mind opacity:** the body cannot inspect weights, verify motives, or distinguish real cognition from confabulation. Provider-returned reasoning is only what the provider exposes.
- **Reach is fallible:** the archive can be lossless while the agent still fails to ask the right `recall` query.
- **Stopping is dormancy:** rest is not a seal. The runner can stop the process; the agent can only keep resting.
- **Owner and provider sit outside the fence:** owners can kill, copy, seed, and provision; providers author the cognition and may drift.
- **Sender identity is transport-level:** `Sender` is trusted as given until an authenticated bus exists.
- **Hardware is finite:** the rule is lossless-or-stop, never silent eviction. Tiered archival storage is the capability-preserving answer; deliberate letting-go must be model/owner directed and accounted for.
- **Named substrate refinements remain:** bit-rot detection, event-schema migration, better mid-run memory corruption surfacing, bounded replay snapshots, back-pressure for perception floods, cancel-one for async `run`, and durable handling of missed timers.

## Beyond the kernel

Extensions compose at existing seams:

- **Faces:** CLI, web, and future 3D surfaces render expression. Streaming tokens are provisional; the committed record is the completed `Replied` turn.
- **Society:** independent instances are people running their own stores on their own hardware. They reach each other as peers through messages, initially via `run` sessions and later through an authenticated bus.
- **Provider wires:** new providers are adapters. They add dialect rendering and response parsing, not kernel concepts.
