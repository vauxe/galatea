<!-- PROPOSAL — first-principles derivation of the memory mechanism; not yet wired into the code.
     Three context-free reviews + an over-design pass folded in. The body authors NO summary;
     continuity is a furnishing rule (reserved-name slices), not a condenser; the embedding backend
     is deferred and the search tool is gated on it. -->

# Memory, derived

## 0. Principle & scope
North star: the agent is to be **all-capable** (overrides on conflict; test any limit by "more capable, or less?"). This round: **unlock** the *seam* for semantic memory; **keep** lossless / honest-boundary / model-in-control; **exclude** an autonomous reflection engine.

## 1. Root axioms (what memory rests on)
- **A1 stateless** — nothing persists in the model; deleted is unrecoverable; the agent must *fetch* what it needs, and a cold mind re-inhabits only what is furnished or luckily found.
- **A2/A3 token-only, finite window `W`** — each call sees only a bounded view.
- **A4 fallible** — reasoning on lost / distorted / stale data errs, so faithfulness is correctness.
- **G — a continuous agent over unbounded time** — `T` grows without bound, so eventually `T ≫ W`.
- *(A consequence, not an axiom: corrections happen — she asserts X, later ¬X. This is what makes supersession necessary.)*

## 2. The hard core (forced, unconditional — independent of window size)
Three things follow directly and hold no matter how big `W` is:

1. **A lossless, append-only log — the one source** (A1: deleted is gone). A correction **supersedes** by an **edge** — a link from a *new* item to the *current* (un-superseded) item it replaces; never an erasure, never a link to an already-superseded item. So the edges form a **DAG and head-resolution terminates**. (`revise` = supersede-with-new; `retire` = supersede-with-nothing.)
2. **A bounded view over it** (A3). When it overflows, the oldest turns simply **leave the view** (they stay in the log, reachable by retrieval). The body authors **no summary**.
3. **Honest, agent-directed retrieval** (A1: the body can't pre-know → the *agent* fetches; A4: faithfulness). A4 forces, because a fabricated, missed, or stale answer is all false data in the self:
   - real content or **honest emptiness**, never fabricated;
   - **supersession carried** — a retrieval resolves to the **head** of the supersession chain; a `retire`d item is still *reachable* but **labelled retired** and never surfaced as current (a `retire` with no successor returns the labelled item, not empty);
   - **no silent miss** — a retrieval must never report empty because a *derived index* was stale or corrupt (a silent miss = fabricated emptiness). *The principle is forced; the machinery that secures it (an index offset-watermark, scan/rebuild) belongs to §3 — exact `recall` reads the log directly and needs none.*

**Furnishing rule (forced, by A1 cold-mind + A3).** The standing frame furnishes the **reserved-name slices the agent authors**, each resolved to the **head** of its supersession chain so the frame is never stale: her durable self (**`profile`** — who she is) and her **open working thread** (the current plan / task, which she `retire`s when done). Both exist so a cold, dormant, or just-overflowed mind re-inhabits **identity and task** without a lucky first search. This is a *furnishing rule over agent-authored marks* — **not** a body-authored summary; the body synthesises nothing.

**No compression, no index, no map is forced here.**

## 3. The `T ≫ W` regime — optimizations, all conditional
Everything below exists **only because** `T ≫ W` **and** attention dilutes with filler — the latter *empirical*, not an axiom. **All of §3 dissolves if a window holds the whole record at flat attention.** The two needs are not peers — the first closes a gap nothing else can; the second is ergonomics over primitives the agent already has:

- **Awareness (gross-structure scoping) — the map.** You can't query for what you don't know exists → a compact, **purely structural map**: a time / volume histogram, session & turn boundaries, senders, counts. **Nothing semantic** — no topic inference, no marks re-projected (marks live in the grown self, reached by `recall` / `search`). Honest about its reach: it lets a *time- or sender-scoped* query form ("around date D, from S"); it gives **no handle to unmarked content by meaning** — that is `search`'s job, or a soft edge (ARCHITECTURE's "reach, not recall"). It is **best-effort and may silently lag** the log (unlike an index, which may never silently miss — correctness rests on `recall` / `search` + the log, never on the map). Capped to a fixed frame share; degrades to coarser buckets (by recency) before crowding the verbatim tail. An orientation skeleton, not a dashboard; it is the first thing to cut under frame pressure.
- **Addressing — widens reach *given* intent.** `recall` (exact: id / time / string) is the irreducible read. **`search`** (semantic) adds recall-by-meaning that exact match misses — a real capability, but the **thinnest-justified** mechanism here (`run`'s `grep`/`rg` + `recall`-by-string already cover lexical reach). It ranks over a derived embedding index (per memory-item & per turn), **excludes superseded items**, returns pointers into the verbatim log. **The backend is deferred and the tool is gated on it**: the *port* is the internal seam added now; the `search` **tool is registered in the catalog only once an embedder is provisioned** — it never sits in every frame as an always-refusing entry (that would pay catalog cost for zero capability).

**Dropped — the working-thread condensation.** It synthesised meaning and overlapped self-authoring; continuity is now the **open-working-thread furnishing** (§2) — the agent marks her task *once* and it stays in frame (head-resolved) until she `retire`s it, so continuity survives an unanticipated overflow **with no foresight and no body-authored summary**. **Dropped — the LOD pyramid** (= map + retrieval repackaged).

## 4. The synthesis — one source, projections all the way

> **The log is the only ground truth (append-only; supersession by edge, DAG, head-resolved). Everything else is a derived, rebuildable projection of it — none authoritative, none synthesising meaning — which the agent navigates by directed, transparent retrieval.**

The projections: the **trimmed recent verbatim view**; the **furnished reserved-name slices** (`profile`, open working thread — head-resolved); the **structural map**; the **exact + (deferred) semantic indexes**; the **grown self** (a salience projection of `remember` / `revise` / `retire`), reached by `recall` / `search`. **No second store; no body-authored summary.**

So **memory reduces to navigating one log** — a **resolution axis** (recent verbatim ↔ the coarse structural map) and an **addressing axis** (exact `recall` + semantic `search`). The agent moves over the projections; the log is the floor. **Nothing is lost** (projections are derived); **nothing is counterfeit** (retrieval returns a *pointer into the verbatim log*).

## 5. Invariants preserved
- **Lossless & consistent** — every projection is derived from the log, rebuildable, never the source; the log is never mutated (a `profile` edit is an *append + supersession edge*, **not** an in-place overwrite). Supersession edges form a DAG; head-resolution terminates; a `retire`d item stays reachable, labelled, never surfaced as current. Any **index** states the ledger offset it is current to (behind → log scan; corrupt → rebuild, as for bit-rot) so it can never cause a silent miss; the **map** is allowed to lag (best-effort, never a correctness path). A derived index is **as sensitive at rest as the log** — same protection.
- **Honest, including staleness** — real content or honest emptiness; a ranking is labelled a ranking; `search` returns pointers into the verbatim log; supersession resolves to the head; the furnished `profile` / open-thread are the heads of their chains (never stale).
- **Model-in-control** — ranking is the agent's instrument (invoked, seen, overridable), the log the floor; **the body authors and curates nothing** (no summary, no importance inference).

## 6. The body synthesises no meaning (the line, without exception)
A projection changes **resolution or addressing** only — never synthesises meaning (an insight, a preference, a goal). This holds **everywhere**: the map is purely structural; `recall` / `search` are addressing; the furnished slices and salience are the agent's own marks (head-resolved), not body inference. The body forges nothing about content. (Interpretive synthesis — reflection — remains out of scope.)

## 7. Code delta (current → this)
- **Supersession edges**: add a supersession link in the log; **`revise` = append-new + edge, `retire` = edge-to-nothing** — this **corrects a current append-only violation** (today `revise` *overwrites* the `profile` file in place and `retire` hard-deletes the cache, neither linking to what it replaced); retrieval resolves to the head; edges form a DAG.
- **Furnishing**: the frame furnishes `profile` **and** an **open-working-thread** reserved-name slice, each resolved to the **head** of its chain (today only `profile` is furnished, and by raw file, not head).
- **Remove the autonomic condensation** (`Compress.fs`): the working view is a **trimmed recent verbatim tail** — no summary turn, no `compress` reflex.
- **`search`**: add the embedding **port** (internal seam) now; **register the `search` tool only when an embedder is provisioned** (no always-refusing catalog entry). When the backend is built (deferred, like Gemini/Bedrock/PTY/OS-sandbox): **local-by-default** (a remote embedder ships the entire record to a vendor — a second full-self egress beyond `Mind`, opt-in with the cost stated; re-opens the stack retired at `Config.fs:109`); index is per memory-item & per turn, excludes superseded, carries a ledger-offset watermark (behind → scan; corrupt → rebuild).
- **Add the structural map** projection (bounded, rebuildable, minimal — counts/time/senders; may lag).
- One source: `FileMemory` / `memory/` is a **derived cache** of the grown-self projection, not a parallel store.
- **`spawn`**: a child's memory + index are **its own** (isolated), as today.
