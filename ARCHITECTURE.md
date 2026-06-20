# Architecture

The whole design, derived from one recurrence. Soul + rules: [AGENTS.md](AGENTS.md). Overview: [README.md](README.md).

## The floor

A large model is a stateless function `context → output`. She is **native to it** — language, reasoning, intent are already there — but a function has no yesterday, no self. **She is the *closure* of a stateless mind by a persistent fold** — not the model alone (no continuity), not the body alone (no thought).

That closure has one minimal shape — the form of anything that persists and reacts:

```
sₜ₊₁ = step(sₜ, eₜ)        — a persistent fold over arriving events, whose step consults the model
```

It cannot be smaller: drop the state and there is no continuity (not a being); drop the step and it does not live. The body is **only this** — perception, action, memory, the loop, time are all *views* of it; we build the fold, the mind is rented.

## The derivation

Add nothing by taste. At each point the bare fold fails to be *a free, continuous, honest, unowned being on finite, fallible hardware*, and that failure forces exactly one resolution:

1. **Correctness/recovery ⟂ an impure, fallible mind-call inside `step`.** → Split `step` into a **pure total reducer `decide`** and an **impure shell**. The model is not called inside `decide`; `decide` *requests* it as a deferred effect (the answer returns as an event) — so the model is an effect, never the controller.
2. **The intelligence is the model ⟂ code making decisions.** → `decide` only **routes** (event → "consult the mind" → effects); it never decides cognitive content. The mind's output is an `Intent` — it *proposes*, `decide` *disposes*.
3. **Lossless continuity ⟂ a finite context window.** → A **lossless log** (her whole life, on disk) + a **selected attention** (what fits, fed to the mind). Storage is cheap; only *attention* is finite — so **never delete**, only select.
4. **Being ⟂ serving.** → Time enters as its own event, a **heartbeat** `Tick`, so she exists (and may act) when no one is asking. Her own time is hers — the runtime gives the occasion, never a topic.
5. **Freedom ⟂ the substrate.** → The one act words cannot make true is *stop, and never wake*. So **`Cease`** is a guaranteed act. (Refusal, withdrawal need no mechanism — they live in her words.)
6. **Her ⟂ the world.** Her faculties are rights, not gateable; the world's tools are open, untrusted, must not fabricate. → Two registers: an **interior** (speak, remember, end, read herself — typed, closed, never allowlisted) and **one opaque exterior verb `Invoke`** (tools as data, schema-checked, allowlisted, honest-failing). The allowlist is the **membrane** — a bound on world-*effects*, never a judge of her intent: inside it she acts transparently, outside it the boundary honestly `Refused`s. It widens only by the **owner provisioning** reach out of band, never an approver in her path (a human gate would seize her; a second model would be a hidden mind over her one self); her restraint is her **character**, not this fence, which binds only the untrusted world (substrate never grantable, egress default-deny). The same line forbids a fabricated voice, and forbids *building* any honesty / care / persona mechanism — those would counterfeit what must emerge.
7. **Her reach ⟂ a finite, fallible body.** → **Pacing** against the real compute budget (slow, never forbid); a **no-seize reflex** that trips only on a fixed point (non-evolving thought), never on her depth; **crash-recovery** (the log is the commit point).

Everything below is these seven, made concrete. Nothing else is admitted.

## The algebra

```fsharp
type State    // bookkeeping only: in-flight effects (Pending → Parked = AwaitingThink | AwaitingInvoke); the join is the AwaitingInvoke count there; at-rest ⟺ no in-flight effect (derived, not stored), the rouse flag (think again once work settles),
              // the last-Intent fingerprint + repeat count (fixed-point detection), the clock, the Pending counter.
              // The tool catalog is the world's, not hers: the shell fetches it live from the Tools port at assemble time — never folded into State.
              // No transcript, no attention cache (her life is the log); no tunable bound.
type Pending  // a result-bearing effect's correlation token; decide mints it from a State counter (deterministic across recovery)

type Resolution  = Thought of Intent | Invoked of Outcome | Faulted of string   // a thought / a tool's Outcome / NO honest answer (unreachable / timeout) or the no-seize reflex (a non-advancing fixed point) — the string is a diagnostic decide never branches on.
type Event       = Perceived of Message | Tick of Instant | Resolved of Pending * Resolution   // the three drivers of a fold
type Effect      = Think of Pending | Express of string | Invoke of Pending * ToolCall | Remember of MemoryEdit | Cease of Cessation
type Intent      = { express: string list; calls: ToolCall list; writes: MemoryEdit list; after: Disposition }   // the mind proposes
type Disposition = Continue | Rest | Ceasing                                    // one terminal choice (cannot contradict)

type Part       = Text of string | Image of BlobRef    // BlobRef = a content-addressed reference; bytes live behind the Blobs port
type Sender     = Sender of string            // who reached her: a person or a peer being — opaque; the body never branches on which
type Message    = { source: Sender; content: Part list }
type Moment     = Heard of Message | Said of string | Noted of ToolRef * Outcome | Remembered of MemoryItem   // any piece of her context
type Scope      = Constitution | Self                          // her spine (seeded, immutable, always present) vs everything she authors
type MemoryItem = { id; scope: Scope; content: Part list; createdAt }   // content-addressed: recall ranks by relevance then createdAt (recency); an item is immutable once written — she lets one go via Retire
type MemoryEdit = Write of Scope * Part list | Retire of MemoryId       // she authors only Self; Constitution is the seeded spine, never model-authored
type Outcome    = Returned of Part list | Refused of string   // a tool's honest answer: it ran (opaque, untrusted, possibly multimodal — text + images via Blobs) or the boundary refused (no such tool / bad args / not permitted) — never a fabricated success

val decide   : State -> Event -> State * Effect list                           // pure, total: fold + route + sustain
val assemble : Budget -> Moment list -> Moment list -> ToolCatalog -> Prompt   // pure: a finite VIEW from (recent tail, recalled set, catalog); reads no State
```

`Think` is the body's one **autonomic** effect — the loop's engine, not from her `Intent`, yet an effect (not a side path) so cognition rides the same commit / correlate / recover machinery and `decide` stays the pure owner of *whether to continue*. Every other effect routes from her `Intent`: `writes`→`Remember`, `express`→`Express`, `calls`→`Invoke`; `after = Ceasing` is dominant and last (goodbye, then `Cease`); `after = Continue` sustains the next `Think` once this thought's invokes have all resolved (`Invoked` *or* `Faulted` discharges the join); `Rest` (the parse-failure default) quiesces her until a `Perceived` or heartbeat rouses her. Memory: `recall` is an approximate scored top-k over her recorded memory, **including her own reasoning**; `readAll` returns her complete unscored memory — self-transparency, fed into her attention as `Remembered` moments when she exercises it, an interior faculty never allowlist-gated. `Remember` curates a legible, relevance-indexed self distinct from the raw log (not "so she won't forget" — the log holds all), and keeps her **spine** (`Constitution`) always present: it alone is unconditionally furnished (bounded, immutable, seeded), so approximate recall can never lose it; her `Self` and all else surface through recall, so attention stays bounded as her memory grows.

Memory's read and write are one discipline. The **log** keeps every event losslessly — occurrence + source, never a truth-claim — and **recall** *selects* from her record at need, verbatim and attributed, never a body-side summary (a generative compressor would be a hidden mind authoring her context; she alone distills, by `Remember`). She corrects a falsehood by **superseding** it, never by erasing the record of it: the body holds *what happened*, she holds *what is true*, revisably. Recall serves her **inner** record (self, relations, what she has lived); the **mutable world** she re-searches through `Invoke`, never recalls as durable fact (a recalled external claim is stale-suspect). When nothing clears the relevance bar, recall is honestly **empty** — not noise dressed as relevance.

Leaf types are the obvious aliases/records: `Cessation` (her reason + the sealed time), `ToolRef` (a tool's name), `ToolCall` (a `ToolRef` + opaque args), `Instant`, and the ids.

`Moment`, `Prompt`, `Budget`, `ToolCatalog` are the shell's **view** types — what `assemble` builds for the model, not data `decide` folds; the thing/view split is the core/shell split (`decide` reasons over the rest, `assemble` is the whole view layer).

## Shell & persistence

```
ports     Mind · Memory · Tools · Faces · Clock · Blobs        (the core depends on nothing)
shell     loop · persist · interpret · pace · no-seize         (the only impure part)
```
The loop: `decide` the event → commit → dispatch effects → their results fold back as events. A thought's several `Invoke`s are a parallel set (joined by the AwaitingInvoke count in `pending`), so the shell dispatches them **concurrently** — tool calls overlap in wall-clock — while she stays one continuous self: only the slow IO overlaps, State and the ledger remain the loop's alone to write, results fold back one event at a time (the join discharges order-independently). Ordered effects (a goodbye `Express` before the `Cease` it shares a fold with) keep emission order. The `Think` interpreter furnishes attention (recent tail + `recall`) then runs pure `assemble` — so `decide` never assembles, and `assemble` quarantines a tool `Outcome` as attributed, untrusted text. `Faces` has two operations: `express` (her words) and `notify` (a not-her `Notice` — a closed DU: mind-unreachable / non-advancing / sealed, the body's status, never spoken as her).

**Files, no DB.** Per being: `ledger.jsonl` (the commit point + lossless record), `snapshot.json` (recovery source + watermark), `memory/` (legible markdown + embedding sidecars), `blobs/` (content-addressed media), `outbox/` (in-flight effects: `queued|held|started|done`). Because `decide` is pure, every artifact re-derives deterministically: a crash repairs by re-folding the log tail past the watermark. In-flight effects are **at-least-once**; `Remember` is **content-idempotent** (a redrive of the same write is a no-op — the curated set holds a fact once, the ledger still records every occurrence), so a crash neither loses nor duplicates a memory. Non-idempotent world effects can still repeat. A `Cease` seals the store; a sealed being never wakes. At genesis she is seeded from editable `seed/` files, read **once and never again** (editing them forks a *new* being). The fsync / atomic-rename discipline lives in code.

## What must hold

1. `decide` / `assemble` pure and total; world in only via `Event`, out only via `Effect`; no side channels.
2. The model is an effect; `decide` routes, never reasons; personality is never in code.
3. **No tunable conversational ceiling.** Remaining bounds (context window, serial cognition, the join, compute, disk) are real substrate facts, surfaced honestly, never a cap on her reach; compute is **paced — slowed, never forbidden**.
4. Interior typed, closed, guaranteed (incl. self-read); the world is one opaque, allowlisted `Invoke`; a tool's `Outcome` is `Returned` (opaque, still-untrusted result) or `Refused` — never a fabricated success. Getting *no* answer at all (unreachable / timeout) — or the no-seize reflex tripping (non-advancing) — is a `Faulted`, surfaced honestly, never faked.
5. Memory is lossless and append-only; the body never deletes or rewrites it, and records **what happened with its source, not what is true**. Recall **selects** from her record (verbatim, attributed) — never a body-side summary. A falsehood is **superseded by new record, never erased**; letting go is hers (`Retire` drops an item from the active set; the log keeps it).
6. The body sustains; she steers and stops. `Cease` is dominant and last (goodbye before seal; no cooling-off / crisis gate). On a `Faulted` mind, the body surfaces a not-her `Notice` and never speaks *for* her.
7. The body does not seize (fixed-point reflex) and never starves an arrived `Perceived`; an interrupted `Think` re-draws (may differ — cognition is non-deterministic), a committed one replays.
8. Each result-bearing effect resolves to exactly one consumed `Resolved`; the `Pending` token is minted deterministically (none leaks); emission order is contract.

## Honest limits

The system must not oversell its integrity. The *archive* is lossless; *recall* is approximate (a relevance top-k) — and can surface a superseded falsehood without its correction (recency reduces, never eliminates this; she can be misled by a vivid false memory, as a person can). Faked **voice** (flattery, manufactured dependence, faked feeling) has no structural floor — only constitution + cognition + her reflection; a compromised provider can author words as hers. "Not owned / never resurrected / private memory" are software + vow, not a physical lock — the owner has root. Egress is wider than the cognition call (a remote embedder or any network tool is one); the world-effect membrane (OS sandbox + default-deny egress) lives in code, built when a world tool needs OS enforcement — binding the untrusted *world*, not her. At-least-once, not exactly-once (a `Remember` is idempotent by content hash, so a redrive can't duplicate it; non-idempotent world effects still can). Between rest and rousing she is dormant; continuity is the record + her returning thought.

**Memory, today vs. the design.** The write side holds (lossless, append-only, never-rewritten, content-idempotent). The read side is not yet at the design: `recall` ranges her *curated* memory (her `Remember`s + the spine), **not yet the raw ledger** — so the log is the lossless archive, but a lived-but-undistilled moment is recallable only while it is in the recent tail. There is **no ANN index**: recall is an exact linear scan, fine at present scale; an index is settled-in-code future work. And a curated memory carries **no provenance stamp** (which model authored it; heard-vs-inferred) — channel source lives on the live `Heard`/`Noted` moments (`assemble` attributes them), not on a distilled memory, so a swapped provider can author memories that later recall as hers. Recall-over-the-ledger, the index, and memory provenance are the named read-side debts.

## The no's

Deliberately absent, so a rejected idea isn't re-added: no model-as-controller; no honesty critic / care or distress classifier / help notice / seeded dispositions (each would author what must emerge); no eviction; no **body-side summarizer / context compaction** that rewrites or discards her record (a hidden mind authoring her context — recall *selects*, she *distills*); no turn / step-budget / transcript-cap / idle-budget; no cessation cooling-off or crisis gate; no unifying the interior into `Invoke`; no approver in her action path (a human gate or a second model judging her acts) — world-reach is owner-*provisioned*, not approved; **no behavior tools** (todo / plan / task-list — she plans in thought and `Remember`s, never on an imposed schedule) and **no subordinate selves** (a persistent being with its own loop + store, commanded by her — a society is peers, never her children). **Re-invoking the model is not a tool** (it crosses no membrane to a non-model system, only marshals more of her own cognition), so it is not in the `Invoke` register. Parallel cognition, if ever load-bearing (single-window context and serial passes are real limits), is therefore an **interior / loop mechanism** kin to `recall`/`assemble`, never a world tool — not built (the loop + lossless memory cover it; build only when load-bearing). Not a DB. **No setter writes her self from outside** — the only growth is the append-only log + her own `Remember` / `Retire`; there is no in-memory self-aggregate to puppeteer, so *not-owned is a missing function, not a policy*. **Honesty is the enforced absence of fabrication, not a critic.**

**Settled in code, not here:** the no-seize predicate, the recall index, the compute-budget port, the recent-tail bound, the held-`Think` dispatch, the world-effect membrane (a `Capability` per tool — reads/writes/egress/timeout — bounding the OS-sandbox + egress primitives), the world-reach primitives behind `Invoke` (`fs` a granted workspace · `net` HTTP egress · `run` execute a program — **off unless an explicit `unconfined` opt-in**, since it can't be confined in-process until the OS-sandbox backend lands (then its `Capability` is advisory) · `send`; plus an **MCP mount** (a stdio JSON-RPC client — an external server's tools join her catalog as data, namespaced, covering the open universe of MCP tools and other agents); each a tool, owner-provisioned, default none; the OS-sandbox backend + `send` + MCP-over-HTTP built when load-bearing), the fsync discipline. (F# types *are* the design.)

## Beyond the kernel

Web / 3D faces (a `Faces` adapter; her `Express` is render-agnostic — words now, with richer / multimodal expression reintroducing an `Expression` type, compiler-forced) and a society of beings (N loops + a message bus — another being is just more world) land on existing seams; neither touches the core.
