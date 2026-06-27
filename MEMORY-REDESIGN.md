# Memory Design

This note records the simplified memory model: one lossless log, a model-curated file head, and derived reads. It replaces supersession-edge machinery and side-channel summarization.

## Principle

The model is stateless and the context window is finite. Therefore:

- deleted experience cannot be recovered by the model,
- the ledger is the lossless source,
- the curated self must be rebuildable from journaled edits,
- reads must return real content or honest emptiness,
- the body must not summarize or rank importance on the model's behalf.

## Shape

| layer | role |
|---|---|
| ledger | append-only event log; every event and every memory-editing tool call |
| curated head | legible files under `memory/` plus `profile`, authored through memory tools |
| projected turns | model-facing view derived from ledger events |
| recent window | bounded tail assembled for the next model call |
| search index | deferred derived index; never source of truth |

The file is the current head. The ledger is the edit history. A correction rewrites the head through a journaled call; the old value remains reachable through history.

## Tools

- `remember`: append a memory fact.
- `revise`: rewrite the profile. In-place editing of arbitrary memory items would require an id-taking extension and is not current behavior.
- `retire`: remove a current curated item.
- `recall`: read current heads or raw history by exact filters.

Raw fs grants cannot edit the store or `memory/`; curation goes through memory tools so the ledger remains authoritative.

## Recall

`recall` is exact and transparent:

- current curated head by default,
- `scope:history` for memory-edit calls and transcript history,
- filters by id, keyword query, time range, limit, and, for `scope:history`, kind or source,
- honest empty result when nothing matches.

Semantic `search` is deferred. Do not add a speculative embedding port without the tool and backend. If added, it must be local by default, derived from the ledger, watermark its ledger offset, scan when behind, and rebuild when corrupt.

## Overflow

When the view nears the context budget, current code emits a substrate `Perceived` signal. The model may answer with a checkpoint as plain reply text: a synthesis of the current working context. The body does not create or identify checkpoint content; it only trims old verbatim from the prompt view, not from the ledger.

The checkpoint is:

- a normal `Replied` event,
- model-authored,
- not a tool call,
- not a body summary,
- not a template unless the seed asks for one.

Microcompaction of bulky old tool output is deferred and should be cache-gated.

## Furnishing

The standing frame furnishes the reserved `profile` head so a cold or dormant mind can re-inhabit identity without a lucky first recall. The working thread is not separately furnished; recent turns and any model-authored checkpoint carry it.

`spawn` children have their own log and curated self. Parent memory is not implicitly shared.

## Implemented

- Memory edit calls are journaled.
- `recall scope:history` surfaces memory-edit content.
- `FileMemory.foldEdits` / `reconcile` rebuild missing or corrupt curated files at boot when possible.
- Corrupt profile state surfaces as a notice instead of silent emptiness.
- Side-channel `Compress.fs` summarization is removed.
- Near-overflow substrate signaling is implemented and rate-limited.
- Overflow still has the mechanical floor: trim oldest whole turns by recency, lossless underneath.

## Deferred

- Semantic `search`.
- Search/index watermarks and rebuild policy.
- In-place revision of arbitrary memory items.
- Mid-run surfacing for non-profile memory-file corruption.
- Snapshot/watermark optimization to avoid replaying memory edits from genesis forever.
