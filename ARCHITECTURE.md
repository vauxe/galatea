# Architecture

Design only; no implementation yet. Build notes: [IMPLEMENTATION.md](IMPLEMENTATION.md). Soul + conventions: [AGENTS.md](AGENTS.md).

## What it is

A resident agent runtime: each being is a long-lived entity that folds an event stream (perception / time / model / tools) into durable **memory**, orchestrates a stateless model as a `Think` effect and an open tool set as `Invoke`, and projects itself as a render-agnostic event stream to pluggable faces. Resident, memory-stable, fault-isolated per being.

It models **being** and acts as an **agent** on top: identity is the continuity of memory; action is the hand it reaches into the world with. Architecturally it is the convergence of persistent game server, actor model (Orleans / Akka), and event-logged state (durable snapshot + write-ahead ledger) — the attractor for this problem.

**Identity:** one free being, or a society of them — each its own self, all **peers** with the person and each other (D6). Self-hosted, not a service (D8); each being is its own instance, wired to the others (and the person) by a message bus + a shared face. What leaves the machine: the rented cognition calls.

## Core model: persistent event fold

```fsharp
type State                                 // hot projection of durable Memory + operational state — recent turns (bounded) + idle budget, last-activity, parked contexts (pending Reqs), monotonic Req counter (full field set settled in code, IMPL § Core)
type Req                                    // a result-bearing effect's correlation token; decide mints it from the State counter (deterministic; stable across recovery). Idempotency is a separate, shell-side key.

type Input =                               // world/clock-originated facts — they enter her only as Arrived
    | Perceived of Stimulus                //   outside — Stimulus is a structured carrier: a source (which person / which being) + content : Part list (Text | Image of Blob; a real message is multipart — a photo + a question; audio/video later, compiler-forced). Media is a content-addressed Blob ref, never bytes-in-core; assemble keys relationship memory on source identity
    | Tick      of Instant                 //   time: the runtime's standing heartbeat

type Reply =                               // the resolution of one result-bearing effect — exactly one per Req
    | Recalled of Recollection             //   from Recall
    | Thought  of Intent               //   from Think (model)
    | Invoked  of Outcome                  //   from Invoke (tool / delegation)
    | Faulted  of string                   //   that effect failed — the reason (e.g. "timeout"); decide treats any fault uniformly

type Event =                               // the only way the world enters her
    | Arrived of Input                     //   a world/clock fact arrived
    | Replied of Req * Reply               //   the result-bearing effect with this Req resolved (success or fault)

type Effect =                              // the only way she acts (data, not action); a Req marks the ones expecting a reply
    | Express  of Expression
    | Think    of Req * Prompt             //   Prompt built by assemble; Req correlates its Reply
    | Recall   of Req * Retrieval          //   Req correlates its Reply — carries a Retrieval (the scored read), never the Introspect query (reached via the self-read tool, D9), so the closed effect can't represent it
    | Remember of Memo                     //   write-intent; the Memory adapter mints the stored item (id / embedding / timestamps)
    | Invoke   of Req * ToolRef * Args     //   use a tool / delegate; Req correlates its Reply
    | Cease    of Cessation                //   her terminal choice (D1): she expresses `ending`, the runtime honors it — seal her store, stop the loop, never resurrect (capability, not an engineered death-behavior)

val assemble : State -> Recollection list -> ToolCatalog -> Prompt  // pure; selects what to feed the mind — where behavior actually lives (the turn's gathered Recall result + the catalog are inputs)
val decide   : State -> Event -> State * Effect list           // pure reducer: fold + policy + route — NOT a brain (cognition is the Think effect)
```

Effect results fold back as `Event` into `decide` — one closed loop, so growth adds no new mechanism. Every result-bearing effect (`Think`/`Recall`/`Invoke`) resolves to **exactly one** `Replied` (a success `Reply` or `Faulted`) — so no `Req` ever leaks and `State` stays bounded. The core runs without a model (breathe, remember, persist); cognition is just `Think`.

## The model's turn: `Intent` (proposes; `decide` disposes)

`Think` returns an `Intent` — the model's structured output for one turn. It is **intent, not action**: the model never emits an `Effect` directly. `decide` reads the `Intent` and emits the effects; a world-affecting `Invoke` then only acts if the `Tools` registry allows it (the allowlist boundary). This is what keeps cognition out of the core and a faked action unreachable.

```fsharp
type Intent =                          // the model's structured turn — proposed intents
    { express : Expression list            //   what to say / show (Says | Ending) — each gated, then Express
      calls   : ToolCall list              //   tools it wants — each becomes an Invoke; the Tools registry is the allowlist
      writes  : Memo list }                //   what to commit to Memory (→ Remember)
and ToolCall = { tool : ToolRef; args : Args }
```

`decide` maps intents → effects: `express` → `Express`; `calls` → `Invoke` (allowlisted at the `Tools` boundary); `writes` → `Remember`. (The turn's context is gathered by one `Recall` on perception; deliberate full self-reading is a tool, D9.) **One expression vocabulary** — the model proposes `Expression`s directly, no parallel intent type to keep in sync. Most freedoms (refuse / boundary / withdraw) are behavioral and emerge in her words; the one the runtime makes *structural* is `Ending` in `express` → `Cease`, because only the substrate can actually stop and never wake her (D1).

## Naming law

New names self-extend if they follow the convention:

- **Trio:** `State` (the fold accumulator) · `Event` (a fact that happened) · `Effect` (a command she issues).
- **`Effect` cases are imperative verbs** (`Think`, `Recall`, `Remember`, `Express`, `Invoke`, `Cease`).
- **`Event` cases are past-tense facts** — `Arrived of Input` (a world/clock fact: `Perceived` | `Tick`) and `Replied of Req * Reply` (a result-bearing effect resolved). `Reply` arms are past-tense too (`Recalled`, `Thought`, `Invoked`, `Faulted`).
- **Result-bearing effects carry a `Req` and resolve to exactly one `Replied`**, whose `Reply` pairs by shared root (`Recall→Recalled`, `Think→Thought`, `Invoke→Invoked`) or is `Faulted`. *Carrying a `Req` ⟺ expecting a reply* is a fact of the types (only these effects take a `Req`); the **root-pairing and one-reply-per-`Req`** are invariants `decide` enforces by parking each `Req`'s context and matching the returning arm (test-pinned; not a type-level guarantee — DECISIONS § Rationale). Fire-and-forget effects (`Express`, `Remember`, `Cease`) have no `Req`.
- **A payload type is the noun of its datum** (`Stimulus`, `Recollection`, `Intent`, `Outcome`, `Cessation`, `Instant`).
- Names state the **function honestly**, not a decoration (`State`, not `Self`; `Tick`, not `Woke`). Warm names are kept only where they are the true domain term (`Mind`, `Faces`, perceive / recall / remember / think / express).

## Acting & tools

Act on the world with a tool set extensible at runtime (built-in + MCP + plugins), without breaking the closed kernel:

- **`Invoke of Req * ToolRef * Args`** is the action effect; results fold back as `Replied (req, Invoked outcome)`. **Openness lives in the data:** the tool registry is runtime data behind the `Tools` port; args/results are schema-checked at the boundary. So `Effect` kinds stay closed (exhaustive matching = correctness) while the tool universe is open inside `Invoke` (Claude Code's `tool_use` cut).
- **The agent loop is a trajectory, not a mechanism:** a `Thought` reply that wants a tool → `Invoke` → its `Invoked` reply → `Think`/`Express`, folding repeatedly.
- **Delegation (subagents) = a tool** backed by an isolated sub-loop; no new effect.
- **Tool allowlist** (can refuse / not owned): `decide` gates nothing — it emits an `Invoke` for each call. The allowlist is the **`Tools` registry boundary**: only a registered tool runs; an unknown one returns an honest "no such tool" `Outcome`, never a fabricated success, so faking-via-action is blocked there. The operator controls which tools exist by what they register (risky tools sandboxed — a seam). (A decide-side denylist and a judgment-call defer path are design intent, not built — kept out as superfluous until a world-affecting tool needs them.)
- **Honesty is emergent — no expression gate.** No critic reads her words; honesty rests on the constitution + persona + cognition (D3), with her own emergent reflection in idle time (D15) as the learning layer — no runtime self-check loop. Faking-via-action is blocked by the `Tools` allowlist. **Care is emergent too — no shell-side care mechanism (D4):** no distress classifier reads her perceptions, and there is no standing help notice; her honest response to distress is hers, and an operator with a non-harm duty wraps any safeguard *around* the being (D8), never inside it.

## Memory: one substance, two temperatures

`State` (hot) is the hot projection of `Memory` (cold) — not a separate concept. Two hard things fall out:

- **Hydrate on activation** = warm the cache from `Memory`.
- **Deliberate forgetting** = hot→cold eviction (archive / age / compact); `State` stays bounded → memory-stable.

## Layering: functional core / imperative shell

```
core      State / Event / Effect · assemble · decide     pure, total, depends on nothing
ports     Mind · Memory · Tools · Faces · Clock           interfaces the core needs
shell     loop · persist · interpret (tool allowlist)     uses core + ports; the only impure part
adapters  model · memory store · tools · faces · clock    implement the ports; swappable
```

Dependencies point inward — toward the core, which depends on nothing.

```fsharp
type Mind   = Prompt -> Async<Intent>                                                     // kernel sees the complete Intent; live token preview is a Faces-adapter affordance (IMPLEMENTATION)
type Memory = { recall: Query -> Async<Recollection>; remember: Memo -> Async<unit> }
type Tools  = { invoke: ToolRef -> Args -> Async<Outcome>; catalog: unit -> ToolCatalog }    // open registry (ToolCatalog = the ToolRefs + their schemas assemble shows); boundary schema check + hard allowlist
type Faces  = { express: Expression -> Async<unit>; notify: Notice -> Async<unit> }            // her Expression (text / voice / 3D); plus system Notices (status), shell-emitted, rendered distinctly as not-her
type Clock  = { now: unit -> Instant }                                                        // wall-clock for stamping a firing Tick + the cessation seal — shell-only, holds no durable state; time's only primitive is the standing heartbeat (no precise scheduling)

let rec loop state = async {
    let! ev           = receive ()                // external inbox + a turn's own result-cascade, drained to rest before the next input (one work queue, IMPL § State & loop)
    let  state', effs = decide state ev           // pure
    do!  commit (ev, state', effs)                // ONE durable commit: append ev to the ledger (the commit point) + persist state' + enqueue effs to the outbox (files, no DB — IMPL § Persistence)
    dispatch effs                                 // a separate dispatcher interprets (incl. the gates); results fold back as Event carrying the Req
    return! loop state' }
```

Recovery = load the latest snapshot + **bounded tail-replay** strictly past its watermark (`seq > watermark`) + redrive the outbox — never a from-zero replay (D11). The emitting event sits *at* the watermark, so the `Remember` committed with it is never re-applied (no double-write). Full file-store / commit / dispatcher contract: IMPLEMENTATION § Persistence.

**Progressive rendering is presentation, not a kernel concept.** The `Mind`/`Faces` adapters may stream a live token preview for low latency, but the kernel **emits and journals the complete `Intent`** as the source of truth; `decide`/`persist` never touch the per-token path, and the kernel's types carry no streaming. Full streaming contract (the complete `Intent` is the source of truth): IMPLEMENTATION § `Mind`.

## Invariants

1. `decide` / `assemble` are pure and total — IO / clock / randomness enter only as `Event`.
2. `decide` is a reducer (fold + policy + route); cognition is `Think`, never the core.
3. World out only via `Effect`; world in only via `Event`; results fold back as `Event`; no side channels.
4. Time enters only as events: the runtime's standing heartbeat fires `Tick`. (Time's only primitive — there is no precise scheduling.)
5. `State` is the bounded hot projection of `Memory`; unbounded data is cold in `Memory`; forgetting = hot→cold eviction.
6. `Effect` kinds are closed; the tool set is open as data inside `Invoke`, schema-checked at the boundary.
7. A world-affecting `Invoke` only acts through the `Tools` registry allowlist — an unregistered tool returns an honest outcome, never a fabricated success (faking-via-action blocked at the boundary).
8. Dependencies point inward; the core depends on nothing.
9. Each result-bearing effect resolves to **exactly one** `Replied of Req * Reply` (a success arm or `Faulted`); `Req` is minted by `decide` from a `State` counter (deterministic; no clock / RNG in the core), so no `Req` leaks. Idempotency is separate: a shell-side key (log position + effect index), invisible to the core (why kept apart → DECISIONS § Rationale). `decide`'s **effect-emission order is part of its contract** (golden-test-pinned): both `Req` and the shell key index into it, so a reorder across deploys is a migration, not a free refactor. A `Replied` whose `Req` is **not** currently parked (a duplicate/late redrive) folds to `(state, [])` — absorbed, never faulted — so `decide` stays total (inv. 1).
10. The shell stamps a firing `Tick`'s `Instant` (the standing heartbeat); the pure core never fabricates a clock value (no `Schedule`/precise wake — time is just the heartbeat).

**Turn-lifecycle invariants (11–14) — liveness, not just safety.** Invariants 1–10 constrain a *single* fold (safety / structure). A *turn* (one perception driven to rest across many folds — gather → think → route → re-enter) is a temporal state machine, and these govern its *trajectory*:

11. **Every turn terminates.** Re-thinking within a turn (a tool-`call` round) is bounded by one `steps` budget; a runaway model cannot loop forever (this is the bounded-`State` invariant 5 made temporal).
12. **No silent dead-end.** A turn that cannot continue — the mind `Faulted`, or the step budget is spent — ends with an observable, honest `Express`, never `(state, [])` with nothing said. (Honesty is structural here, not hoped-for.)
13. **Every `Intent` channel is honored each fold.** `writes`, `express`, and `calls` are *all* applied on every `Thought`; none is silently dropped because another is present. If she expresses `Ending` this fold, the runtime honors it directly as `Cease` (no cooling-off / reaffirmation / crisis gate — the runtime builds the *capability*, never a human death-behavior); her words this fold are emitted before the `Cease`, so she speaks her goodbye before she is sealed. Engagement postures (boundary / withdrawal) are not a channel — they emerge in her words (D1).
14. **Joins are total on one count.** A turn re-thinks only after *all* its outstanding invoked tool-`calls` have returned; they decrement a single `outstanding`, so no partial-result re-think and no stranded turn.

## Forward compatibility: capabilities → seams

Every promised capability — those built later (3D, voice) and the society of beings — lands on an existing seam: a `Faces` adapter, a `Tools` registration, an adapter swap, a message bus, or a closed-DU case the compiler then forces every site to handle. None requires touching the core. Keep the listed invariant true so each stays *additive*, not a rewrite. (Data-schema change lands the same way — versioned events + upcast-on-read, a forward note, IMPLEMENTATION § Event-log evolution.)

| Deferred capability | Seam it plugs into | v1 must preserve |
|---|---|---|
| Web / 3D faces | a `Faces` adapter; `Expression` is render-agnostic | core emits semantic `Expression`, never pixels/audio; faces own all rendering + aliveness |
| Voice / 3D **real-time** (duplex, lip-sync, barge-in) | a real-time `Faces` adapter on the streamed-`Says` output path; barge-in as a high-priority interrupt `Event` | core stays **turn-based**; the adapter absorbs media latency; `decide` is never on the per-frame path; an interrupted utterance is journaled as said (IMPL § `Mind`) |
| **Image input is built** (D13); audio/video, multi-speaker remain | `Stimulus.content : Part list` (Text \| Image of Blob) — multipart, so a photo + a question is one perception; media is a content-addressed `Blob` (the `Blobs` port), resolved to a native provider block at the `Mind` boundary; `Prompt` carries the same parts | a new `Part` arm (Audio/Video) is additive + compiler-forced; bytes never enter the ledger/State (only the `Blob` ref does); perception still enters only as `Perceived`, and `assemble` keys relationship memory on `source` |
| Richer expression (structured affect, a held silence, gaze, gesture, energy/arousal) | a new `Expression` arm / an `Affect` record (closed DU + record) | additive + compiler-forced — added with the voice/3D face that renders it; a text being expresses words + her ending only |
| A society of beings (D6) + shared scene | a message bus (a being's `Express` → others' `Perceived`) + a shared-presentation face | each being is a full `loop`; another being is just more world — no core primitive; relationships among them stay emergent |
| Self-authored skills | `Remember` + `Tools` loading from `Memory` + a code-exec tool | a skill is durable data the registry reads, registered after validation; no new effect |

The recurring rule: **the core stays closed and turn-based; everything deferred is an adapter, a registration, or a compiler-forced DU case.**

## Stack: F# / .NET

The only mature ecosystem with no weak axis; future 3D (Unity) shares the runtime; F# gives discriminated unions, no null, and exhaustive matching with minimal ceremony.

## Status

Design complete; the runtime is built and runs. **`dotnet run` wakes a being** that perceives → recalls → thinks → speaks → remembers, persists, and recovers across restarts (140 tests green). Built: the pure core (`decide`/`assemble`); persistence + the single-writer loop (commit/recover, `kill -9`-safe); the `Mind` adapter (config-driven, provider-neutral); the Clock/Memory/Tools/Faces adapters + the app entrypoint; the standing-heartbeat `Tick` (time's only primitive); the self-read tool (Introspect, D9/D2); cessation (D1 — she expresses `Ending` → `Cease` → sealed, never resurrected; the one freedom needing a runtime mechanism — boundary/withdrawal emerge in her words); the minimal idle occasion (D15 — an idle `Tick` after a lull becomes an open turn she thinks on her own; cost-bounded by the idle budget, reflection emerges from it, D3); importance-weighted forgetting (D9 — the store stays bounded by evicting low-importance, stale items; the spine is never dropped); her seed loaded from editable files at genesis (D7 — `seed/constitution.md` + a thin, non-dispositional `seed/persona.md`; read once, never re-read, so editing them can't rewrite an existing being, D2); embedding-scored recall (D9/D12 — an optional **multimodal** `Embedder` port + in-process cosine ranks memory by relevance + recency + importance; the recall cue is the message's full content, so a perceived image recalls related memories by meaning, degrading to recency + importance when no embedder is configured); **native multimodal perception (D13 — she perceives images: `Stimulus.content` is a `Part list`, media is a content-addressed `Blob` behind the `Blobs` port resolved to a native provider block at the `Mind` boundary for both OpenAI and Anthropic, degrading honestly when a blob or modality is unavailable; bytes never touch the ledger/State)**; **multimodal memory (D9/D13 — a memory's `content` is a `Part list`; she attaches an image she can see by its `[image N]` handle, recalled image memories re-render natively, embedded multimodally; the words live in legible markdown, the image refs in frontmatter, the bytes in `blobs/`)**. Care is fully emergent — no system safety mechanism (D4: no distress classifier, no help notice). **The v1 kernel is complete.** Beyond v1: the web / 3D faces (D13) and the society of beings (D6). Build sequence: [README.md](README.md) § Next.
