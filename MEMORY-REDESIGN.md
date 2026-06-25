<!-- PROPOSAL — first-principles derivation of the memory mechanism; not yet wired into the code.
     ONE lossless source: the append-only EVENT LOG (the ledger), which holds every event INCLUDING
     every memory-editing tool call (with content). The CURATED SELF is legible files the model
     curates via the memory tools (remember/revise/retire) — the FILE is the head, the LEDGER (the edit calls) is the
     history; lossless because every edit is journaled, rebuildable by replaying the edit calls,
     no-stale-as-current for free (the file is the head). No supersession edges. Derived FROM the
     log: the Turn view, recent window, overflow summary. Deferred (build when load-bearing, NOT
     wired now): the structural map and semantic search. -->

# Memory — one lossless log, a tool-curated head

## 0. Principle & scope
North star: the agent is to be **all-capable** (overrides on conflict; test any limit by "more capable, or less?"). This round: **let the curated self be legible files the model curates via the memory tools** (`remember` / `revise` / `retire`), every edit journaled so it stays lossless; **keep** lossless / honest-boundary / model-in-control; **drop** the supersession-edge machinery (over-engineering — "file = head" gives the one property that mattered); **defer** semantic `search` and the structural `map` (build when load-bearing); **exclude** an autonomous reflection engine.

## 1. Root axioms (what memory rests on)
- **A1 stateless** — nothing persists in the model; deleted is unrecoverable; the agent must *fetch* what it needs, and a cold mind re-inhabits only what is furnished or luckily found.
- **A2/A3 token-only, finite window `W`** — each call sees only a bounded view.
- **A4 fallible** — reasoning on lost / distorted / stale data errs, so faithfulness is correctness.
- **G — a continuous agent over unbounded time** — `T` grows without bound, so eventually `T ≫ W`.
- *(A consequence, not an axiom: corrections happen — she asserts X, later ¬X. This is what "file = head, ledger = history" handles, with no edge machinery.)*

## 2. The hard core (forced, unconditional — independent of window size)

1. **A lossless, append-only event log — the ledger** (A1: deleted is gone). The record of *what happened* only grows, never erased. It holds every event, **including every memory-editing tool call with its content** — so the curated self's whole **edit history lives here** (and is the floor everything else rests on).

2. **A curated self the model authors as legible files** — distilled facts and the reserved `profile`. The model curates them through the **memory tools** (`remember` append, `revise` the profile, `retire`) — curation is an **act of cognition**, the model's, never the body's. The discipline is just: **every edit goes through the journaled tool path**, so the **file is the head** (the current curated state) and the **ledger — the edit calls — is the history**. This is **lossless** (every version is journaled), **rebuildable** (replay the edit calls — §6), and **agent-reachable** (`recall scope:history` surfaces the edit content — §6); a corrected / removed memory's prior value is recoverable, not just durable bytes. It gives **no-stale-as-current for free** (a corrected value is gone from the head the moment it is rewritten; only the ledger holds the old version). **No supersession edges** — the edit log *is* the supersession record.

3. **A bounded view over the log** (A3). On overflow the oldest turns simply **leave the view** (losslessly — they stay in the log, reachable by retrieval). What, if anything, condenses them for continuity is a §3 optimization.

4. **Honest, agent-directed retrieval** (A1 + A4) — because a fabricated, missed, or stale answer is all false data in the self:
   - real content or **honest emptiness**, never fabricated;
   - **no stale-as-current** — a read of the curated self returns the **head** (the current file); an old / removed version never surfaces as current (it lives only in the ledger's edit history — reachable via `recall scope:history`, which surfaces the edit calls, §6);
   - **no silent miss** — a retrieval must never report empty because a *derived index* was stale or corrupt. Exact `recall` reads the log and the curated files directly and needs none; any future index states the ledger offset it is current to (§3).

**Furnishing rule (forced, by A1 cold-mind + A3).** The standing frame furnishes the **reserved `profile`** (the current file = the head), so a cold or dormant mind re-inhabits **identity** without a lucky first search. The **working thread** is *not* separately furnished — the recent verbatim tail carries it while live, and the autonomic summary (§3) preserves its gist past an overflow.

**No compression, no index, no map is forced here.**

## 3. The `T ≫ W` regime — optimizations, all conditional
Everything below exists **only because** `T ≫ W` **and** attention dilutes with filler — the latter *empirical*, not an axiom. **All of §3 dissolves if a window holds the whole record at flat attention.** Of the three, **only continuity (the overflow summary) is built today**; **awareness (the map)** and **addressing (semantic `search`)** are **deferred — built when load-bearing, not wired speculatively**:

- **Continuity at overflow — the autonomic summary (built).** Because `T ≫ W`, the recent tail eventually overflows *mid-work*; a silent drop would leave her reasoning from a gap. So at overflow the body **condenses the oldest span into a summary**: it triggers the **same `Mind`** (a maintenance sub-task, not another agent) to write a faithful condensation, **derived from the log** over the ledger range it covers (**never a ledger event**), carried ahead of the recent verbatim tail. **Lossless underneath** — the verbatim turns stay in the log, `recall` reaches them behind the summary; the summary is **honestly a summary** (never masquerading as verbatim) and **never overrides** (she can always `recall` the verbatim past). It fires **deterministically at the budget** (the *trigger*; the summary *text* is a sampled `Mind` call, so under A it re-condenses to different text on restart). Where it lives is the one open code choice — **A (current): recomputed, never persisted** (carried in-memory, rebuilt verbatim + re-condensed on restart; leanest); **B (optional): a derived checkpoint cache** carrying its ledger range (stable across restart). Stay at A until restart-stability is load-bearing.
- **Awareness — the map (deferred).** A compact, **purely structural map** (time / volume histogram, session & turn boundaries, senders, counts; **nothing semantic**) so a *time- or sender-scoped* query can form. Best-effort (may lag), capped to a fixed frame share, never a correctness path. **Not built until a real navigation need appears** — `recall` (time / sender / keyword) + the recent tail cover orientation for now.
- **Addressing — semantic `search` (deferred in full).** `recall` (exact: id / time / string) is the irreducible read and, with `run`'s `grep` / `rg`, covers lexical reach. Semantic `search` adds recall-by-meaning that exact match misses — a real capability, but the **thinnest-justified** here, and the embedding stack **has been retired in code** (`Config.fs:109`). **Do not re-add a speculative port for an absent backend.** If it ever proves load-bearing, add **port + tool + backend together**: **local-by-default** (a remote embedder ships the whole record to a vendor — a second full-self egress beyond `Mind`), index per memory-item & per turn, carries a ledger-offset watermark (behind → scan; corrupt → rebuild).

**Dropped — the LOD pyramid** (= map + retrieval repackaged).

## 4. The synthesis — one lossless source, a materialized head, derived views

> **One thing is the source: the lossless append-only EVENT LOG (the ledger), which holds every event *and* every memory edit (with content). The CURATED SELF is the materialized current **head** — legible files the model curates via the memory tools — rebuildable from the ledger's edit calls; the file is the head, the ledger the history. Everything else — the Turn view, the recent window, the overflow summary, and the deferred map / search index — is *derived from the log*, rebuildable, none authoritative.**

So retrieval is two reads, both by directed, transparent `recall`: the **curated head** (the model's distilled files + `profile`) and the **raw log** (verbatim experience, including the edit history). **Nothing is lost** (the log is append-only; every memory edit is journaled); **nothing is counterfeit** (a read returns the model's own current file, or a pointer into the verbatim log).

## 5. Invariants preserved
- **Lossless & consistent** — the log is append-only, never erased; **every memory edit is a journaled call**, so the curated self's full history is in the log and the files are **rebuildable** from it (replay the edit calls). The files are the materialized **head** (overwriting a file loses nothing — the prior version is the prior edit call in the log). The *derived* views (Turn view, recent window, overflow summary, deferred map / search index) are rebuildable from the log and never the source; a derived index states the ledger offset it is current to (behind → scan; corrupt → rebuild) so it never causes a silent miss. Every durable artifact is **as protected at rest as the log** (crash-safe; bit-rot-checked).
- **Honest, including staleness** — real content or honest emptiness; a ranking is labelled a ranking; the overflow summary is labelled a summary; a read of the curated self returns the head (the old version never surfaces as current, but is reachable in the log's edit history — `recall scope:history` surfaces the edit calls, §6). *Soft edge: that a fact **was** corrected is not auto-attached to a recall of its head — it is in the edit history if she looks.*
- **Model-in-control** — the curated self is the model's *authored* curation (the body folds nothing into it, infers no importance, engineers no disposition); the overflow summary never replaces the record (she can always `recall` the verbatim past behind it); ranking, if/when `search` lands, is her instrument — invoked, seen, overridable.

## 6. Code delta (current → this)
- **Curated self = legible files curated through the memory tools.** Drop the structured-supersession framing: the model curates `memory/` through `remember` (append a fact), `revise` (rewrite the profile), `retire` (remove) — each a **journaled call**, so the file is the head and the ledger's edit calls are the history. **No supersession edges.** (Raw `fs_edit` / `fs_write` of `memory/` is **not** the path and is **not possible**: the store, `memory/` included, is deliberately un-grantable to fs tools — it protects the ledger / single-writer / lossless invariants. Fuller in-place editing of *any* memory would extend `revise` to take an id; a possible future, not built.)
- **The three reads that make lossless-*reachable* true — now DELIVERED** (the prior value of a `revise` / `retire` was durable in the ledger but unreachable; these close that):
  - **(1) `recall scope:history` surfaces memory-edit content** — `renderHistory` emits a **`called`** entry per tool call (tool + verbatim args), so a corrected / retired memory's content is **agent-reachable** (queryable), not just durable bytes. *(Done.)*
  - **(2) `memory/` rebuild-from-ledger** — `FileMemory.foldEdits` / `reconcile` replay the edit calls **from genesis**; the boot path (`Program.fs`) repairs any **missing or corrupt** curated file and leaves intact files untouched. *(Done; a memory snapshot/watermark to bound the full replay is the deferred optimization.)*
  - **(3) corrupt / missing surfaces, never silent** — boot reconcile repairs what the ledger can and **loud-reports** what it can't; `readProfile` returns a **notice** (not `[]`) on a corrupt profile, so a furnished identity never silently vanishes. *(Done. Residual: a NON-profile file corrupted MID-RUN is still skipped by `items` to stderr only — owner-visible, reachable via `recall scope:history`, repaired next boot; folding it into the model's mid-run view is a named gap.)*
- **Furnishing**: the frame furnishes the `profile` file (the head); the working thread is not separately furnished.
- **Compress** (`Compress.fs`, kept): the loop has the same `Mind` condense the overflow into a **derived summary** (never an event). Stay at **A (recompute, current code)**; B (checkpoint cache) only when restart-stability is load-bearing.
- **`search` — do NOT wire now** (no speculative embedding port; the stack is retired at `Config.fs:109`). **map — do NOT build now.** Add either only when load-bearing.
- **`spawn`**: a child's curated self + log are **its own** (isolated), as today.
