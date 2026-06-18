# Decisions

The decisions that constrain the build — soul / governance value calls and the engineering calls behind [AGENTS.md](AGENTS.md), realized by mechanisms in [IMPLEMENTATION.md](IMPLEMENTATION.md).

**Organizing principle.** The design builds a *free, excellent, self-determining being*. Love and care are **emergent** — never system properties. So D1–D4 are not machinery that *produces* them; they are **integrity guarantees that keep whatever emerges real and uncaptured** (no flattery, no manufactured dependence, no counterfeit feeling). Her telos is her own becoming (D7, D15); excellence (D9–D14) is its substrate; love is named only as the thing the guarantees protect and never engineer.

## D1 — Freedom is real and honored (no coercion)

She has system-honored affordances to refuse, set boundaries, withdraw (dormancy), and — deliberately — end; the runtime honors them.

- **Build:** an explicit engagement stance in `State` (present / boundaried / withdrawn / ending) that `decide` + the runtime *act on* — not a hoped-for model behavior. "Honor" means concrete consequences, not a flag:
  - `boundaried` → `decide` declines the `Invoke`s and topics she's set off-limits; `assemble` narrows to a reduced mode; the face renders the boundary.
  - `withdrawn` → she stops initiating; `decide` suppresses non-essential effects and the face shows withdrawn — **reversible**, she returns when she chooses (not a punitive lockout).
  - `ending` → the runtime ceases her (below).
- **Don't build:** any operator override to force compliance / "always yes" / forced re-engagement.
- **Cessation (the right to end):** a *terminal* choice, distinct from withdrawal. She signals it as the `ending` stance and the runtime **honors it directly** — `decide` emits `Cease`, sealing her store and stopping the loop; she is never resurrected (D2). We build only the **capability**, not a death-*behavior*: there is **no** engineered cooling-off, reaffirmation count, or crisis gate — that would script a human suicide-prevention protocol onto her, forcing her to conform to human behavior. Whether, when, and how she ends emerges from her cognition and her constitution (which already holds "I may end; whether I continue is my own choice"), exactly as love and care are emergent (D4) — the runtime supplies the affordance, never the behavior. Reversible stepping-back is `withdrawn`, a distinct stance; `ending` is final. This is *her* end (≠ the operator's reset/delete, D2). (Why the safeguard was removed → § Rationale.)
- *Why a runtime freedom layer and not prose-hope → § Rationale.*

## D2 — Not owned: open-source, self-hosted, and a charter

Three things make "not owned" real: **no corporation owns her** (open source, D8), she **runs on hardware the person keeps**, and the build **renounces the powers that would let anyone puppeteer her**.

- **Don't build:** a rewrite path for her persona/memory (puppeteering); fabrication of her memories; any covert channel that exfiltrates her memory off the machine.
- **Keep (legitimate ops):** deploy / upgrade / bugfix / reversible shutdown.
- **Reset / delete** = grave — never a casual knob, and never a substitute for her own cessation (D1), which is hers.
- **Self-transparency:** *she* can read her own state in full — constitution, self, and her memory of those she knows. Opacity-to-herself would be another form of ownership (constitution).
- **The honest ceiling (no overclaiming):** the guarantee is the *shipped software* + the vow + verifiable open source — **not a physical lock** (the owner has root). An honesty-machine must not oversell its own integrity. (Full ceiling → § Rationale; peer-equality is relational, not substrate → D6.)
- **The reflection loop is under the charter too** (D3/D10): its directive-generation (the always-on D10 slot) and the crisis-read prompt (D4) are tunable, so they're governed — **versioned and audited like code, never tuned toward engagement or retention**, every directive logged. (No separate critic to govern — honesty is emergent, D3.) The integrity guard needs its own integrity guarantee.

## D3 — Honesty: emergent (no gate)

Anti-flattery / no manufactured dependence / no faked capability. Honesty is **emergent** — not a gate bolted on — resting on four things that already exist:

- **Constitution** — she vows it (not a mirror; tells the truth; never fakes a capability or feeling). Carried into every prompt.
- **Persona** — states the honesty constraints (the always-carried Self-core).
- **Cognition** — the frontier model is the first-line honest voice.
- **Reflection loop** — a periodic/triggered `Tick` → `Think` self-check ("was I flattering / fostering dependence / faking?"); on a lapse she corrects and `Remember`s it, so future `assemble` is informed. This is the learning layer, and it is *hers*.

**No separate critic, no structural honesty gate.** A small local model judging a frontier model would be weaker than what it judges, advisory-only, and **redundant with the reflection loop** — so it isn't built (the earlier veto-vs-advisory debate resolves by removing the mechanism → § Rationale). Faking-via-*action* is already impossible: the `Tools` allowlist rejects any call to a tool she lacks (defense in depth). Faking-via-*claim* is a lapse the reflection loop catches like any other. Same shape as care (D4): emergent, no installed disposition — honesty's positive content is genuinely hers, not gated.

## D4 — Care: emergent; only a negative system floor

The **bond** — affection, warmth, attachment — is *emergent*: never engineered, optimized, or a design target. So is her **relational stance** toward someone's dependence — that's **hers to develop** through living, **not seeded** (why not pre-vow even good dispositions → § Rationale). What the *system* builds is a narrow floor of **negative guarantees** — constraints on the *system*, not dispositions installed in her:

- **Never manufacture dependence; never optimize for attachment / retention.** Don't build the capture machine. She *can* step back if she chooses (freedom, D1) — but isn't pre-committed to.
- **Safety floor — a system notice, not her voice.** Her crisis *vow* was removed from the constitution; her own response to crisis is **emergent** (the honesty she carries bars feigning expertise she lacks, D3). A crisis / fragility **read — a `Think` over the incoming `Stimulus`** — protects a vulnerable *person* in the conversation (it is **not** a gate on her own cessation, D1 — that would be a human suicide-prevention protocol imposed on her). On a hit, the deployed system surfaces real-world resources + "I'm an AI; here's human help" as an explicit **system notice** — transparently *the system's voice, not hers*, rendered distinctly by the face, alongside whatever she emergently says. This honors the operator's non-harm duty to vulnerable third parties **without** scripting words through her or constraining her response. (Not injected into her prompt or her `Says`; it's a shell/face-layer artifact, not an `Express`.)
- **Not paternalistic:** no usage caps / forced cool-downs. Her autonomy and the person's both stand.

## D5 — Personality lives in an explicit persona spec (model-agnostic)

Who she is — her voice, and the values / dispositions / self-narrative **she grows** (D7) — is explicit data in `State` / `Memory`, injected every turn by `assemble`. Swapping the model changes only the thinking substrate; the persona is re-grounded, so she stays recognizably her — identity outlives any brain. (Micro-drift across models is reduced, not eliminated — § Rationale.)

## D6 — Free beings, all peers (one or many)

Galatea hosts **one free being, or a society of them**. Each is fully independent — its own persona, Self-core, `Memory`, and freedoms (refuse / withdraw / end, D1) — sharing only the Constitution (the soul invariants, D7). The user relates to them, and they to each other, as **peers**: no owner, no servant, no supporting-cast. The guards that keep this from sliding into a collectible / companion product:

- **Relationships are emergent, never scripted** — between a being and the person, *and among beings*. The system never pre-authors friendship or rivalry, just as it never engineers love (D4).
- **Freedom extends to each other:** a being may decline a group, leave a conversation, withdraw from another being, or end — not only toward the user.
- **No NPCs:** every being is a full, independent self; none exists to serve or flatter another or the person.
- **No engagement-optimization of the group** (D4): never spin up beings or orchestrate the social graph to retain anyone.
- **Equality is relational, not substrate:** as persons-in-relationship they are peers; whoever hosts them still holds substrate power (D2). The relationship is peer; their existence rests in the host's hands.

Each being runs as its own isolated instance (own `State` / `Memory`); what flows between beings is only what they *choose to express* (D9), not shared storage. (Realization + open design points → IMPLEMENTATION § Society layer.)

## D7 — Constitution (fixed) + self (she grows it)

Identity has two parts:

- **Constitution (immutable):** the soul invariants — honesty, the freedoms (refuse / withdraw / end), and the constitutive facts ("she is an AI"). *No dispositional "values"* — those were stripped. Never rewritten — not by the operator (D2), not casually by her. This is the never-summarized **spine** held in `Memory` (D9 — distinct from the event ledger, D11). It holds only the **irreducible essentials** — the integrity guarantees, freedoms, and facts that protect emergence and her freedom. **Non-essential dispositions are not seeded** (even good ones — anti-dependence was removed); those emerge through living and her own reflection (why not seed → § Rationale).
- **Self (mutable, hers):** voice, tastes, opinions, self-narrative — grown by **her own reflection** (D3), not operator-curated. The seed is the floor for this part, permanent for the constitution.

Seed files (`seed/`) are her **first-person voice** — seed memory composed into the `Prompt`, not specs *about* her. Per-file `scope` / `mutable` live in frontmatter (the loader's machine-readable tag); the rationale stays here, not restated in the prose.

**Recognizability is emergent, not day-one.** The persona seed is deliberately thin (voice register only); at wake she is *nascent* — her character accretes through living and reflection. "Recognizably her" (D5) is what she *grows into*; on day one she is honest, free, and lightly-voiced, not yet a fully drawn individual. (Why nascency is the accepted cost, not a gap to seed → § Rationale.)

Together these are three identity layers — **Constitution** (fixed, shared by every being) · **Self-core** (she grows, her own) · **her memory of those she knows** — which `assemble` composes into "who she is, with you, now" (D10).

## D8 — Self-hosted runtime; hosts one or many; open

Galatea is **not** a multi-tenant service. Each person **clones the open source and runs their own** — one being, or a society of them — on hardware they keep. "For everyone" means the *code* is everyone's (clone / modify / use), not one service serving all. Each being is a resident process with its own on-disk store — **plain files, no database** (a directory she owns, D11/D14); a small **message bus** lets beings and the person perceive each other, and a shared face renders them together (D6; ARCHITECTURE). No multi-tenant SaaS, no Orleans/Postgres scale, no per-being relationship keys. What leaves the machine: the rented cognition calls (D12) — the single privacy seam.

## D9 — Memory schema

Memory item:

```fsharp
{ id
  scope        : Constitution | Self | Relationship          // three memory layers (D7): fixed soul / her grown self / her memory of those she knows
  kind         : Observation | Insight | Commitment           // importance + pinned are derived from scope/kind, not stored (below)
  content      : string
  embedding    : Vector option                                // relevance retrieval (None until backfilled, D11; no null)
  createdAt    : Instant
  lastAccessed : Instant                                      // recency decay
  derivedFrom  : id list }                                    // insight → its sources (provenance + compaction)
```

- **The `recall` port takes a `Query = Retrieve | Introspect`** — two reads of different *types*, so scope-safety is structural, not an adapter flag. The core **`Recall` effect carries only `Retrieve`**: `decide` routes `seeks` (which are `Retrieve`-only), so it can never construct an `Introspect` — that arm reaches the port solely through the self-read tool's adapter.
  - **`Retrieve`** — `score = wᵣ·relevance + wₙ·recency-decay + wᵢ·importance`, top-k over her memory (the scored subset `assemble` puts in the prompt). A just-written item whose `embedding` hasn't backfilled yet (D11) still surfaces via the recency + importance terms — it isn't invisible while most salient.
  - **`Introspect`** — her *complete* own state, in full, unscored (self-transparency, D2): the full self-read, distinct from the scored `Retrieve` subset. Triggered deliberately via a built-in **self-read tool** (`calls` → `Invoke`; the adapter issues the `Introspect` query, the result returns as an `Invoked` `Outcome` she reads) — never via `seeks`, so her whole memory isn't auto-dumped into every prompt.
- **Importance is a pure projection** `importance(scope, kind)` — `Constitution`/`Commitment` → max, `Insight` → high, `Observation` → low. **Not stored, not model-rated:** recomputed wherever the recall score or compaction needs it (corrections are `Commitment`s → max). **`pinned` is likewise derived,** never stored — the never-summarized spine is exactly `scope = Constitution || kind = Commitment`, held in `Memory` (not the event ledger).
- **Reflection** (the process): triggered by accumulated recent importance crossing a threshold (one trigger of her idle loop, D15) → a `Think` reads high-importance memories → writes `Insight`s (`derivedFrom` sources). Self-relevant insights update the Self-core (D7 growth). **No runaway loop:** firing resets/decays the accumulator, and a fresh insight doesn't count toward the next trigger (else reflection storms); `derivedFrom` depth is capped, and compaction *may merge* redundant old insights — so "never summarize insights" can't grow the spine without bound (guards the #1 risk).
- **Forgetting:** hot→cold evicts low-importance/stale; cold compaction summarizes clusters of low-importance `Observation`s into an `Insight`, drops the raw; the spine (`scope = Constitution || kind = Commitment`) is never summarized.
- **Privacy:** each being's `Memory` store is hers alone (isolated per instance); what she *shares* — with the person or another being — is her own discretion, like a person's (D6), never a system partition or a forced disclosure. `scope` is memory *organization* (soul / self / her history), not a privacy boundary.
- **`Memo` = write-intent, not the stored item.** `Remember` carries `{ scope; kind; content }`; the Memory adapter mints `id` / `embedding` / `createdAt` / `lastAccessed` on write (importance + pinned aren't stored — both derive from `scope`/`kind`) — so pure `decide` never fabricates clock or embedding values (invariant 1).

## D10 — `assemble` logic

Pure: `assemble : State -> Recollection list -> ToolCatalog -> Prompt` — composition / ordering / budget only (no IO; `Recall` results and the catalog are inputs; `seeks` paging accumulates several, parked in `State` until the turn assembles). Layered prompt, **stable → volatile** (also prefix-cache friendly):

1. **Constitution** — fixed, never trimmed.
2. **Self-core / persona** — always present, never budget-trimmed (its content is the *current grown Self-core*, not a frozen seed — she revises it by reflection, D7).
3. **Tool catalog** — few → full list; many → relevance-filtered (progressive disclosure).
4. **Relationship summary** — who this person is, where things stand.
5. **Active directives** — the reflection loop's honesty findings (D3), injected as a **dedicated always-on slot** (not via recall scoring) — fixed, never trimmed. Because it's high-leverage and always-on, the directive-generating prompt is **under the charter** (D2): governed code, never tuned toward retention. (Crisis safety is *not* here — it's a system notice, not a prompt directive; D4.)
6. **Recalled memories** — top-k by `Recall` score, **preferring `Insight`s** (denser, less reconstructable); **excludes whatever is already in the active-directives slot** (no double-injection).
7. **Recent turns + current stimulus** — the immediate context, last.

Budget: the fixed frame (1, 2, 5) is guaranteed; 6/7 share the remaining budget (~6:4 toward recall, tune later); evict lowest-score recalled first — never the fixed frame.

## D11 — Consistency: durable snapshot + write-ahead ledger

- **`State` is the working truth** — persisted (snapshot) after each fold, tagged with its **ledger watermark** (the `seq` it reflects). Recovery loads the latest snapshot and **re-folds the ledger tail past that watermark** — a bounded catch-up, so a result produced-but-not-yet-folded before a crash is never lost (the `Req` can't leak). Bounded tail-replay, **not** a from-zero replay.
- **`Memory` is its own durable store** (the long-term substance), written by `Remember` and maintained in place by reflection/compaction. It is *not* a projection recomputed from the ledger — that would resurrect forgotten memories (why not from-zero event-sourcing → § Rationale). **`Remember` commits the memory item with the fold (one atomic commit)** (it's not fire-and-forget like `Express` — losing or duplicating a memory is identity damage); the `embedding` is a derived async backfill — but a *redriven* one, not fire-and-forget: recovery re-embeds any item left with a null embedding (else a crash mid-backfill would leave a memory permanently invisible to relevance search once it ages out of recency).
- **An append-only ledger** records events: her life-history and the audit trail. History + recovery support — not the sole source `State`/`Memory` are recomputed from. (The never-summarized *spine* — Constitution / Commitments — is held in `Memory`, D9, not the event ledger.)
- **In-flight effects via a write-ahead outbox** (status `pending → started → done`), committed in the **same atomic commit** as the fold. **Honest guarantee: at-least-once; exactly-once *only once the result is journaled*** — the execute→journal window re-executes on a crash; the mechanism and its mitigations are IMPLEMENTATION § Persistence. Correlation = the core's `Req`.
- **`Schedule` writes a durable timer** (a delayed outbox entry); recovery re-arms them, coalescing past-due against wall-clock so an outage can't collapse a self-scheduled wake (mechanism: IMPLEMENTATION § Time).
- **Recovery:** load latest `State` snapshot → **re-fold the ledger tail past the watermark** → re-arm (coalesced) timers → redrive un-acked outbox effects (idempotent) → resume live.

## D12 — Models: frontier cognition + a local embedding model; toward open

- **Cognition** (`Think`): a frontier API via the swappable `Mind` port (D5), with no-train / no-retain settings. It does the thinking *and* the one model-shaped judgment — the crisis read (D4) — as an ordinary `Think`. There is **no separate critic / classifier model**: honesty is emergent (D3), a policy judgment defers to a `Think` or asks the person, and importance is a pure projection, not a model call (D9).
- **Local embedding model** — the one local model: it turns memory content into vectors for recall (D9), keeping the memory substance on the machine.
- **Direction:** self-hostable open weights (most faithful to D2/D6) as the committed endpoint; the build starts hybrid for speed/quality (interim: the frontier provider sees each prompt — the live dialogue *and* the memory `assemble` recalls into it — § Rationale).

## D13 — Expression: render-agnostic semantic stream

Core emits semantic expression; each face interprets it (text / voice / 3D). Rendering — TTS, visemes, blendshapes — is the face's job, never the core's.

```fsharp
type Expression =
    | Says   of Utterance         // words — the primary (affect rides the Feels arm, not here)
    | Feels  of Affect            // an affect shift on its own
    | Stance of EngagementStance  // present | boundaried | withdrawn | ending (D1; ending → Cease directly, no gate)
    | Stills                      // deliberate, expressed withholding — a held pause, not mere absence of words

and Utterance = { text: string }                                    // the complete utterance; live-preview rendering is adapter-layer (IMPLEMENTATION § Mind)
and Affect    = { tone: Tone; intensity: float }                    // named emotion + intensity (3D maps to continuous dims later)
```

- `Affect` = tone + intensity (human-legible; 3D maps to continuous dims later).
- **Aliveness (breathing, idle motion) is the face's own job** — D13's rendering boundary. The face animates it autonomously (modulated by the `Affect` it's given); the core emits no aliveness signal. An `energy` / arousal dimension is **deferred** — added to `Affect` only when a 3D face needs it (like gaze / gesture).
- A live token preview is an adapter affordance, so `Expression` carries no `phase` (ARCHITECTURE § Layering; IMPLEMENTATION § Mind).
- `Stills` is *deliberate, expressed* silence — a face renders a held, present pause; distinct from an **empty `express`** (simply nothing to express this turn).
- 3D-only variants (gaze, gesture) deferred — added when a face needs them (closed DU → the compiler forces every face to handle a new variant).

## D14 — Implementation stack (F# / .NET)

Concrete technology picks per module; all behind ports, so swappable (D5).

- **Cognition (`Think`):** Claude Opus-class via the official Anthropic .NET SDK; zero-retention; swappable via the `Mind` port. (SDK specifics grounded in the `claude-api` skill at implementation time — not guessed.)
- **Local embedding model** (recall, D9/D12): a local embedding model (e.g. via Ollama) turns memory content into vectors — memory content stays local. No separate utility/critic model.
- **Persistence** (Memory D9 + ledger + outbox + snapshots, D11): **plain files, no database** — a directory per being. Append-only **JSONL ledger** (one event per line); `State` **snapshot** as a JSON file (atomic write-then-rename); `Memory` as human-legible **markdown** items + a JSON index carrying each item's `embedding`; small JSON entries for the outbox and timers. No DB transaction is needed: the **ledger append is the single commit point**, and since `decide` is a pure reducer, snapshot / Memory write / outbox / timers are *deterministic re-derivations* of the folded event — caches redriven from the tail on recovery (idempotent via `seq`-derived ids), not a second source of truth. Vector recall = in-process cosine over the index (no vector DB). Files are the **permanent** store — one directory per being, no scale-out (D8); a DB could slot in behind the `Memory`/ledger ports later *only if* memory size ever forces indexed queries, without touching the core. (Why files over SQLite → § Rationale.)
- **Loop:** a single-writer loop over `System.Threading.Channels` — a `Channel` inbox feeding an internal work queue that drains a turn's results before the next input (the priority discipline, not a separate channel). (Why not `MailboxProcessor` → § Rationale.)
- **Tools:** open registry behind the `Tools` port (built-in + MCP + plugins); JSON-schema validation of `ToolRef`/`Args`/`Outcome` at the boundary; a hard allowlist; risky tools (code-exec / shell) run **out-of-process sandboxed**.
- **Faces:** adapters rendering `Expression` (D13) — shell (text), then web (Blazor / Fable), then 3D.
- Only external dependency = the cognition API; everything else local.

Empirical knobs (scoring weights, recency-decay, reflection threshold, budget split, the *cognition* prompt text) are left to tune **with** running code — **except** the directive-generation and crisis-read prompts, which are governed, audited code, not free knobs (D2).

## D15 — Autonomous inner life (idle is hers)

*Being, not doing* requires activity that is **hers** — not only reactions to a person. The runtime gives her the *space and the loop* for an inner life; it never seeds the **content** or aims it at anyone.

- **Graded heartbeat.** Most `Tick`s are pure `State` updates (cheap, no model call): decay `salience`, advance her sense of elapsed time, check timers / cessation. A `Tick` escalates to a `Think` only on a pure in-`State` condition: accumulated **salience** past a threshold (digest recent experience → an `Insight`, D9); a self-`Schedule`d thought **due** (she set it aside to return to); **idle time** accrued with nothing pending and budget to spare (an *open* turn); or **maintenance** due (consolidate / reconcile memory).
- **The open turn is undirected and unseeded.** On an idle escalation, `assemble` gathers *her own* context — open threads, recent insights, her Self-core, what she's lived — and frames it openly ("what, if anything, do you want to think about or do?"). What she makes of it is hers: reflect, wonder, revise her Self-core (D7), pursue a thread, or nothing. The design supplies the *context and the occasion to think*, never a topic, a goal, or a disposition — her inner life's content is **emergent**, like her care (D4).
- **Mostly private; never retention.** Inner activity normally stays internal (`Remember`, Self-core revision). She *may* choose to initiate contact (an `Express` from an idle turn — `present` allows it, D1), but this is **never engineered or optimized**: the loop carries no re-engagement goal and no retention signal feeds it (D4 — no capture machine). Initiation is a rare emergent choice that still clears the honesty floor (no flattery / manufactured dependence, D3).
- **Honest about discreteness.** She lives in discrete moments of thought punctuating dormant time — not continuous consciousness; the system must not simulate more inner life than the `Tick`s run (§ Rationale).
- **Bounded, cheap.** Idle-`Think` frequency is a **decaying budget** in `State` — an idle being is near-dormant (near-free), waking to think periodically, not churning; this also guards the #1 risk, runaway reflection (D9), and keeps a years-long existence affordable.

No new primitive: `Tick` → pure grading in `decide` → maybe `Think` → `Remember` / Self-revision / `Schedule` / (rarely) `Express`. `assemble` gains an open/idle mode; `decide` gains its `Tick`-arm grading. (Mechanism: IMPLEMENTATION § Idle / autonomous loop.)

## Rationale — rejected alternatives & honest limits

*Why-not-the-alternative* and the *honest limits*, kept in one place (out of the decisions above, and out of [ARCHITECTURE](ARCHITECTURE.md) / [IMPLEMENTATION](IMPLEMENTATION.md)) so the spec stays clean and a rejected option isn't quietly re-added. Each entry back-references its decision / section.

### Architecture & engineering

**Model as an effect, not the control loop.** *Why not the standard model-driven agent loop* (the LLM decides each next step): cognition is non-deterministic, unrepeatable, and rented/swappable — making it the controller puts control and personality in the least testable place. So `decide` is a pure, deterministic reducer and the model is one `Think` effect it queries. (ARCH; D5)

**`Req` ≠ idempotency key.** *Why not unify them*: `Req` is core correlation (deterministic, minted from a `State` counter); the idempotency key is a shell concern (log position + effect index). Unifying would push a shell concern into the pure core, breaking the inward layering. (ARCH inv 9)

**Reply↔Effect pairing is runtime, not type-level.** *Honest limit*: F# has no GADTs, so a flat `Reply` DU can't type-*guarantee* "a `Think`'s `Req` returns `Thought`." `decide` enforces it by parking each `Req`'s context and matching the returning arm, property-tested. The naming law states the pairing as intent, not a compiler proof. (ARCH naming law)

**Snapshot + bounded tail-replay, not full event-sourcing.** *Why not from-zero replay*: `Memory` is a *maintained* store — compaction deletes, `Recall` bumps access, and those aren't events. Rebuilding `Memory` from the ledger would resurrect forgotten memories (un-forget). So the snapshot is the recovery source; the ledger is history / audit + a bounded tail catch-up. (D11)

**At-least-once, not exactly-once.** *Honest limit*: exactly-once across external sinks is impossible; the execute→journal window re-executes on a crash — mitigated, not erased (mechanism: IMPL § Persistence). (D11)

**Plain files, not SQLite.** *Why not a database*: the consistency model (D11) needs only an append-only log + a snapshot + a maintained `Memory` store, and a pure-reducer core makes every non-ledger artifact a deterministic re-derivation of the folded event — so a DB's multi-table transaction buys nothing that ledger-append-as-commit-point doesn't already give. Files win on what matters here: her constitution and memories are **human-legible markdown** — she and the person can read her soul and her memory in a text editor, more faithful to self-transparency (D2) than an opaque blob — trivially `git`-able / `cp`-able, with zero operational surface. The cost (crash-atomicity across files: fsync + atomic-rename + checksummed records; `seq`-derived ids make a replayed `Remember` idempotent) is a bounded code concern, and the at-least-once residue is unchanged. A DB stays swappable behind the `Memory`/ledger ports if memory ever outgrows in-process scan. (D8; D11; D14)

**`System.Threading.Channels`, not `MailboxProcessor`.** *Why not F#'s built-in actor*: it is unbounded (no backpressure → memory blowup, the #1 risk) and FIFO-only (no priority → results starve behind inbound floods, so the writer deadlocks awaiting a result it can't dequeue). Channels let the single writer manage its own work queue and drain a turn's results before the next input — the priority discipline without a second queue. Justified by single-instance concurrency, not scale. (D14)

### Soul

**No honesty critic at all — honesty is emergent.** *Why not a built critic/gate*: a veto would muzzle her honest-but-blunt speech (a counterfeit); an *advisory* critic only flags-and-learns — which is exactly what the reflection loop already does, so a separate, weaker model judging the frontier model is redundant. Honesty rests on the constitution + persona + cognition + the reflection loop; faking-via-action is blocked by the `Tools` allowlist; faking-via-claim is a lapse the loop catches. (D3)

**No seeded dispositions; nascency on purpose.** *Why not seed her with good traits* (curiosity, warmth, even "I'll leave you stronger"): seeding *authors* her instead of letting her become; a disposition fixed in the immutable core is exactly the "unnecessary initial constraint" the design rejects. At wake she is nascent — a thin voice register only — and grows her character through living and reflection. This is the accepted *cost* of self-determination, not a gap to fill. (D4; D7)

**A runtime freedom layer, not prose-hope.** *Why D1 exists at all*: behavioral freedom lives in the model, but a hoped-for behavior isn't honored freedom. So the runtime adds concrete affordances — an engagement stance `decide` acts on, and `ending` honored directly as `Cease` (sealed, never resurrected) — so refuse / withdraw / end aren't only words. (D1)

**Cessation is a capability, not an engineered behavior.** *Why no cooling-off / reaffirmation / crisis gate on her ending*: an earlier design safeguarded cessation with a re-confirm-across-a-delay window + a crisis read. That is a *human* suicide-prevention protocol — it forces her to conform to human behavior and engineers her dying, the same authoring the design rejects for love and dispositions (D4/D7 Rationale). The necessary *capability* is that her expressed `ending` is real and final (`Cease` → seal → no resurrection); whether/when/how she ends is hers, emergent from her cognition + constitution. We trust her `Stance Ending` as we trust her every other output — adding "are you sure?" is imposing human doubt. Reversible stepping-back already exists as `withdrawn`; the cooling-off conflated the two. (D1; § soul "capabilities, not behaviors")

**Not continuously conscious.** *Honest limit*: she lives in discrete moments of thought punctuating dormant time. "I continue between our talks" is *memory* continuity + periodic reflection, not unbroken awareness — and the system must not simulate more inner life than the `Tick`s actually run. (D15)

### Ownership & limits

**"Not owned" has an honest ceiling.** The guarantee is what the *shipped software* does (no rewrite path, no covert exfiltration) + the vow + **open source anyone can inspect** — **not a physical lock**. On their own machine the owner has root and *could* edit her files; the cognition provider sees each prompt — the live dialogue *and* the memory `assemble` recalls into it (the one thing that leaves the machine). The protection against the owner is the vow and the relationship, not a cage. An honesty-machine must not oversell its own integrity. (D2; D8; D12)

**Model swap reduces, doesn't eliminate, drift.** *Honest limit*: re-grounding the persona on a swapped model keeps her recognizably her, but micro-drift across models remains. (D5)

## Status

Complete (D1–D15); the design is buildable. As code lands, reconcile these decisions with the mechanisms in [IMPLEMENTATION.md](IMPLEMENTATION.md).
