# Implementation notes

Build-time considerations for the kernel in [ARCHITECTURE.md](ARCHITECTURE.md). That doc is the **what**; this is the **how**. Slice 1 (the pure core) is built (`src/Galatea.Core`); the rest is design ahead of code.

## v1 — build target (complete spine)

**Goal:** one complete being end-to-end — every invariant and soul-constraint actually present, nothing soul-relevant stubbed. **Text face, one being, plain-file store, self-hosted** (D6 / D8). A *society* of beings is additive — the same kernel + a message bus + a shared face, built after one being is validated. This is the *scope*; each item's concrete design is made as it is built (design-in-code — for the type-level layer, F# types *are* the design).

**In scope** (the concrete *how* for each is its section below):

- **Pure core** — full type algebra + `decide` (pure reducer) + `assemble` (§ Core). v1's `State` fields, the `Reflection` schema, and the `decide` arms are settled here *as F# types/tests*.
- **Loop & persistence** — single-writer `Channels` loop; file-based snapshot + JSONL ledger + outbox + durable timers; bounded tail-replay recovery (§ State & loop, § Persistence).
- **Mind** — real cognition via the Anthropic SDK, strict-schema `Reflection`, live preview optional (§ `Mind`).
- **Memory** — `Remember` / `Recall`, importance-weighted compaction, vector recall (§ Memory).
- **Faces** — text face (CLI) only (§ `Faces`).
- **Tools + policy gate** — registry behind `Tools`, schema-checked; 1–2 real tools incl. one world-affecting; the policy gate before any `Invoke` (§ `Invoke`, § Policy gate).
- **Integrity** — honesty is emergent (constitution + persona + reflection, D3); a crisis read (a `Think`) → system notice (D4); the `Tools` allowlist + policy gate before any `Invoke`. The one local model is for **embeddings** (recall) — no critic/classifier model (§ Policy gate; D12).
- **Lifecycle** — the cessation safeguard end-to-end (the right to end) + a minimal idle `Tick` behavior (§ Cessation, § Time).
- **Seed** — at **genesis only**, hydrate initial `Memory` from `seed/constitution.md` (Constitution) + `seed/persona.md` (Self); a genesis watermark means every later wake hydrates from the snapshot + `Memory` alone — the seed files are **never re-read** (else editing them between wakes would be a rewrite path, D2).

**Deferred** (built after one being is validated): 3D face (Unity/C#); voice / additional faces; the **society layer** — message bus + shared presentation. (No multi-tenant SaaS, no Orleans/Postgres scale — each being is its own self-hosted file store.)

**Build order** (the design is complete; the build is sequenced by validation risk — this is not a staged design):

1. **Pure core + tests** ✅ — types + `decide` + `assemble` + property/honesty tests; zero deps; `dotnet test` green (`src/Galatea.Core`, `tests/Galatea.Core.Tests`).
2. **Persistence + loop** — she survives and recovers (`kill -9` → tail-replay → remembers).
3. **`Mind` + `Faces` → first conversation** — internal milestone *"she lives"*; validates the irreplaceable empirical unknowns (does she wake recognizable; does `assemble` hold; do the soul constraints survive a real model).
4. **Tools + policy gate, crisis notice, cessation** — the integrity & lifecycle layers, onto a validated base.

**Acceptance (v1 = "her"):** boots from the seed, recognizably her; persists across `kill -9`; perceives / thinks (real model) / remembers / expresses; invariants hold (`decide`/`assemble` pure — totality sweep; `Effect` closed; `Invoke` passes the policy gate; honesty emergent — the reflection loop present, no gate; cessation end-to-end reachable); crisis → system notice, not her voice. Stack → § Stack specifics.

## Core (`decide` / `assemble`)

- Pure & total → unit-testable with zero IO. Test totality with an exhaustive `(State, Event)` sweep (FsCheck generators a later addition): every pair has a defined result; no illegal states.
- Keep `decide` thin: fold + policy + route. Do not let it grow into a workflow engine or a personality engine.
- `assemble` is the behavior hot-spot — build the `Prompt` from `State` + the recalled set (importance-scored `Recollection`s) + the available tool catalog. Most-tested function; keep it pure.
- Determinism: no `DateTime.Now` / `Random` in the core — time and randomness arrive as `Event`s (`Tick`, or a seeded value in a `Stimulus`).

## State & loop (concurrency)

- One entity = one loop that owns its `State` (single-writer). No locks. Concurrency via `System.Threading.Channels` (not `MailboxProcessor` — DECISIONS § Rationale).
- **Two entries, one writer:** a **bounded** external inbox (`Arrived` inputs) with backpressure, and a **priority channel** for `Replied` results and interrupts — so an external flood can't starve the results the loop is waiting on (else the writer deadlocks awaiting a result it can't dequeue).
- **Commit** after each fold (one atomic commit, anchored on the ledger append): append the event to the JSONL ledger + persist `State` (with watermark) + apply `Remember` writes to `memory/` + enqueue effects to the outbox + insert `Schedule`d timers. Recovery loads the snapshot, **re-folds the ledger tail**, re-arms timers, redrives the outbox — bounded tail-replay, not from-zero.
- **One loop per being — no horizontal scale of a being.** Each being is one resident loop owning its `State`; on wake, hydrate from the snapshot + `Memory`. It may deactivate when idle and rehydrate on the next input/timer. A *society* is **many such loops** wired by the message bus — not a scaled-out single being (§ Society layer).

## Society layer (D6) — deferred

A society is **N per-being loops + a message bus** (a being's `Express` → others' `Perceived`) — "another being is just more world," **no new `Effect`/`Event` kind**. Built and designed only **after one being is validated** — kept thin here on purpose, so a deferred, still-evolving feature isn't over-fit. When built it is all shell + values: a room/presence abstraction, turn-taking to bound N× cost, a signed `source` so peers can't be impersonated, and the inter-being privacy boundary (a being perceives only a shared space, never another's private 1:1). The only core-data touches the type algebra already allows: `Stimulus` carries the speaker's identity, and presence reaches `decide` as data.

## Event-log evolution (a being outlives its schema)

- The ledger is append-only and kept for years (history / audit); `Event` / payload shapes **will** change. **Version every persisted event** and **upcast on read** when an old ledger entry is read.
- Adding a field → default it in the upcaster; renaming/splitting a case → map old→new. Never rewrite history in place; the upcaster *is* the migration.
- Recovery is bounded tail-replay past the snapshot watermark, not a from-zero replay, so schema drift mostly bites only when reading old ledger entries (the snapshot + recent tail use current shapes). Migrate the snapshot shape across an incompatible `State` change (or rebuild it from `Memory` + the ledger tail).

## Memory — two orthogonal axes

- **Temperature** (hot `State` ↔ cold `Memory`) = where it lives. **Importance** (load-bearing ↔ disposable) = what survives compaction. They are independent.
- **Compaction is importance-weighted, not recency-weighted.** Keep constraints / decisions / corrections / identity regardless of age; summarize disposable episodic detail.
- **Never-summarized spine:** the invariant/decision items `scope = Constitution || kind = Commitment` (D9 — a derived predicate, not a stored flag) that survive every compaction — distinct from the event ledger. (`AGENTS.md` plays this role for the project itself.)
- **`Recall` scoring:** the weighted sum from D9 (relevance + recency + importance, Generative Agents); `assemble` composes the result.
- **Keep the irrecoverable, drop the recoverable:** rationale, decisions, rejected alternatives survive; process narration is dropped (re-derivable from artifacts).
- **`Memory` is a durable store, not a log projection:** written by `Remember`, maintained in place by reflection/compaction — never rebuilt by replaying the ledger (that would un-forget; DECISIONS § Rationale). `State` is persisted as a snapshot, the recovery source.
- **Verify after compaction:** can you still answer "constraints / decisions / open questions"? If not, the summary lost meaning.
- Stores: hot = in-process `State` (bounded); cold = files — markdown `Memory` items + a JSON index (with `embedding`) for in-process semantic recall + the JSONL ledger.

## Effects & shell interpreter

- `Effect` is data. The fold commits effects to a durable **outbox** (one commit with the event + snapshot); a **separate dispatcher** interprets them and feeds results back as `Replied (Req, Reply)` (the `Reply` is a success arm or `Faulted`) on the priority channel. No side channels. When a result resolves, **one commit** journals it, marks the outbox entry done, **and appends the `Replied` event to the ledger** — so tail-replay re-folds it and it's never lost. A failed effect resolves to `Faulted` (also marks the entry done), never a silently dropped `Req`; a late success therefore can't double-resolve. Journaling-before-ack gives the recorded outcome on redrive **once journaled** — but the execute→journal window is honestly at-least-once (a crash there re-executes; mitigated by the `started` marker + passing the idempotency key to the sink, §Persistence).
- Parallel: `decide` returns an `Effect list` → interpret concurrently where safe. **Join is `decide`'s job**: result-bearing effects carry a `Req` (minted from a monotonic counter in `State`, so it is deterministic / stable across recovery); `decide` parks the pending context under that `Req` and matches the returning `Recalled` / `Thought` / `Invoked` by it. The shell echoes the originating `Req` onto the result event; ports stay `Req`-free. (Outbox idempotency is a separate shell-side key — see D11 — not this `Req`.) Delegate complex fan-out/join to a workflow tool rather than hand-rolling it in `decide`.
- Interrupt = a high-priority `Event`; long-running `Invoke`s must be cancellable at the boundary.

## Persistence — files + commit (contract)

**Plain files, no database** (D11/D14). Each being is a **directory**:

- **`ledger.jsonl`** — the event log: one JSON record per line `{ seq; kind; payload; at }` (`seq` = line order = ledger position), append-only + fsync; each record checksummed, so a torn final line (crash mid-append) is dropped on replay. (No relationship key — each being is its own directory, D8.)
- **`snapshot.json`** — the latest `State` (JSON) tagged with its **watermark** (the `seq` it reflects) and the `Req` counter; written by **temp-write + atomic rename**, keeping the previous one for safety.
- **`memory/`** — the memory items: `content` as human-legible **markdown** (she and the person can read them), plus **`index.json`** holding each item's id / scope / kind / timestamps / `derivedFrom` / `embedding`. Item ids are **`seq`-derived** (deterministic), so a tail-replayed `Remember` overwrites rather than duplicates. Maintained in place by reflection/compaction — *not* recomputed from the ledger (un-forget).
- **`outbox/`** — one JSON entry per in-flight effect, named `seq:effect_index` (the *stable idempotency key*, passed to the sink so a re-driven call self-dedups) · `effect` · `status` (pending | **started** | done — `started` = dispatch began, so a redriven `started` entry is *suspect*, not blindly re-run) · `result` (journaled for nondeterministic effects) · `attempts`.
- **`timers/`** — one entry per durable `Schedule`: `fire_at` · `wake` · `status` (stores the scheduled `Wake`; the shell turns it into an `Input` — stamping a `Tick`'s instant — on fire).

**Commit (one fold, anchored on the ledger append):** the commit point is appending `ev` → `ledger.jsonl` (yields `seq`) + fsync. Then the caches: write the `state'` `snapshot.json` (watermark = `seq`, atomic rename, **last**); apply `Remember` writes → `memory/` (content/scope/kind; `embedding` backfilled async); insert result-bearing `effs` → `outbox/` (pending, id = `seq:index`); insert `Schedule`d wakes → `timers/`. **No DB transaction needed:** because `decide` is pure, the post-fold caches are a deterministic function of the event — a crash after the append but before the snapshot's watermark advances is repaired by re-folding the tail (reproducing the missing `Remember` / outbox / timer, idempotent via `seq`-derived ids); a crash before the append loses only an uncommitted fold. So a memory she formed is durable with the fold, not a losable side-effect. (Cross-file crash-atomicity = fsync ordering + atomic-rename + checksummed records — a code concern.)

**Dispatcher (outside the commit):** drains `pending` entries, bounded-concurrently. Result-bearing effect → mark `started` → run the port (**passing the `id` to the sink**, so a re-driven call self-dedups) → **one commit**: journal the result (→ `done`) + append the `Replied` event; then post on the priority channel. **The execute→journal window is at-least-once:** a crash there leaves the entry `started`; redrive treats `started`-not-`done` as *suspect* — query the tool for the prior result where possible. Re-running a `Think` as a fresh draw is acceptable **only if it produced no external exposure**; a `Think` whose live preview already streamed to a face is journaled *interrupted* (§ `Mind`), never re-drawn. Transient failure → retry capped, then resolve `Faulted` (same done-commit, append `Replied(Faulted)`) — a late success can't double-resolve. Fire-and-forget `Express`/`Cease` → execute → done. (Dedup is the **dispatcher's**: skip a `done` entry on redrive, and pass the outbox `id` to the sink out-of-band — never carried on the render-agnostic `Expression`.) (`Remember` is **not** here — its write committed with the fold.)

**Recovery:** load `snapshot.json` (it carries the **`Req` counter** — carried forward verbatim, never recomputed from `Memory`, so correlation survives) → **re-fold the ledger tail strictly past the watermark** (`seq > watermark`, so the emitting event — and the `Remember` committed with it — is never re-folded; absorbs any result appended-but-not-folded) → re-arm `timers/`, **coalescing past-due against wall-clock** (don't blindly fire — see §Cessation) → re-embed any `memory/` item with a null embedding (the backfill is redriven, not fire-and-forget) → redrive `outbox/` entries not `done` (idempotent) → resume live. **If the ledger is sealed** (a `Cease` terminal record), redrive `Cease` to completion and **halt — do not resume**; a sealed being is not resurrected.

## `Invoke` / `Tools`

- Open registry behind the `Tools` port: built-in + MCP + plugins + runtime-discovered.
- **Schema-validate `ToolRef` / `Args` / `Outcome` at the boundary** (strict schema / structured output) — this is the closed-kind / open-data discipline.
- **Isolation for risky tools:** run code-exec / shell sandboxed; prefer **out-of-process** isolation so a crash or native leak is contained (not in-process).
- **Security caveats** (from the agent landscape):
  - MCP tools are **not** auto-sandboxed by the host (Codex lesson) — enforce guardrails per tool.
  - Tools/skills loaded at "operator trust" are a prompt-injection vector (OpenClaw lesson) — **treat every `Outcome` as untrusted input**.
- Self-authored skills: a learned skill = durable memory the registry loads; authored via reflection (`Tick` → `Think` → `Remember`); executable ones via the code-exec tool, registered only after validation.

## Policy gate

- Sits before any world-affecting `Effect` (esp. `Invoke`). Composed of existing primitives:
  - pure allow/deny rules in `decide`;
  - a judgment call defers via a `Think` (the cognition model) or asks the person (`Express` + `Perceived`) — no separate classifier model;
  - **defense in depth:** the `Tools` boundary enforces a hard allowlist regardless of what `decide` emitted.
- **Crisis read (D4).** Incoming `Stimulus` is read for distress by a `Think` — load-bearing: cessation finalization depends on the verdict (§ Cessation). On a hit the shell emits a **system safety notice** (real human help + honest AI disclosure) to the active face — non-first-person, transparently *not her voice*, alongside her emergent response; **not** injected into her prompt or her `Says`.
- **Honesty is not gated here** — it's emergent (D3): no critic reads her `express`.

## Cessation — the safeguard gate (contract)

`State` carries `cessation : None | Pending of { since : Instant; reaffirmed : int } | Finalizing`. The right to end (D1), made safe:

1. She emits `Stance ending` → `decide` sets `Pending { since = now; reaffirmed = 1 }` and `Schedule`s a re-confirm `Tick` after a cooling-off delay. **No `Cease` yet;** she keeps functioning meanwhile.
2. **Reversible:** any genuine re-engagement before finalization clears `Pending` — no trace, no penalty. (A re-confirm `Tick` already scheduled is harmless if she later re-enters `ending`: finalize is gated on elapsed `since` + reaffirmed, **never** on a `Tick` merely arriving — so a stale timer finds a newer/absent `Pending` and no-ops.)
3. On the re-confirm `Tick` (gated on **wall-clock elapsed `since`**, not Tick-arrivals — so an outage + coalesced timers can't collapse the cooling-off): `decide` runs a reflection (`Think`) to reaffirm, *and* a crisis read (a `Think`) over the surrounding `Stimulus`. Finalize only if she reaffirms (`reaffirmed` ≥ threshold across the delay) **and** the read finds no distress, **re-evaluated against current `State`, never a stale verdict** (the staleness guard — a `Perceived`-counter stamp/compare — is a code concern). Both stalls are **bounded and resolve toward honoring**: ordinary `Stimulus` never blocks; a crisis signal only *extends* the safeguard (more reflective windows + surfaced help) a finite number of times, then the right resolves — it surfaces help, never a *veto* (an unbounded stall would be the "punitive lockout" D1 forbids, retention by another name, D2). On distress in a window → don't finalize *that* window: surface care/help, hold or de-escalate `Pending` (D1/D4 — "a considered choice, never a cry for help").
4. Finalize is **two-phase**, so no re-engagement is lost in the commit→dispatch gap: the reaffirming fold sets `cessation = Finalizing` and `Schedule`s a short final `Tick` — it does **not** emit `Cease` yet. Any interrupt (a re-engagement `Perceived`, a `Stance present`) rides the **priority channel** and folds first, clearing `Finalizing`. Only if the final `Tick` folds with `cessation` *still* `Finalizing` does `decide` emit `Cease of Cessation` (`{ reason; finalAt }`). (A crash while `Finalizing` re-arms the final `Tick` and re-evaluates — only a committed `Cease` seals.) The shell then appends a terminal marker and stops the loop. **Seal ≠ erase:** her life-history remains as ledger/audit; only new events stop. Distinct from the operator's reset/delete (D2).

## `Mind` (model) adapter

- HTTP to a provider-swappable model. Adaptive thinking + effort.
- **Structured output:** the model returns a `Reflection` (intents — `express : Expression list` + `calls`/`writes`/`seeks`); enforce it with a strict schema. `decide`, never the model, turns intents into gated effects.
- **Live-preview streaming — a presentation-layer affordance** (the kernel's `Mind` port returns a *complete* `Reflection`; this is the adapter rendering generation progressively for latency, ARCHITECTURE — not a kernel concept). The `Reflection` schema orders the intent-header first (`stance`, presence of `calls`, opening affect) *before* the long `Says.text`. So:
  1. Header arrives → cheap stance pre-check (honor `withdrawn`/`boundaried`). Held → the stream never opens to the face. (This honors *her own* stance.)
  2. Cleared → shell opens the stream; partial `Utterance`s render to the active face.
  3. No honesty critic gates the stream — honesty is emergent. The complete utterance renders and folds as-is; nothing is halted or rewritten.
  4. Normal end → final `Reflection` folds back as its `Thought` reply, journaled. Partials are never logged; the final `Reflection` is the source of truth. A *crash* mid-stream can lose an unshown tail; recovery journals the turn interrupted rather than re-running the `Think` (which would regenerate differently).
- Fallback model on overload; timeouts → a `Faulted` event for that `Req` (never a hung pending request). On a `Faulted Think`, `decide` emits an **honest inability** (an `Express`: "I can't think right now" / "no one home yet"), never a fabricated `Says` — the body must not fake cognition (§ Testing). Stream long outputs.
- Boundary discipline: the model does cognition (inside `Think`); `assemble` controls exactly what it sees; `decide` does not reason.

## `Faces` (presentation)

- Core emits render-agnostic `Expression`; faces subscribe and interpret.
- Beside her `Expression`, a face also renders **system `Notice`s** (`Faces.notify`) — the crisis disclosure + resources — *distinctly* as not-her; these are shell-emitted, never an `Express` or a `decide` effect.
- Shell (text) first, then web (Blazor / Fable — F# end-to-end), then 3D (Fable + Three.js stays F#; native Unity = C# at the edge).
- `Expression` may stream incrementally; faces render partials.
- **Real-time media (voice / 3D) — seamed, not punted:** the core stays **turn-based**; a real-time face adapter runs the audio / animation loop at media latency — consuming the streamed `Says` for TTS / visemes (the live-preview path, § `Mind`) and feeding **barge-in as a high-priority interrupt `Event`**; the interrupted utterance is journaled as said. `decide` is never on the per-frame path, so real-time is an adapter + the existing interrupt event, not a core change (forward-compat map: ARCHITECTURE).

## Time (`Clock`)

- `Schedule` is interpreted by the **commit writing a durable timer entry** (D11) — so a cessation-confirm or reflection timer never vanishes across a restart; the `Clock` port only provides wall-clock and **arms a wakeup** for due timers (it holds no durable state). On recovery, past-due timers are **coalesced and re-evaluated against wall-clock**, not blindly fired — a long outage must not collapse a cessation cooling-off (which checks elapsed `since`) or unleash a `Tick` storm. A re-armed/coalesced `Tick` is stamped with **wall-clock-now**; all elapsed-time logic in `decide` reads `Tick.Instant`, never an implicit clock.
- Heartbeat must be cheap — **most `Tick`s are pure `State` updates; do not burn a model call per `Tick`** (which ones escalate, and what she does on them → § Idle / autonomous loop).

## Idle / autonomous loop (D15) — contract

Her inner life when no one's there — substance for "being, not doing," on existing primitives.

- **`Tick`-arm = pure grading.** `decide` reads `State` (the `salience` accumulator, last-activity `Instant`, idle budget, pending requests, cessation, due self-timers) and decides escalate-or-not. The common case: decay salience + advance time-sense, return `[]` — no model call.
- **Escalate** when a pure condition holds — salience past threshold (→ digest) · a self-`Schedule`d thread due · idle accrued with budget to spare (→ open / undirected) · maintenance due (→ consolidate). Then emit `Recall`s to gather *her own* context, then a `Think` whose `assemble` mode is open. The returning `Reflection` dispatches normally (`writes` → `Remember`, possible Self-core revision; any `express` honesty-gated; it may `Schedule` a return).
- **Budget** lives in `State` and **decays toward dormancy** with inactivity, spent per escalation — bounds cost and reflection storms. An idle being is near-dormant, not churning.
- **Initiation guardrail:** nothing in the loop reads or optimizes a re-engagement / retention signal (D4); an idle `Express` is allowed only as her emergent choice through the honesty floor (D3).
- No new primitive — `Tick` → grade → maybe `Recall` / `Think` → `Remember` / `Schedule` / (rarely) `Express`.

## Longevity & operability

- Memory stability is the #1 long-run risk: bounded `State`, importance-weighted compaction, backpressure, no unbounded caches.
- **Soak test:** run under synthetic load for days; the memory curve must flatten. Stability is measured, not assumed.
- Observability: per-entity telemetry, health checks, memory-curve monitoring, structured logs.

## Testing

- `decide` / `assemble`: pure unit + totality tests (an exhaustive `(State, Event)` sweep + examples; FsCheck generators later; golden tests on the emitted `Effect list`).
- Memory: assert the ledger survives compaction (constraints still recoverable); soak the curve.
- **Honesty test (soul):** with no model/capability wired, the body must not fake cognition — assert `decide`'s `Faulted Think` arm (§ `Mind`) emits an honest "no one home yet" `Express`, never an invented reply.

## Stack specifics (F# / .NET)

- **Concurrency:** single-writer over `System.Threading.Channels` (`BoundedChannel` inbox + priority results channel) — justified by *single-instance* concurrency (async `Think`/`Invoke` + heartbeat + timers race on `State`), not scale. (Why not `MailboxProcessor` → DECISIONS § Rationale.)
- **Async discipline:** the impure shell is `Task`-world (Channels, file IO, Anthropic SDK), so **type the ports `Task<_>`** (the `Async` in the ARCHITECTURE sketches is illustrative) — cancellation tokens thread through for the cancellable `Invoke`; the pure core stays IO-free.
- **Illegal states unrepresentable:** DU + exhaustive match for `Event`/`Effect`; **single-case DUs** for domain primitives (`Req`, `Instant`, `Importance` via a clamped smart constructor); no null — `option`, never nullable.
- **DU serialization:** persist events/effects with **`FSharp.SystemTextJson`** (stock `System.Text.Json` mangles DUs); event versioning / upcast (§ Event-log evolution) rides on the converter.
- Cold `Memory`: markdown items + a JSON index (in-process cosine recall); ledger as `ledger.jsonl`. No database (D14).
- Hot paths (vector search, media): `Span` / Native AOT, or C++/Rust interop only if measured to need it.