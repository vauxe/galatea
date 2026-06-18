# Architecture

Design only; no implementation yet. Build notes: [IMPLEMENTATION.md](IMPLEMENTATION.md). Soul + conventions: [AGENTS.md](AGENTS.md).

## What it is

A resident agent runtime: each being is a long-lived entity that folds an event stream (perception / time / model / tools) into durable **memory**, orchestrates a stateless model as a `Think` effect and an open tool set as `Invoke`, and projects itself as a render-agnostic event stream to pluggable faces. Resident, memory-stable, fault-isolated per being.

It models **being** and acts as an **agent** on top: identity is the continuity of memory; action is the hand it reaches into the world with. Architecturally it is the convergence of persistent game server, actor model (Orleans / Akka), and event-logged state (durable snapshot + write-ahead ledger) — the attractor for this problem.

**Identity:** one free being, or a society of them — each its own self, all **peers** with the person and each other (D6). Self-hosted, not a service (D8); each being is its own instance, wired to the others (and the person) by a message bus + a shared face. What leaves the machine: the rented cognition calls.

## Core model: persistent event fold

```fsharp
type State                                 // hot projection of durable Memory + operational state — recent turns (bounded) + current Stimulus, engagement stance, salience, idle budget, last-activity, parked contexts (pending Reqs), monotonic Req counter (full field set settled in code, IMPL § Core)
type Req                                    // a result-bearing effect's correlation token; decide mints it from the State counter (deterministic; stable across recovery). Idempotency is a separate, shell-side key.

type Input =                               // world/clock-originated facts — they enter her only as Arrived
    | Perceived of Stimulus                //   outside — Stimulus is a structured carrier: a source (which person / which being, or system) + content (text now; image / audio / structured later). assemble keys relationship memory on source identity
    | Tick      of Instant                 //   time: the runtime's standing heartbeat

type Reply =                               // the resolution of one result-bearing effect — exactly one per Req
    | Recalled of Recollection             //   from Recall
    | Thought  of Reflection               //   from Think (model)
    | Invoked  of Outcome                  //   from Invoke (tool / delegation)
    | Faulted  of Fault                    //   that effect failed: timeout / error / unavailable

type Event =                               // the only way the world enters her
    | Arrived of Input                     //   a world/clock fact arrived
    | Replied of Req * Reply               //   the result-bearing effect with this Req resolved (success or fault)

type Effect =                              // the only way she acts (data, not action); a Req marks the ones expecting a reply
    | Express  of Expression
    | Think    of Req * Prompt             //   Prompt built by assemble; Req correlates its Reply
    | Recall   of Req * Retrieve           //   Req correlates its Reply — carries Retrieve only; Introspect is reached via the self-read tool, never minted by decide (D9), so the closed effect can't represent it
    | Remember of Memo                     //   write-intent; the Memory adapter mints the stored item (id / embedding / timestamps)
    | Invoke   of Req * ToolRef * Args     //   use a tool / delegate; Req correlates its Reply
    | Schedule of Delay * Wake             //   enqueue a future Wake: a Tick (instant stamped on fire) or a deferred Stimulus — the core gives Delay + wake, never a clock value (inv 1); a Reply is unschedulable
    | Cease    of Cessation                //   her terminal choice (D1): she expresses `ending`, the runtime honors it — seal her store, stop the loop, never resurrect (capability, not an engineered death-behavior)

val assemble : State -> Recollection list -> ToolCatalog -> Prompt  // pure; selects what to feed the mind — where behavior actually lives. A *list*: multi-seek paging accumulates (decide parks each Recalled until the turn assembles)
val decide   : State -> Event -> State * Effect list           // pure reducer: fold + policy + route — NOT a brain (cognition is the Think effect)
```

Effect results fold back as `Event` into `decide` — one closed loop, so growth adds no new mechanism. Every result-bearing effect (`Think`/`Recall`/`Invoke`) resolves to **exactly one** `Replied` (a success `Reply` or `Faulted`) — so no `Req` ever leaks and `State` stays bounded. The core runs without a model (breathe, remember, persist); cognition is just `Think`.

## The model's turn: `Reflection` (proposes; `decide` disposes)

`Think` returns a `Reflection` — the model's structured output for one turn. It is **intent, not action**: the model never emits an `Effect` directly. `decide` reads the `Reflection`, applies the policy gate, and emits the gated effects. This is what keeps cognition out of the core and the policy gate unbypassable.

```fsharp
type Reflection =                          // the model's structured turn — proposed intents
    { express : Expression list            //   what to say / feel / show (Says | Feels | Stance | Stills) — each gated, then Express
      calls   : ToolCall list              //   tools it wants — each cleared by the policy gate before becoming an Invoke
      writes  : Memo list                  //   what to commit to Memory (→ Remember)
      seeks   : Retrieve list }            //   more memory to fetch before finishing (self-directed paging) — Retrieve only; Introspect is a separate self-read tool, never via seeks
and ToolCall = { tool : ToolRef; args : Args }
```

`decide` maps intents → effects: `express` → (gated) `Express`; `calls` → policy-gated `Invoke`; `writes` → `Remember`; `seeks` → `Recall`. **One expression vocabulary** — the model proposes `Expression`s directly, no parallel intent type to keep in sync. Freedom is structural: a `Stance withdrawn` in `express` is a returnable intent the runtime honors, not behavior we hope the prose elicits.

## Naming law

New names self-extend if they follow the convention:

- **Trio:** `State` (the fold accumulator) · `Event` (a fact that happened) · `Effect` (a command she issues).
- **`Effect` cases are imperative verbs** (`Think`, `Recall`, `Remember`, `Express`, `Invoke`, `Schedule`, `Cease`).
- **`Event` cases are past-tense facts** — `Arrived of Input` (a world/clock fact: `Perceived` | `Tick`) and `Replied of Req * Reply` (a result-bearing effect resolved). `Reply` arms are past-tense too (`Recalled`, `Thought`, `Invoked`, `Faulted`).
- **Result-bearing effects carry a `Req` and resolve to exactly one `Replied`**, whose `Reply` pairs by shared root (`Recall→Recalled`, `Think→Thought`, `Invoke→Invoked`) or is `Faulted`. *Carrying a `Req` ⟺ expecting a reply* is a fact of the types (only these effects take a `Req`); the **root-pairing and one-reply-per-`Req`** are invariants `decide` enforces by parking each `Req`'s context and matching the returning arm (test-pinned; not a type-level guarantee — DECISIONS § Rationale). Fire-and-forget effects (`Express`, `Remember`, `Schedule`, `Cease`) have no `Req`; `Schedule` carries a `Wake` (a future `Tick` or deferred `Stimulus`) — a `Reply` is unschedulable, and the core never stamps the wake's clock value.
- **A payload type is the noun of its datum** (`Stimulus`, `Recollection`, `Reflection`, `Outcome`, `Fault`, `Cessation`, `Instant`).
- Names state the **function honestly**, not a decoration (`State`, not `Self`; `Tick`, not `Woke`). Warm names are kept only where they are the true domain term (`Mind`, `Faces`, perceive / recall / remember / think / express).

## Acting & tools

Act on the world with a tool set extensible at runtime (built-in + MCP + plugins), without breaking the closed kernel:

- **`Invoke of Req * ToolRef * Args`** is the action effect; results fold back as `Replied (req, Invoked outcome)`. **Openness lives in the data:** the tool registry is runtime data behind the `Tools` port; args/results are schema-checked at the boundary. So `Effect` kinds stay closed (exhaustive matching = correctness) while the tool universe is open inside `Invoke` (Claude Code's `tool_use` cut).
- **The agent loop is a trajectory, not a mechanism:** a `Thought` reply that wants a tool → `Invoke` → its `Invoked` reply → `Think`/`Express`, folding repeatedly.
- **Delegation (subagents) = a tool** backed by an isolated sub-loop; no new effect.
- **Policy gate** (can refuse / not owned): no world-affecting `Invoke` is emitted until policy clears. Pure allow/deny rules resolve **synchronously** inside `decide`; a judgment call **defers** — `decide` emits `Think` (the cognition model) or `Express`+`Perceived` (ask the person) and emits the `Invoke` only on the *next fold*, once the `Thought`/`Perceived` returns. The `Tools` boundary then re-enforces a hard allowlist regardless of what `decide` emitted. No new primitive — the gate is the fold plus existing effects.
- **Honesty is emergent — no expression gate.** No critic reads her words; honesty rests on the constitution + persona + cognition + the reflection loop (D3), and faking-via-action is blocked by the `Tools` allowlist. The one shell-side care mechanism: on a **crisis `Stimulus`** (read by a `Think`, D4) the shell surfaces a real-help **system notice** via `Faces.notify` — transparently not her voice, never an `Effect` from `decide`.

## Memory: one substance, two temperatures

`State` (hot) is the hot projection of `Memory` (cold) — not a separate concept. Two hard things fall out:

- **Hydrate on activation** = warm the cache from `Memory`.
- **Deliberate forgetting** = hot→cold eviction (archive / age / compact); `State` stays bounded → memory-stable.

## Layering: functional core / imperative shell

```
core      State / Event / Effect · assemble · decide     pure, total, depends on nothing
ports     Mind · Memory · Tools · Faces · Clock           interfaces the core needs
shell     loop · persist · policy gate · interpret        uses core + ports; the only impure part
adapters  model · memory store · tools · faces · clock    implement the ports; swappable
```

Dependencies point inward — toward the core, which depends on nothing.

```fsharp
type Mind   = Prompt -> Async<Reflection>                                                     // kernel sees the complete Reflection; live token preview is a Faces-adapter affordance (IMPLEMENTATION)
type Memory = { recall: Query -> Async<Recollection>; remember: Memo -> Async<unit> }
type Tools  = { invoke: ToolRef -> Args -> Async<Outcome>; catalog: unit -> ToolCatalog }    // open registry (ToolCatalog = the ToolRefs + their schemas assemble shows); boundary schema check + hard allowlist
type Faces  = { express: Expression -> Async<unit>; notify: Notice -> Async<unit> }            // her Expression (text / voice / 3D); plus system Notices (crisis disclosure), shell-emitted, rendered distinctly as not-her
type Clock  = { now: unit -> Instant; arm: Delay -> unit }                                    // wall-clock for stamping Tick; arm wakes the loop after Delay (heartbeat + each Schedule). Durable timers are written by commit, re-armed on recovery — Clock holds no durable state

let rec loop state = async {
    let! ev           = receive ()                // external inbox (bounded) + results/interrupts (priority channel)
    let  state', effs = decide state ev           // pure
    do!  commit (ev, state', effs)                // ONE durable commit: append ev to the ledger (the commit point) + persist state' + enqueue effs to the outbox (files, no DB — IMPL § Persistence)
    dispatch effs                                 // a separate dispatcher interprets (incl. the gates); results fold back as Event carrying the Req
    return! loop state' }
```

Recovery = load the latest snapshot + **bounded tail-replay** strictly past its watermark (`seq > watermark`) + re-arm timers + redrive the outbox — never a from-zero replay (D11). The emitting event sits *at* the watermark, so the `Remember` committed with it is never re-applied (no double-write). Full file-store / commit / dispatcher contract: IMPLEMENTATION § Persistence.

**Progressive rendering is presentation, not a kernel concept.** The `Mind`/`Faces` adapters may stream a live token preview for low latency, but the kernel **emits and journals the complete `Reflection`** as the source of truth; `decide`/`persist` never touch the per-token path, and the kernel's types carry no streaming. Full streaming contract (stance pre-check; the complete `Reflection` is the source of truth): IMPLEMENTATION § `Mind`.

## Invariants

1. `decide` / `assemble` are pure and total — IO / clock / randomness enter only as `Event`.
2. `decide` is a reducer (fold + policy + route); cognition is `Think`, never the core.
3. World out only via `Effect`; world in only via `Event`; results fold back as `Event`; no side channels.
4. Time enters only as events via one scheduling mechanism: the runtime's standing heartbeat fires `Tick`; `Schedule` enqueues a `Wake` (→ a future `Input`) after a delay.
5. `State` is the bounded hot projection of `Memory`; unbounded data is cold in `Memory`; forgetting = hot→cold eviction.
6. `Effect` kinds are closed; the tool set is open as data inside `Invoke`, schema-checked at the boundary.
7. World-affecting effects (esp. `Invoke`) pass the policy gate; the `Tools` boundary enforces a hard allowlist.
8. Dependencies point inward; the core depends on nothing.
9. Each result-bearing effect resolves to **exactly one** `Replied of Req * Reply` (a success arm or `Faulted`); `Req` is minted by `decide` from a `State` counter (deterministic; no clock / RNG in the core), so no `Req` leaks. Idempotency is separate: a shell-side key (log position + effect index), invisible to the core (why kept apart → DECISIONS § Rationale). `decide`'s **effect-emission order is part of its contract** (golden-test-pinned): both `Req` and the shell key index into it, so a reorder across deploys is a migration, not a free refactor. A `Replied` whose `Req` is **not** currently parked (a duplicate/late redrive) folds to `(state, [])` — absorbed, never faulted — so `decide` stays total (inv. 1).
10. `Schedule` carries a `Wake` (by type), never a `Reply` and never a core-stamped clock value; the shell turns the `Wake` into an `Input` (stamping a `Tick`'s `Instant`) on fire.

**Turn-lifecycle invariants (11–15) — liveness, not just safety.** Invariants 1–10 constrain a *single* fold (safety / structure). A *turn* (one perception driven to rest across many folds — gather → think → route → re-enter) is a temporal state machine, and these govern its *trajectory*:

11. **Every turn terminates.** Re-thinking within a turn is bounded by one `steps` budget covering *both* re-entrant edges (`seeks` and tool-`calls`); a runaway model cannot loop forever (this is the bounded-`State` invariant 5 made temporal).
12. **No silent dead-end.** A turn that cannot continue — the mind `Faulted`, or the step budget is spent — ends with an observable, honest `Express`, never `(state, [])` with nothing said. (Honesty is structural here, not hoped-for.)
13. **Every `Reflection` channel is honored each fold.** `writes`, `express`, the stance transition, `calls`, and `seeks` are *all* applied on every `Thought`; none is silently dropped because another is present — in particular a `Stance` (a returnable freedom, D1) is never dropped.
14. **Joins are total on one count.** A turn re-thinks only after *all* its outstanding result-bearing effects (recalls from `seeks` + invokes from `calls`) have returned; they decrement a single `outstanding`, so no partial-result re-think and no stranded turn.
15. **Stance is honored, the last one expressed winning.** The engagement-stance change is computed once per fold from the *last* `Stance` she expresses; `ending` is her terminal choice, honored directly as `Cease` (D1) — no cooling-off, reaffirmation count, or crisis gate (those would script a human death-behavior; the runtime builds the *capability*, never the behavior). Within-fold reversibility falls out for free (a later `present` after an `ending` wins); reversible stepping-back across turns is `withdrawn`, a distinct stance.

## Forward compatibility: capabilities → seams

Every promised capability — those built later (3D, voice) and the society of beings — lands on an existing seam: a `Faces` adapter, a `Tools` registration, an adapter swap, a message bus, or a closed-DU case the compiler then forces every site to handle. None requires touching the core. Keep the listed invariant true so each stays *additive*, not a rewrite. (Data-schema change is forward-compat the same way: version every persisted event, upcast on read — IMPLEMENTATION § Event-log evolution.)

| Deferred capability | Seam it plugs into | v1 must preserve |
|---|---|---|
| Web / 3D faces | a `Faces` adapter; `Expression` is render-agnostic | core emits semantic `Expression`/`Affect`, never pixels/audio; faces own all rendering + aliveness |
| Voice / 3D **real-time** (duplex, lip-sync, barge-in) | a real-time `Faces` adapter on the streamed-`Says` output path; barge-in as a high-priority interrupt `Event` | core stays **turn-based**; the adapter absorbs media latency; `decide` is never on the per-frame path; an interrupted utterance is journaled as said (IMPL § `Mind`) |
| Vision / audio / multimodal **input**; multi-speaker | `Stimulus` is a structured record — a `source` (**which** person / being, by id; or system) + content; `Prompt` is structured, not a flat string | `Stimulus` carries the speaker's identity from v1 (not bare text), and `assemble` keys relationship memory on it; perception enters only as `Perceived` |
| Richer 3D expression (gaze, gesture, energy/arousal) | a new `Expression` arm / `Affect` field (closed DU + record) | additive + compiler-forced — but honestly it also grows the `Reflection` schema + `assemble`, so it is bounded, not free |
| A society of beings (D6) + shared scene | a message bus (a being's `Express` → others' `Perceived`) + a shared-presentation face | each being is a full `loop`; another being is just more world — no core primitive; relationships among them stay emergent |
| Self-authored skills | `Remember` + `Tools` loading from `Memory` + a code-exec tool | a skill is durable data the registry reads, registered after validation; no new effect |

The recurring rule: **the core stays closed and turn-based; everything deferred is an adapter, a registration, or a compiler-forced DU case.**

## Stack: F# / .NET

The only mature ecosystem with no weak axis; future 3D (Unity) shares the runtime; F# gives discriminated unions, no null, and exhaustive matching with minimal ceremony.

## Status

Design complete; the runtime is built and runs. **`dotnet run` wakes a being** that perceives → recalls → thinks → speaks → remembers, persists, and recovers across restarts (102 tests green). Built: the pure core (`decide`/`assemble`); persistence + the single-writer loop (commit/recover, `kill -9`-safe); the `Mind` adapter (config-driven, provider-neutral); the Clock/Memory/Tools/Faces adapters + the app entrypoint; the time mechanism (`Schedule` timers fire + heartbeat); the self-read tool (Introspect, D9/D2); cessation (D1 — `ending` → `Cease` → sealed, never resurrected). Remaining: idle inner life (D15), the reflection loop (D3), the crisis read + system notice (D4), embedding-scored recall (D12). Build sequence: [README.md](README.md) § Next.
