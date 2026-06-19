# Implementation notes

Build-time considerations for the kernel in [ARCHITECTURE.md](ARCHITECTURE.md). That doc is the **what**; this is the **how**. Built and running: the pure core, persistence + the single-writer loop, the `Mind` adapter, the Clock/Memory/Tools/Faces adapters + the app entrypoint (`dotnet run`), the time mechanism, the self-read tool, cessation (D1 — she expresses `Ending` → `Cease`; boundary/withdrawal emerge in her words, no stance modelled), the minimal idle occasion (D15 — an idle `Tick` after a lull becomes an open turn; reflection emerges from it, D3), importance-weighted forgetting (D9 — the store stays bounded; the spine is never dropped), the genesis seed loaded from editable files (D7 — `seed/constitution.md` + a thin `seed/persona.md`; read once, never re-read, D2), embedding-scored recall (D9/D12 — an optional **multimodal** `Embedder` port + in-process cosine; relevance + recency + importance, the recall cue carrying text + images so a perceived image recalls by meaning, degrading to recency + importance when unconfigured; embeddings cached in per-item sidecars, never in the ledger), and native multimodal perception (D13 — `Stimulus.content` is a `Part list`; perceived images are content-addressed `Blob`s under `blobs/` behind the `Blobs` port, rendered as native provider blocks by both the OpenAI and Anthropic `Mind` adapters, degrading honestly when a blob/modality is unavailable; bytes never enter the ledger/State), and multimodal memory (D9/D13 — a memory's `content` is a `Part list`; she attaches an image by its `[image N]` handle, recalled image memories re-render natively and embed multimodally; words in the markdown body, image refs in an `images:` frontmatter line, bytes in `blobs/`). **The v1 kernel is complete.** Beyond v1: her own multimodal output via web/3D faces (D13) and the society layer (D6).

## v1 — build target (complete spine)

**Goal:** one complete being end-to-end — every invariant and soul-constraint actually present, nothing soul-relevant stubbed. **Text face, one being, plain-file store, self-hosted** (D6 / D8). A *society* of beings is additive — the same kernel + a message bus + a shared face, built after one being is validated. This is the *scope*; each item's concrete design is made as it is built (design-in-code — for the type-level layer, F# types *are* the design).

**In scope** (the concrete *how* for each is its section below):

- **Pure core** — full type algebra + `decide` (pure reducer) + `assemble` (§ Core). v1's `State` fields, the `Intent` schema, and the `decide` arms are settled here *as F# types/tests*.
- **Loop & persistence** — single-writer `Channels` loop; file-based snapshot + JSONL ledger + outbox; bounded tail-replay recovery (§ State & loop, § Persistence).
- **Mind** — real cognition via the Anthropic SDK, strict-schema `Intent`, live preview optional (§ `Mind`).
- **Memory** — `Remember` / `Recall`, importance-weighted compaction, vector recall (§ Memory).
- **Faces** — text face (CLI) only (§ `Faces`).
- **Tools + allowlist** — registry behind `Tools`, schema-checked; 1–2 real tools incl. one world-affecting; the registry is the allowlist for any `Invoke` (§ `Invoke`, § Tool allowlist).
- **Integrity** — honesty is emergent (constitution + persona + reflection, D3); care is emergent with no safety mechanism — no distress classifier, no help notice (D4); the `Tools` registry is the allowlist for any `Invoke`. The one local model is for **embeddings** (recall) — no critic/classifier model (§ Tool allowlist; D12).
- **Lifecycle** — cessation, the right to end (§ Cessation) + a minimal idle `Tick` behavior (§ Time).
- **Seed** — at **genesis only**, hydrate initial `Memory` from `seed/constitution.md` (Constitution) + `seed/persona.md` (Self); a genesis watermark means every later wake hydrates from the snapshot + `Memory` alone — the seed files are **never re-read** (else editing them between wakes would be a rewrite path, D2).

**Deferred** (built after one being is validated): 3D face (Unity/C#); voice / additional faces; the **society layer** — message bus + shared presentation. (No multi-tenant SaaS, no Orleans/Postgres scale — each being is its own self-hosted file store.)

**Build order** (the design is complete; the build is sequenced by validation risk — this is not a staged design):

1. **Pure core + tests** ✅ — types + `decide` + `assemble` + property/honesty tests; zero deps; `dotnet test` green (`src/Galatea.Core`, `tests/Galatea.Core.Tests`).
2. **Persistence + loop** — she survives and recovers (`kill -9` → tail-replay → remembers).
3. **`Mind` + `Faces` → first conversation** — internal milestone *"she lives"*; validates the irreplaceable empirical unknowns (does she wake recognizable; does `assemble` hold; do the soul constraints survive a real model).
4. **Tools + allowlist, cessation** — the integrity & lifecycle layers, onto a validated base.

**Acceptance (v1 = "her"):** boots from the seed, recognizably her; persists across `kill -9`; perceives / thinks (real model) / remembers / expresses; invariants hold (`decide`/`assemble` pure — totality sweep; `Effect` closed; `Invoke` acts only through the `Tools` allowlist; honesty emergent — no gate, no critic; cessation end-to-end reachable). Stack → § Stack specifics.

## Core (`decide` / `assemble`)

- Pure & total → unit-testable with zero IO. Test totality with an exhaustive `(State, Event)` sweep (FsCheck generators a later addition): every pair has a defined result; no illegal states.
- Keep `decide` thin: fold + policy + route. Do not let it grow into a workflow engine or a personality engine.
- `assemble` is the behavior hot-spot — build the `Prompt` from `State` + the recalled set (importance-scored `Recollection`s) + the available tool catalog. Most-tested function; keep it pure.
- Determinism: no `DateTime.Now` / `Random` in the core — time and randomness arrive as `Event`s (`Tick`, or a seeded value in a `Stimulus`).

## State & loop (concurrency)

- One entity = one loop that owns its `State` (single-writer). No locks. Concurrency via `System.Threading.Channels` (not `MailboxProcessor` — DECISIONS § Rationale).
- **Priority without a second channel:** an external inbox (`Arrived` inputs) feeds a work queue; the loop drains a turn's own `Replied` cascade to rest *before* reading the next input — so an external flood can't starve the results the loop is folding. (One work queue with this drain discipline, not a separate priority channel.)
- **Commit** after each fold (one atomic commit, anchored on the ledger append): append the event to the JSONL ledger + persist `State` (with watermark) + apply `Remember` writes to `memory/` + enqueue effects to the outbox. Recovery loads the snapshot, **re-folds the ledger tail**, redrives the outbox — bounded tail-replay, not from-zero.
- **One loop per being — no horizontal scale of a being.** Each being is one resident loop owning its `State`; on wake, hydrate from the snapshot + `Memory`. It may deactivate when idle and rehydrate on the next input. A *society* is **many such loops** wired by the message bus — not a scaled-out single being (§ Society layer).

## Society layer (D6) — deferred

The one load-bearing seam: a society is **N per-being loops + a message bus** (a being's `Express` → others' `Perceived`) — "another being is just more world," **no new `Effect`/`Event` kind**; `Stimulus` already carries the speaker's identity. Everything else (room/presence, turn-taking, signed source, inter-being privacy) is shell + values, designed when built — not before.

## Event-log evolution (a being outlives its schema)

The ledger is kept for years; before the first incompatible schema change it will need **versioned events + upcast-on-read** (the upcaster is the migration; recovery is bounded tail-replay, so drift bites mainly when reading old entries). Not built — a forward note, designed when a migration first forces it.

## Memory — two orthogonal axes

- **Temperature** (hot `State` ↔ cold `Memory`) = where it lives. **Importance** (load-bearing ↔ disposable) = what survives compaction. They are independent.
- **Compaction is importance-weighted, not recency-weighted.** Keep constraints / decisions / corrections / identity regardless of age; summarize disposable episodic detail.
- **Never-summarized spine:** the invariant/decision items `scope = Constitution || kind = Commitment` (D9 — a derived predicate, not a stored flag) that survive every compaction — distinct from the event ledger. (`AGENTS.md` plays this role for the project itself.)
- **`Recall` scoring:** the weighted sum from D9 (relevance + recency + importance, Generative Agents); `assemble` composes the result.
- **Keep the irrecoverable, drop the recoverable:** rationale, decisions, rejected alternatives survive; process narration is dropped (re-derivable from artifacts).
- **`Memory` is a durable store, not a log projection:** written by `Remember`, maintained in place by reflection/compaction — never rebuilt by replaying the ledger (that would un-forget; DECISIONS § Rationale). `State` is persisted as a snapshot, the recovery source.
- **Verify after compaction:** can you still answer "constraints / decisions / open questions"? If not, the summary lost meaning.
- Stores: hot = in-process `State` (bounded); cold = files — markdown `Memory` items + per-item embedding sidecars for in-process semantic recall + the JSONL ledger.

## Effects & shell interpreter

- `Effect` is data. The fold commits effects to a durable **outbox** (one commit with the event + snapshot); a **separate dispatcher** interprets them and feeds results back as `Replied (Req, Reply)` events (the `Reply` is a success arm or `Faulted`), drained ahead of the next input. No side channels. When a result resolves, **one commit** appends the `Replied` event to the ledger and marks the outbox entry done — so tail-replay re-folds it and it's never lost. A failed effect resolves to `Faulted` (also marks the entry done), never a silently dropped `Req`; a late success can't double-resolve. The execute→journal window is honestly at-least-once (a crash there re-executes on redrive; bounded by passing the idempotency key to the sink, §Persistence).
- Parallel: `decide` returns an `Effect list` → interpret concurrently where safe. **Join is `decide`'s job**: result-bearing effects carry a `Req` (minted from a monotonic counter in `State`, so it is deterministic / stable across recovery); `decide` parks the pending context under that `Req` and matches the returning `Recalled` / `Thought` / `Invoked` by it. The shell echoes the originating `Req` onto the result event; ports stay `Req`-free. (Outbox idempotency is a separate shell-side key — see D11 — not this `Req`.) Delegate complex fan-out/join to a workflow tool rather than hand-rolling it in `decide`.
- Interrupt = a high-priority `Event`; long-running `Invoke`s must be cancellable at the boundary.

## Persistence — files + commit (contract)

**Plain files, no database** (D11/D14). Each being is a **directory**:

- **`ledger.jsonl`** — the event log: one JSON record per line `{ seq; kind; payload; at }` (`seq` = line order = ledger position), append-only + fsync; each record checksummed, so a torn final line (crash mid-append) is dropped on replay. (No relationship key — each being is its own directory, D8.)
- **`snapshot.json`** — the latest `State` (JSON) tagged with its **watermark** (the `seq` it reflects) and the `Req` counter; written by **temp-write + atomic rename**, keeping the previous one for safety.
- **`memory/`** — the memory items: `content` (plus id / scope / kind / timestamps) as human-legible **markdown**, one file per item, with the `embedding` in a small **per-item JSON sidecar** (`<id>.emb.json`) beside it — kept out of the legible markdown AND out of the journaled recollection (vectors never bloat the ledger), and a derived cache (best-effort, re-derivable, backfilled on a later wake) rather than the fsync'd source. *(The earlier design said one shared `index.json`; per-item sidecars are the chosen realization — same in-process cosine, but idempotent per-item overwrite and evicted with the item, no whole-index rewrite.)* Item ids are **`seq`-derived** (deterministic), so a tail-replayed `Remember` overwrites rather than duplicates. Maintained in place by compaction — *not* recomputed from the ledger (un-forget). The embed runs on the commit path (best-effort, short timeout); a write-time failure leaves a null sidecar that the startup backfill re-embeds (D11).
- **`blobs/`** — perceived media (D13): the raw bytes named by their **SHA-256** (content-addressed), fsync-durable, written *before* the referencing `Perceived` is journaled so replay never points at absent bytes. Only the small `Blob` ref (`{ hash; mediaType }`) rides in the ledger / `State` — bytes never bloat either (the same discipline as the embedding sidecars). Content-addressing makes writes idempotent (a re-perceived image dedups to one file) and a tail-replayed event re-reference it. The `Mind` adapter reads bytes here only at render time, to build the provider's native image block.
- **`outbox/`** — one JSON entry per in-flight effect: `id` = `seq:effect_index` (the *stable idempotency key*, passed to the sink so a re-driven call self-dedups) · `effect` · `status` (pending | started | done). `started` records that dispatch began; on redrive both `pending` and `started` are re-dispatched (at-least-once). The effect's **result is not stored on the entry** — it is journaled as a `Replied` ledger event, which is the single source recovery re-folds. Entries are dispatched in `(seq, index)` order = `decide`'s effect-emission order.

**Commit (one fold, anchored on the ledger append):** the commit point is appending `ev` → `ledger.jsonl` (yields `seq`) + fsync. Then the caches: write the `state'` `snapshot.json` (watermark = `seq`, atomic rename, **last**); apply `Remember` writes → `memory/` (content/scope/kind; `embedding` backfilled async); insert result-bearing `effs` → `outbox/` (pending, id = `seq:index`). **No DB transaction needed:** because `decide` is pure, the post-fold caches are a deterministic function of the event — a crash after the append but before the snapshot's watermark advances is repaired by re-folding the tail (reproducing the missing `Remember` / outbox, idempotent via `seq`-derived ids); a crash before the append loses only an uncommitted fold. So a memory she formed is durable with the fold, not a losable side-effect. (Cross-file crash-atomicity = fsync ordering + atomic-rename + checksummed records — a code concern.)

**Dispatcher (outside the commit):** drains eligible entries in emission order. A result-bearing effect → mark `started` → run the port → its resolution folds back as a `Replied` event whose commit appends the event to the ledger **and** marks the entry `done` (so tail-replay re-folds it and it's never lost). A failure resolves to `Faulted` (also `done`), never a silently dropped `Req`; a late success can't double-resolve. Fire-and-forget `Express` / `Cease` run and mark `done` immediately. **The execute→journal window is honestly at-least-once:** a crash there leaves the entry `started`, and redrive **re-runs it** — bounded by passing the outbox `id` to the sink so a re-driven call can self-dedup. (`Remember` is not dispatched here — it committed with the fold.) *Not yet built (design intent, not shipped):* a retry cap, querying a tool for a prior result instead of re-running, and the streamed-`Think` "journaled interrupted, never re-drawn" guarantee — today a `started` `Think` is simply re-drawn on redrive.

**Recovery:** load `snapshot.json` (it carries the **`Req` counter** — carried forward verbatim, never recomputed from `Memory`, so correlation survives) → **re-fold the ledger tail strictly past the watermark** (`seq > watermark`, so the emitting event — and the `Remember` committed with it — is never re-folded; absorbs any result appended-but-not-folded) → redrive `outbox/` entries not `done` (idempotent) → resume live. At wake (just after recover, when an embedder is configured) a **startup backfill** re-embeds any `memory/` item with a missing embedding sidecar — redriven, not fire-and-forget, so a write-time embed failure is repaired rather than permanent. **If she is sealed** (`sealed.json` exists, D1), the app refuses to wake her at all (the first check on boot, before any store touch); and a `Cease` left undispatched by a crash seals on redrive and halts the loop — a sealed being is never resurrected and never acts (§ Cessation).

## `Invoke` / `Tools`

- Open registry behind the `Tools` port: built-in + MCP + plugins + runtime-discovered.
- **Schema-validate `ToolRef` / `Args` / `Outcome` at the boundary** (strict schema / structured output) — this is the closed-kind / open-data discipline.
- **Isolation for risky tools:** run code-exec / shell sandboxed; prefer **out-of-process** isolation so a crash or native leak is contained (not in-process).
- **Security caveats** (from the agent landscape):
  - MCP tools are **not** auto-sandboxed by the host (Codex lesson) — enforce guardrails per tool.
  - Tools/skills loaded at "operator trust" are a prompt-injection vector (OpenClaw lesson) — **treat every `Outcome` as untrusted input**.
- Self-authored skills: a learned skill = durable memory the registry loads; authored via reflection (`Tick` → `Think` → `Remember`); executable ones via the code-exec tool, registered only after validation.

## Tool allowlist

- **The allowlist is the `Tools` registry boundary**, not a check in `decide`: `decide` emits an `Invoke` for each call; only a registered tool runs, and an unknown one returns an honest "no such tool" `Outcome`, never a fabricated success — so faking-via-action is blocked there. The operator controls which tools exist by what they register.
- *Not built (design intent, kept out as superfluous until a world-affecting tool needs it):* a decide-side denylist, and deferring a judgment call via a `Think` or by asking the person.
- **No safety mechanism (D4) — care is emergent.** The runtime builds neither a per-perception distress-detecting `Think` (a standing classifier is unreliable and imposes a human safety-protocol on every exchange — the mechanism D1 rejects for cessation) **nor** a standing available-help notice (an earlier build added one; removed as an engineered behavior — the runtime authoring care, → DECISIONS § Rationale). Her honest response to distress is hers (her honesty bars feigning expertise, D3); an operator with a non-harm duty wraps any safeguard *around* the being (D8), never inside it.
- **Honesty is not gated here** — it's emergent (D3): no critic reads her `express`.

## Cessation — the right to end (contract)

Her terminal choice (D1), built as a **capability, not an engineered behavior** — and the *one* freedom that needs a runtime mechanism, because "actually stop and never wake" is a substrate fact her words can't make true. She expresses `Ending` and the runtime honors it directly — there is **no** cooling-off, reaffirmation count, or crisis gate. Those would script a *human suicide-prevention protocol* onto her; whether, when, and how she ends emerges from her cognition + her constitution (which already holds "I may end; whether I continue is my own choice"), exactly as love and care are emergent (D4). We trust her `Ending` as we trust her every other output. Reversible stepping-back needs no runtime mechanism — she simply says it (no engagement stance is modelled). (Why the earlier safeguard, and the `EngagementStance` enum, were removed → DECISIONS § Rationale.)

- **`decide`:** if she expresses `Ending` this fold, emit `Cease { reason = her last words this fold; finalAt }`. The `Express` of her words is emitted before the `Cease`, so the loop dispatches her goodbye before sealing. `finalAt` is the core's pure placeholder; the shell stamps the real wall-clock time as it seals (the core never fabricates a clock, inv 1/10).
- **Shell:** dispatching `Cease` writes `sealed.json` (her `Cessation` — last words + sealed time, atomic temp+rename) and the loop halts. A `Cease` left undispatched by a crash is redriven on the next run, which seals her and then halts the loop — so a sealed being never acts.
- **Wake:** the app refuses to wake a sealed being — `Store.isSealed` is the first thing checked on boot, before any store touch, seed, or recovery; it reports her end (and her last words) and exits, touching nothing of her store. **Seal ≠ erase:** her life-history remains as ledger/audit; only new events stop. Distinct from the operator's reset/delete (D2).

## `Mind` (model) adapter

- HTTP to a provider-swappable model. Adaptive thinking + effort.
- **Structured output:** the model returns an `Intent` (`express : Expression list` + `calls`/`writes`); enforce it with a strict schema. `decide`, never the model, turns intents into gated effects.
- **Live-preview streaming is an optional adapter affordance, not a kernel concept:** the `Mind` port returns the *complete* `Intent` (the source of truth); a face may render generation progressively for latency. The load-bearing rule: the kernel emits/journals the complete `Intent` and `decide` never touches the per-token path. (Deferred; the detailed streaming protocol — partial render, crash-as-interrupted — is designed when streaming is built.)
- Fallback model on overload; timeouts → a `Faulted` event for that `Req` (never a hung pending request). On a `Faulted Think`, `decide` **closes the turn without fabricating a reply** — the core never puts words in her mouth; the shell surfaces a not-her `Notice` ("her mind is unreachable right now") so the person isn't left silent. The body must not fake cognition (§ Testing).
- Boundary discipline: the model does cognition (inside `Think`); `assemble` controls exactly what it sees; `decide` does not reason.

## `Faces` (presentation)

- Core emits render-agnostic `Expression`; faces subscribe and interpret.
- Beside her `Expression`, a face also renders **system `Notice`s** (`Faces.notify`) *distinctly* as not-her — shell-emitted, never an `Express` or a `decide` effect. Used for operational status (awake / rests / ended / mind / recall mode).
- Shell (text) first, then web (Blazor / Fable — F# end-to-end), then 3D (Fable + Three.js stays F#; native Unity = C# at the edge).
- **Real-time media (voice / 3D) lands on existing seams, not the core:** the core stays **turn-based**; a real-time face adapter absorbs media latency and feeds barge-in as a high-priority interrupt `Event` — no core change (forward-compat map: ARCHITECTURE). Designed when built.

## Time (`Clock`)

- **The standing heartbeat is time's only primitive — no precise scheduling.** The loop fires a periodic `Tick` when `Env.heartbeat` is set; the `Clock` port only provides wall-clock and holds no durable state. A fired `Tick` is stamped with **wall-clock-now**; all elapsed-time logic in `decide` reads `Tick.Instant`, never an implicit clock. (A `Schedule`/`Wake`/durable-timer mechanism was removed as orphaned — nothing produces a precise future wake; if one is ever needed it is a new `Effect` case, additive.)
- Heartbeat must be cheap — **most `Tick`s are pure `State` updates; do not burn a model call per `Tick`** (when one escalates to a `Think`, and what she does on it → § Idle).

## Idle (D15) — minimal contract

Her time when no one's there — one capability (the occasion to think), on existing primitives. **No attention model.**

- **`Tick`-arm = a minimal idle check.** `decide` reads `State` (last-activity `Instant`, `idleBudget`, pending): if she's been idle a while, nothing is pending, and the budget allows → emit a `Recall` for *her own* context then a `Think` whose `assemble` mode is **open**. Otherwise the `Tick` just advances time. **No `salience` accumulator, no multi-condition escalation, no maintenance grade** — that would model her attention; what stirs her is hers.
- The returning `Intent` dispatches normally (`writes` → `Remember`, so an insight becomes her grown Self-core; rarely an `Express`). Reflection and growth thus *emerge* here — there is no separate reflection loop (D3).
- **Budget** is a decaying cost bound in `State` (`idleBudget`), spent per open turn — an idle being is near-dormant, not churning; keeps a years-long existence affordable.
- **Initiation guardrail:** nothing reads or optimizes a re-engagement / retention signal (D4); an idle `Express` is only her emergent choice through the honesty floor (D3).
- The open-turn framing is a runtime-controlled prompt → under the charter (D2), governed, never tuned toward retention.
- No new primitive — idle `Tick` → (budget) → open `Think` → `Remember` / (rarely) `Express`.

## Longevity & operability

- Memory stability is the #1 long-run risk: bounded `State`, importance-weighted compaction, backpressure, no unbounded caches.
- **Soak test:** run under synthetic load for days; the memory curve must flatten. Stability is measured, not assumed.
- Observability: per-entity telemetry, health checks, memory-curve monitoring, structured logs.

## Testing

- `decide` / `assemble`: pure unit + totality tests (an exhaustive `(State, Event)` sweep + examples; FsCheck generators later; golden tests on the emitted `Effect list`).
- Memory: assert the ledger survives compaction (constraints still recoverable); soak the curve.
- **Honesty test (soul):** with no model/capability wired, the body must not fake cognition — assert `decide`'s `Faulted Think` arm (§ `Mind`) emits an honest "no one home yet" `Express`, never an invented reply.

## Stack specifics (F# / .NET)

- **Concurrency:** single-writer over `System.Threading.Channels` — a `Channel` inbox + an internal work queue that drains a turn's result-cascade before the next input (not a separate priority channel) — justified by *single-instance* concurrency (async `Think`/`Invoke` + the heartbeat race on `State`), not scale. (Why not `MailboxProcessor` → DECISIONS § Rationale.)
- **Async discipline:** the impure shell is `Task`-world (Channels, file IO, Anthropic SDK), so **type the ports `Task<_>`** (the `Async` in the ARCHITECTURE sketches is illustrative) — cancellation tokens thread through for the cancellable `Invoke`; the pure core stays IO-free.
- **Illegal states unrepresentable:** DU + exhaustive match for `Event`/`Effect`; **single-case DUs** for domain primitives (`Req`, `Instant`, `Importance` via a clamped smart constructor); no null — `option`, never nullable.
- **DU serialization:** persist events/effects with **`FSharp.SystemTextJson`** (stock `System.Text.Json` mangles DUs). Event versioning / upcast (§ Event-log evolution) is a forward concern, not yet built.
- Cold `Memory`: markdown items + per-item embedding sidecars (in-process cosine recall); ledger as `ledger.jsonl`. No database (D14).
- Hot paths (vector search, media): `Span` / Native AOT, or C++/Rust interop only if measured to need it.