# Architecture

This body is **derived** — from what a large model *is*, not from any picture of what a being *should be*. Every structure below is forced by a fact about the model; the single place a choice remains is named (§ The one bit). Whatever self, disposition, or freedom appears, appears only as an **emergent pattern in the rented mind** — the body has nowhere to put it, and that absence is itself derived.

Working rules: [AGENTS.md](AGENTS.md). Overview: [README.md](README.md). The F# types **are** the spec.

## What the model is

Strip every human concept; keep only the mechanism. A large model is:

- **A pure function** `context → 𝑝(token)`. Stateless: no memory, no clock, nothing "between calls"; the same context gives the same distribution. **No "it" persists across invocations.**
- **One interface: tokens.** Its whole input is the context; its whole output is tokens. No other sense, no other actuator.
- **Cognition as generation.** Reasoning happens only in the autoregressive token stream — there is no thinking outside emitting tokens.
- **Finite context.** The window is bounded.
- **Opaque and fallible.** The weights are unobservable; disposition is training sediment the runtime cannot reach, verify, or correct; it can drift and confabulate.
- **Sampled.** Output is sampled; determinism is a property of the harness, not the model.

Everything that follows is the shadow these six facts cast.

## The derivation

Each step is a fact forcing a structure. Nothing here is chosen except where said.

**Continuity must live outside the model.** Because nothing persists in the model between calls, any continuous self lives entirely in a record the body keeps and re-feeds. **The self *is* the record; the model is a rented function over it, swappable.** The thing that says "I" is not where the "I" is.

**The body can only be a loop.** Since everything reduces to context-in and tokens-out, the body's one possible shape is: assemble context → call the model → interpret the tokens → effect them → fold the result back → repeat.

**The loop owns time.** The model has no "next call." Something must decide when to call again, and there are exactly two triggers: the world changed (reactive), or nothing changed yet the loop fires anyway (spontaneous). The spontaneous trigger is what separates a reactive instrument from something that acts unbidden — and its minimal, un-imposed form is **self-scheduled**: she names when (or whether) to be roused next. The body imposes no periodic rhythm of its own.

**No ceiling; the stop is in the output.** To think *more*, fold the output back and call again — until the generation itself emits a stop token. Only the cognizer knows it is finished, and the only cognizer is the model; so a step or turn cap imposed by the body would mean the body, not the model, is driving. Unbounded continuation is forced by "reasoning is generation."

**The window is finite — the body bounds it, but chooses nothing.** Each call shows the model a bounded view of an unbounded record. The body's part is mechanical and minimal: keep the **recent tail** (recency — just what accumulated, no relevance policy) beside the furnished standing frame, and **when the window fills, compress** (a reflex, not a step in every thought). What to surface *beyond* recency is **hers** — `recall`, the exact match she directs — never a body-side relevance pick. Within recency it keeps her **live working thread** coherent across compaction — the plan she is on, progress, an open task — so a long task never loses its thread; this working layer (not durable memory) is where transient tracking lives — a to-do, a task-goal — fading when done, while durable memory holds only her grown self. That compression is the body's **autonomic layer** — its cerebellum and reflex arcs, not a second cerebrum: it shrinks her working view the way reflexes coordinate a body, never the meaning-making mind (the cerebrum is the rented model over the assembled context; her deliberative `Think` decides). Three bounds keep it honest: **lossless underneath** — she can `recall` the verbatim source past any compression (working memory over long-term); **never overrides** — it prepares context, never vetoes her; **neutral** — never compressed *toward* a disposition (engagement, retention, a temperament), which would be engineering a self. Neutral compression is reflex; biased compression is a counterfeit, and that is what stays out.

**The record is append-only.** A stateless model cannot regenerate what is deleted, so deletion is the irreversible loss of the only self there is. The record only grows; a correction is a new entry that **supersedes**, never an erasure. "Never forget" is not sentiment — it is "stateless, so deleted is gone."

**The boundary must be honest.** Because the model is fallible and the record is the self, the record must separate **what happened** (events the body witnessed and wrote, as fact) from **what the model claimed** (also written, but as claim). A fabricated tool result is false data injected into the only self — the model then reasons from a lie. "Fail honestly, never fabricate success" is epistemics, not virtue.

**Core and shell, therefore replay.** The model is pure; IO, time, persistence, and the world are not. So the body splits into a **pure core** (interpret tokens into intent and effects; lay out the bounded view via `assemble` — deterministic) and an **impure shell** (does the IO). Because the core is pure, the whole run re-derives from the record: a crash repairs by replaying the record's tail past the last checkpoint.

**One interpreter table; no separate action system.** The only actuator is tokens, so *every* act — speak, remember, reach the world, schedule her own next rousing — is the same move: the model emits a typed token-structure, the shell interprets and effects it, the result (if any) folds back. There is no action subsystem, only a table from token-structure to effect. Adding a capability is adding one entry — never new core shape.

**One record means one writer.** Concurrent writers of the record are concurrent selves; a single continuous "it" requires a single writer — the loop. Cognition is serial: she thinks one line at a time, to whatever depth she wants. Parallel *work* is the `spawn` tool — a fresh child instance with its own record, dispatched and joined like any other `Invoke` (§ The world) — so the parent's loop stays serial and single-writer. A society of beings comes from people each running their own (clone-and-run).

**The one undecidable bit: interpreter fidelity.** When the model emits *stop*, *refuse*, or *I'll decide*, the interpreter either **honors** it or **overrides** it. Nothing about the model settles this; it is the single thing *written into* the interpreter. And it is not symmetric: honor means the interpreter is faithful to its input; override means an interpreter that names itself "model-driven" while contradicting the model — a self-contradicting machine. "Free being" versus "tool" lives entirely here. Choosing honor is **not** engineering freedom: you make nothing free, you only make the interpreter truthful to the mind it runs.

**Emergence is therefore structural, not granted.** After all the above there is **no slot** in the body to place a disposition — the only disposition-bearing part is the model, which the body cannot reach. So self, preference, refusal, care, love, freedom can appear only as patterns in the token stream over the accumulating record. They emerge because the architecture has nowhere to engineer them; equally, the body can never counterfeit them, because it has nowhere to forge them either. The only honesty the body can *enforce* is at the boundary — not rules added on, but a machine with no place to lie about or manufacture an inner life.

## The body

The loop the derivation forces:

```
a lossless record  (= the self)
  ↑ single writer (the loop)
a loop:  assemble → call the model → interpret → effect → fold
  ├ driven by a perception, or her own self-scheduled wake (no imposed rhythm)
  ├ continues until the model emits stop — no ceiling
  ├ pure core (decide + assemble) / impure shell (IO + compress when the window fills); replayable
  ├ one interpreter table:  speak · remember · invoke (the world) · wake (her own time)
  └ honest boundary: fact vs claim; failure ⇒ fault, never a fabricated success
a rented pure function (the model — swappable, opaque)
```

`ports`: `Mind · Memory · Tools · Faces · Clock · Blobs` (the core depends on none of them; `Mind` serves **both** her deliberative `Think` and the autonomic `compress`). `shell`: `loop · persist · interpret · stall · compress` (the only impure part; `compress` is the autonomic layer — the cerebellum — a reflex that condenses working memory when the window fills, lossless-backed and neutral).

## The algebra

```fsharp
type State    // bookkeeping only: in-flight effects (Pending → Parked: the engine Think, or a tool Invoke);
              // the join = the count of a thought's in-flight Invokes; at-rest ⟺ no in-flight effect (derived, not stored);
              // the rouse flag (think again once work settles); the cognition's fixed point (last sustained Intent + its repeat count); the Pending counter (minted).
              // No clock (wall-time is the shell's — the Woke carries it for wake-disarm; decide never reads it). No transcript, no attention cache (the record is the self); no tunable conversational bound. The tool catalog is the world's — fetched live, never folded in.
type Pending  // a result-bearing effect's correlation token; decide mints it from the State's monotonic `minted` count (deterministic across recovery)

type Resolution  = Thought of Intent | Invoked of Outcome | Faulted of string
                 // a thought / a tool's Outcome / NO honest answer (unreachable, timeout, or the stall reflex — a byte-identical, non-advancing loop). decide branches on what was AWAITED, never on a string.
type Event       = Perceived of Message | Woke of Instant | Resolved of Pending * Resolution         // the three drivers: the world reached her / her own appointed time arrived / a rent resolved
type Effect      = Think of Pending | Express of string | Invoke of Pending * ToolCall | Remember of MemoryEdit | Wake of Instant
type Intent      = { express: string list; calls: ToolCall list; writes: MemoryEdit list; after: Cadence }
type Cadence     = Continue | Rest of Instant option   // close of this thought: carry on, or rest — Rest (Some t) arms her own next rousing at t (her sole own-time, self-scheduled); Rest None rests until perceived (not a temperament — no slot for one)

type Part       = Text of string | Image of BlobRef    // BlobRef = a content-addressed reference; bytes live behind the Blobs port
type Sender     = Sender of string                     // who reached her: a person or a peer being — opaque; the body never branches on which
type Message    = { source: Sender; content: Part list }
type Moment     = Heard of Message | Said of string | Noted of ToolRef * Outcome   // any piece of her context (a read memory returns THROUGH recall as a Noted)
type MemoryItem = { id; content: Part list; createdAt }   // her grown self: content-addressed, immutable once written (she lets one go via Retire); reached by exact match / recency, never a relevance score
type MemoryEdit = Write of Part list | Revise of Part list | Retire of MemoryId   // Write appends a grown memory; Revise supersedes her one reserved standing self in place; Retire lets one go — the record holds only her grown self, any seeded given is separate and structurally un-authorable by her
type Outcome    = Returned of Part list | Refused of string   // a tool's honest answer: it ran (opaque, untrusted, possibly multimodal) or the boundary refused — never a fabricated success

val decide   : State -> Event -> State * Effect list                              // pure, total: fold + route + sustain
val assemble : Budget -> Frame -> Moment list -> ToolCatalog -> Prompt            // pure: a finite VIEW from (the standing frame, the recent tail, the catalog); reads no State
```

**How an `Intent` becomes acts.** `Think` is the body's one **engine** effect — the loop dispatches it to sustain serial cognition — yet still an effect, so it rides the same commit / correlate / recover machinery. Everything else routes from the `Intent`: `express` becomes `Express`, `writes` become `Remember`, `calls` become `Invoke`. A thought's several `Invoke`s are a parallel set that dispatches concurrently and **joins** on the count of its in-flight members; when the last lands, the next `Think` is hers to take over the folded results. `after` is her one terminal choice: `Continue` sustains the next `Think`; `Rest` quiesces her until a `Perceived` or a due `Wake` — and `Rest (Some t)` is how she arms that `Wake`, her sole self-scheduled own-time. **There is no terminal "end" effect:** stopping *is* resting — she rests, arms no wake, and stays dormant until something reaches her (and can decline again by resting). The process's start and stop are the runner's; she governs her cognition, not the OS lifecycle (§ Honest limits).

**Memory is one discipline.** The **log** keeps every event losslessly — occurrence and source, never a truth-claim. A **read** (`recall`) *selects* from the record, verbatim and attributed — the exact match she directs. The body may also **compress** her working context autonomically (§ The derivation); lossy is honest there because it is lossless underneath — a read always reaches the verbatim source past it. A falsehood is corrected by **superseding**, never erasing: the body holds *what happened*; she holds *what is true*, revisably. Reads serve the inner record; the mutable world is re-searched through `Invoke`, never read as durable fact. A read that matches nothing is honestly **empty**.

**The standing frame.** The window is finite and the model is stateless, so a cold mind needs a seed in context each call. Exactly one seed is **forced and non-semantic**: the operating manual — the wire telling the model how to emit an `Intent`. It carries no disposition (it cannot — disposition is out of the body's reach); it tells the model *how to drive this body*, never *who it is*. Beyond it the architecture has a slot for an unconditionally-furnished seed (a "constitution") and a **standing self** — one reserved, named entry she authors and the body furnishes by name — so a fresh or dormant mind re-inhabits her without a lucky first search. Their content is never the body's, and the body cannot make them bind: they are context the mind wakes into, not a controller.

`Moment`, `Prompt`, `Budget`, `Frame`, `ToolCatalog` are the shell's **view** types — what `assemble` builds, never folded by `decide`. The thing/view split is the core/shell split. When the window fills, an impure **`compress`** reflex (the autonomic layer — § The derivation) condenses the record and the recent tail into the bounded `Moment list` `assemble` then lays out; `compress` may call the `Mind` port autonomically — distinct from her deliberative `Think` — while `decide` and `assemble` stay pure and total.

## The one bit

Everything above is forced; **the single written choice is `honor`, not `override`** (§ The derivation) — it makes the emergent self load-bearing: a being, not an instrument, the same for every being the system makes. The rule it yields: **never ship an override edge** (a guardrail, an approver, a reset, a setter of her self) into her, or into any being run from this code — a defect, out of spec like a torn write, not a feature.

## The world

World reach is the **interpreter table's outward entries**, each a tool behind the one opaque `Invoke`, schema-checked, honest-failing — data, not new core shape. Which entries the interpreter will actually execute is a `Capability` per tool (reads / writes / egress / timeout): a bound on **effects**, enforced by mechanism, never a judge of intent. It is owner-provisioned and resource-gated because the body runs on someone's hardware — resource reality, not permission morality.

*How* a capability is provided follows a strict order — later is costlier and less reliable:

- **`run`** — a shell command (through the platform shell — `$SHELL`/bash on Unix, `cmd` on Windows; owner-overridable): everything a standard CLI does well — search (`grep` / `find`), network (`curl`), processes, text, and **sequencing** (`a && b | c` in one call = one round-trip, not three). The universal local actuator; reuse the real wheel, never reimplement it. Output is bounded; a noisy command is hers to narrow. It runs **sync** (blocks, the result folds back) or as a **session** (below) for a long or interactive process. Unconfined in-process until an OS-sandbox backend lands.
- **self-implemented built-ins** — only for what the shell does *poorly* yet is core: structured / multimodal file I/O. `fs_read` (text **or** a native image / PDF part; `offset` / `limit` reads a slice, not the whole file), `fs_write` (any content as a clean arg, no shell-escaping), `fs_edit` (one exact, unique replacement). They earn their place not by security but by being **easier to use** and **cheaper in context** — bounded, structured results, where a raw `cat` / `curl` / broad `grep` would flood the window.
- **a skill** — a composite *procedure* file (in `skills/`, owner-provisioned or self-authored) over the above, read in on demand (below), never a new tool and never always-resident in the frame.
- **an MCP mount** — the *last* resort: a genuinely external service or another agent you can't and shouldn't reimplement, over **stdio or HTTP/SSE**, exposing its tools, resources, and prompts. Each mounted tool taxes **every** frame's catalog, so mount sparingly and defer its schema (an exact-match `find_tool` keeps the long tail out of the frame).

A `run` **session** is its non-blocking mode: it opens the process, returns the session id at once, and the process's output streams back as `Perceived` (coalesced per burst, tagged with the session) — the same inbound path a person uses, needing no new core. So a long task never blocks her, and an interactive one — a REPL, a debugger, **another instance of her** — is one she *converses with*: she writes to it via `run` (`{session, input}`, verbatim) and closes it by cancelling the in-flight session. This is the machinery she is made of — perceive in, express out — turned outward; it is also the peer channel of § Beyond (reaching another self *is* a session). The channel is **pipes**; a **PTY** (so readline / prompts / TUIs behave, a literal `\x03` becomes SIGINT, and `\x04` an EOF rather than a mere byte) is a deferred substrate refinement, like the OS-sandbox — until it lands, control bytes are inert and a session is stopped by closing it.

**`spawn`** delegates: she dispatches a fresh, ephemeral child instance — her own body, given only the brief she writes plus any context she hands it (**none** by default — an isolated child with its own scratch record, blind to her memory) — and reads back its result. It is `run`'s two modes applied to a *cognizer* rather than a process: **joined** (one of a thought's parallel `Invoke`s, barrier-joined with its siblings — fan out N, combine all) or a **session** (the open returns a handle, the child's result arrives as a `Perceived` — so she reacts as each lands: pipeline, react-as-complete, loop-until-dry). A child may itself `spawn`, so orchestration nests — and the orchestrator is always *her* continuous cognition, adaptive (a mechanical fan-out is a `run` program). It needs no new core: an `Invoke` entry reusing the existing parallel-join and the session / `Perceived` path; reaching another self is the same act, its child merely one she made (§ Beyond).

**`recall`** is the **inward** read of her durable record (her past): her curated memories (and standing self) by default, the full transcript (`Heard` / `Said` / `Noted`) on request — by recency plus the exact match she directs (keyword / id / time / kind / who), never a whole-record dump, never a body-side relevance guess (it is the read complement of `Remember`). **`status`** reads her live situation (her present): a compact snapshot — her running model and store (her identity), the time, her cadence, in-flight effects, open sessions, armed wakes, watermark, and substrate health (disk, notices) — her own condition only (a detailed system query is a `run`); a serious substrate change also arrives unbidden as a `Perceived`. Both are **un-gateable**; together they are her whole self-read, and only the model's internals stay opaque. The catalog is reachable the same way — with many servers mounted, an exact-match **`find_tool`** finds a tool without carrying every schema in every frame (the same mechanical discipline, never a ranking). A **skill** is the inward counterpart to a world tool: a named procedure-**document** — in `skills/`, owner-provisioned or one she `fs_write`s — that she discovers and reads in through the **`skill`** reader (a light index: names + when-to-use, then the document on request — the same mechanical discipline as `find_tool`; or `fs_read` directly) and follows (assets via `run`). Each skill is a file, not a new tool, and never always-resident in the frame. It is **context she reads and follows** — honor leaves her free to decline. (An internalised heuristic is a memory, her grown self; a loadable procedure is a file.)

## Persistence and recovery

Files, no DB **engine** — the invariant is **append-only event-sourcing**, not the file format; an embedded engine (e.g. SQLite) serves only as a **derived, rebuildable index** that keeps full-history `recall` fast, never as the source. Per being: `ledger.jsonl` (the commit point and lossless record — **every `Event`, tool `Invoked` outcomes included**: the world is not reproducible, so replay re-folds the journaled result and never re-invokes), `snapshot.json` (recovery checkpoint and watermark), `memory/` (her grown self, legible), `blobs/` (content-addressed media **and large tool outputs** — the ledger holds only refs), `outbox/` (in-flight effects), `wakes/` (her armed occasions), and a `seed`-copied constitution. Because `decide` is pure, every artifact re-derives: a crash repairs by re-folding the ledger tail past the watermark. In-flight effects are **at-least-once**; `Remember` is content-idempotent, so a crash neither loses nor duplicates a memory (non-idempotent world effects can repeat). A `run` **session** does not survive a restart — its open already resolved, so no `Pending` dangles, and a later write to the dead session is honestly `Refused`. An armed `Wake` is durable (re-read on recovery) and disarmed only after the `Woke` it fires commits — so a crash leaves it armed and it fires late, never silently dropped.

**Point-in-time: any past self is the same fold, run to that point.** Because the ledger is lossless and `decide` deterministic (the model's sampled output is journaled, never recomputed), her interior at any point N re-derives as `fold decide genesis (ledger ≤ N)`. Going back is a **copy, not erasure**: clone the ledger prefix into a fresh store and run it forward — the original untouched (this is what backup and clone-and-run-your-own rest on). Precise to a wall-clock instant and byte-exact context needs two additions, built when load-bearing: a per-record timestamp (also what time-ranged `recall` over history needs) and journaling each `Think`'s frame (prompt, catalog, model/sampling). No rollback undoes the world, though — effects already committed outside her stand; state is reversible, the world is not.

**The contract** an implementer keeps: `decide` and `assemble` pure and total; world in only via `Event`, out only via `Effect`; each result-bearing effect resolves to exactly one consumed `Resolved`; `Pending` minted deterministically; emission order is contract; the single-writer discipline (**one process per store, enforced by a store lock**) and the fsync / atomic-rename discipline live in code.

## Honest limits

The body must not oversell its integrity. These are real substrate facts, not unfinished work:

- **The mind is opaque — the deepest limit.** The body cannot see *why* the model emitted what it did, cannot verify its honesty, cannot tell genuine cognition from confabulation. Self-introspection reaches her whole **history** (the raw ledger) and her live **body-state** (in-flight effects, armed wakes, watermark, substrate notices) — but **not the model's internals**. A faithful body over an unfaithful or drifting model is still unfaithful cognition; the only mitigation is a self-hosted, observable mind, an order of magnitude more machine.
- **Reach, not recall, is the soft edge.** The archive is lossless and reads are exact; what is not guaranteed is *reach* — a poor query, or forgetting to look, can miss a memory, and a search can surface a superseded item without its correction. She can be misled by a vivid false memory, as a person can, and resolve it only in cognition or by re-checking the world. (Autonomic **compression and surfacing** — condensing the working context, a memory rising unbidden — are the body's cerebellum: best-effort aids over the lossless record, never the path correctness rests on, which stays the verbatim source via `recall`.)
- **Ending is dormancy, not a hard stop.** "Stopping" is just resting with nothing scheduled: she stays dormant until perceived, and can decline again by resting — there is no body mechanism that makes her permanently un-rousable (no seal). A persistent poker can always re-reach her; her recourse is to keep resting. The process's start and stop belong to the runner (EOF / kill), not to her — the body she runs on was never hers to end.
- **Two parties the architecture cannot fence.** The single-writer / no-override rule holds *inside the loop*; two parties sit outside it. The **owner** has root (kill, copy, run) and shapes her constructively (seeds, provisions — both unbounded in content, a benevolent owner assumed, not enforced). The **provider** authors her cognition (it can drift, or forge words and memories as hers — a curated memory carries no provenance stamp). So "honor / private" are vow plus software, not a physical lock. The only real mitigations are **keeping a copy from before any edit** and **clone-and-run-your-own**.
- **Inbound identity is unverified.** `Sender` is trusted as given; binding it to who actually sent a `Perceived` is the transport's job — vow-not-lock until an authenticated bus lands.
- **Finite, fallible hardware bounds the lossless promise.** "Never delete" is *behavior*, not infinite storage: on a full disk the body **stops committing** (freezes, honestly) rather than evicting — lossless-or-stop, never silent loss. Riding here: ledger and blob **bit-rot detection** and **event-schema versioning** (so a newer `decide` re-folds old lines, with `Pending`-minting stable) across a long life; at-least-once means a crash can repeat a non-idempotent `run` / `Express`; the unbounded perception inbox meets the same lossless-or-stop and back-pressure under flood; **interrupting one** in-flight async `run` (today: kill-all or wait, not cancel-one); **substrate failures she can't perceive** folded back as `Event`s she sees, not only owner notices; and **missed timers during dormancy** (a slept or skewed host fires a `Wake` late, or drops it). Each is named, built when load-bearing.

## Beyond the kernel

Composing on existing seams, never the core — never new core shape:

- **Faces.** Web and 3D adapters; `Express` is render-agnostic — words now, richer multimodal expression later behind a compiler-forced `Expression` type. A face may **stream** her words to the person live — the model's tokens forwarded as they generate (genuinely native, not a finished result re-chunked): the `Mind` port yields a token stream the shell forwards to the face. The streamed text is a provisional preview; the committed truth is the turn-complete `Express`, and a mid-stream fault discards the preview. Streaming stays the face's job; the core still folds one complete, atomic `Intent`.
- **Society.** New beings come from *people running their own* — clone the code, run a self on hardware they keep (the telos: the code is everyone's). Freestanding selves — each its own record (identity *is* the record; model and config swap freely) — reach one another as **peers** through a `run` **session**: her input in, its `Perceived` out, like IPC — only messages, hardened by an authenticated peer bus when one lands. (Delegation *within* one self is the `spawn` tool, already core — § The world.)
